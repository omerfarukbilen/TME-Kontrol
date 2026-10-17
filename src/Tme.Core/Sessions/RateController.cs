using Tme.Core.Protocol;

namespace Tme.Core.Sessions;

/// <summary>
/// Ekran yayını uyarlaması (AIMD). Girdi: kare gönderim/onay zamanları (onay RTT'si) ve mux kuyruk doluluğu.
/// Çıktı: hedef bit hızı (1–20 Mbps), FPS (≤60) ve ölçek. Tıkanıklıkta önce bit hızı, sonra FPS, en son ölçek
/// düşer; sağlıklıyken ters sırayla toparlanır. İş parçacığı güvenlidir.
/// </summary>
public sealed class RateController
{
    public const int MinKbps = 1000, AbsMaxKbps = 20000, MinFps = 10;
    public const double MinScale = 0.5;
    private const long EvalIntervalMs = 500, AckTimeoutMs = 1000, ScaleCooldownMs = 4000;

    private readonly object _lock = new();
    private readonly Dictionary<uint, long> _inFlight = new(); // frameNo → gönderim zamanı (ms)
    private readonly Queue<(long T, int Bytes)> _sentWindow = new();
    private long _lastEval, _lastScaleChange = long.MinValue / 2;
    private int _healthyEvals;
    private double _smoothRtt, _baseRtt;
    private long _lastAckMs = -1;

    public int MaxKbps { get; private set; } = 10000;
    public int MaxFps { get; private set; } = 60;
    public double MaxScale { get; private set; } = 1.0;

    public int TargetKbps { get; private set; } = 6000;
    public int TargetFps { get; private set; } = 60;
    public double Scale { get; private set; } = 1.0;
    public double SmoothRttMs { get { lock (_lock) return _smoothRtt; } }
    public double BaseRttMs { get { lock (_lock) return _baseRtt; } }

    /// <summary>Kullanıcı üst sınırları. Hedefler sınırın üstündeyse indirilir.</summary>
    public void Configure(int maxKbps, int maxFps, double maxScale)
    {
        lock (_lock)
        {
            MaxKbps = Math.Clamp(maxKbps, MinKbps, AbsMaxKbps);
            MaxFps = Math.Clamp(maxFps, 1, 60);
            MaxScale = Math.Clamp(maxScale, MinScale, 1.0);
            TargetKbps = Math.Min(TargetKbps, MaxKbps);
            TargetFps = Math.Min(TargetFps, MaxFps);
            Scale = Math.Min(Scale, MaxScale);
        }
    }

    /// <summary>Uyarlamayı başa al (yeni monitör/codec): hedefler üst sınırın makul bir kısmından başlar.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _inFlight.Clear();
            _sentWindow.Clear();
            _healthyEvals = 0;
            TargetKbps = Math.Min(MaxKbps, 6000);
            TargetFps = MaxFps;
            Scale = MaxScale;
        }
    }

    public void OnSent(uint frameNo, int bytes, long nowMs)
    {
        lock (_lock)
        {
            _inFlight[frameNo] = nowMs;
            _sentWindow.Enqueue((nowMs, bytes));
        }
    }

    /// <summary>Onaylar sıralıdır: frameNo ve öncesi uçuştan çıkar. RTT yalnızca bu karenin zamanından ölçülür.</summary>
    public void OnAck(uint frameNo, long nowMs)
    {
        lock (_lock)
        {
            if (_inFlight.TryGetValue(frameNo, out long sentAt))
            {
                double rtt = Math.Max(0, nowMs - sentAt);
                _smoothRtt = _smoothRtt <= 0 ? rtt : _smoothRtt * 0.8 + rtt * 0.2;
                if (_baseRtt <= 0 || rtt < _baseRtt) _baseRtt = rtt;
                else if (_lastAckMs >= 0)
                {
                    // Yol değişimine (ör. VPN) yavaş uyum: ~60 sn zaman sabiti. Ack hızından bağımsız.
                    double k = Math.Min(1.0, (nowMs - _lastAckMs) / 60000.0);
                    _baseRtt += (rtt - _baseRtt) * k;
                }
                _lastAckMs = nowMs;
            }
            if (_inFlight.Count == 0) return;
            foreach (var k in _inFlight.Keys.Where(k => k <= frameNo).ToList()) _inFlight.Remove(k);
        }
    }

    /// <summary>Onay bekleyen kare sayısı. 1 sn'den eski onaysız kareler kayıp sayılır (ör. görüntüleyici bağlı değil).</summary>
    public int InFlight(long nowMs)
    {
        lock (_lock)
        {
            if (_inFlight.Count > 0 && _inFlight.Values.Min() < nowMs - AckTimeoutMs)
                foreach (var k in _inFlight.Where(kv => kv.Value < nowMs - AckTimeoutMs).Select(kv => kv.Key).ToList())
                    _inFlight.Remove(k);
            return _inFlight.Count;
        }
    }

    /// <summary>Aynı anda uçuşta olabilecek kare sayısı: FPS'e göre ~150 ms'lik kare.</summary>
    public int MaxInFlight { get { lock (_lock) return Math.Clamp(TargetFps / 6 + 1, Wire.MaxUnackedFrames, Wire.MaxUnackedFramesH264); } }

    /// <summary>Son 1 sn'de gönderilen kbps ve kare sayısı.</summary>
    public (int Kbps, int Fps) Actual(long nowMs)
    {
        lock (_lock)
        {
            while (_sentWindow.Count > 0 && _sentWindow.Peek().T < nowMs - 1000) _sentWindow.Dequeue();
            long bytes = 0;
            foreach (var s in _sentWindow) bytes += s.Bytes;
            return ((int)(bytes * 8 / 1000), _sentWindow.Count);
        }
    }

    /// <summary>
    /// 500 ms'de bir karar verir. Ölçek değiştiyse true (kodlayıcı yeni boyutla kurulmalı).
    /// </summary>
    public bool Evaluate(long nowMs, long queuedBytes)
    {
        lock (_lock)
        {
            if (nowMs - _lastEval < EvalIntervalMs) return false;
            _lastEval = nowMs;

            double bytesPerSec = TargetKbps * 125.0;
            bool rttHigh = _baseRtt > 0 && _smoothRtt > _baseRtt + Math.Max(40, _baseRtt * 0.5);
            bool queueHigh = queuedBytes > bytesPerSec * 0.2; // ~200 ms'den fazla birikmiş veri
            double oldScale = Scale;

            if (rttHigh || queueHigh)
            {
                _healthyEvals = 0;
                if (TargetKbps > MinKbps) TargetKbps = Math.Max(MinKbps, (int)(TargetKbps * 0.75));
                else if (TargetFps > MinFps) TargetFps = Math.Max(MinFps, TargetFps * 2 / 3);
                else if (Scale > MinScale && nowMs - _lastScaleChange >= ScaleCooldownMs)
                {
                    Scale = Math.Max(MinScale, Scale - 0.25);
                    _lastScaleChange = nowMs;
                }
            }
            else if (++_healthyEvals >= 2)
            {
                _healthyEvals = 0;
                if (TargetFps < MaxFps) TargetFps = Math.Min(MaxFps, TargetFps * 3 / 2 + 1);
                else if (Scale < MaxScale && TargetKbps >= MaxKbps * 0.6 && nowMs - _lastScaleChange >= ScaleCooldownMs)
                {
                    Scale = Math.Min(MaxScale, Scale + 0.25);
                    _lastScaleChange = nowMs;
                }
                else TargetKbps = Math.Min(MaxKbps, (int)(TargetKbps * 1.1) + 200);
            }
            return Math.Abs(Scale - oldScale) > 0.001;
        }
    }
}
