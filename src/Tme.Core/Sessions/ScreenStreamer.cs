using System.Buffers.Binary;
using System.Diagnostics;
using Tme.Core.Codecs;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Screen;
using Vortice.Direct3D11;

namespace Tme.Core.Sessions;

/// <summary>
/// Host tarafı ekran yayını (adanmış iş parçacığı).
/// Yakalama: DXGI Desktop Duplication (GPU, değişiklik yoksa kare yok); kurulamazsa/erişim kaybında GDI'ya düşer
/// ve 2 sn'de bir DXGI'yi yeniden dener. Kodlama: controller H.264 destekliyorsa MF H.264 (donanım → yazılım),
/// değilse ya da kodlayıcı kurulamazsa JPEG karo. İmleç kareye çizilmez; Control "cursor"/"cursorShape" ile gider.
/// Uyarlama: <see cref="RateController"/> (onay RTT'si + kuyruk doluluğu → bit hızı, FPS, ölçek).
/// Durağan ekran: yakalayıcı son kareyi GPU dokusunda saklar; anahtar kare/oturum başı/monitör ya da kalite
/// değişiminde değişiklik olmasa da son kare yeniden kodlanır (DXGI hiç kare vermediyse doku GDI ile tohumlanır).
/// H.264'te durağan ekranda <see cref="HeartbeatMs"/>'de bir aynı kare (neredeyse sıfır baytlık P-kare) gider;
/// vstats'taki "idle"/"idleMs" görüntüleyicinin "donmuş mu, yalnızca durağan mı" ayrımı içindir.
/// </summary>
public sealed class ScreenStreamer : IDisposable
{
    private const long DxgiRetryMs = 2000, MonitorPollMs = 500, StatsMs = 1000, CursorMinIntervalMs = 8;
    private const long MaxQueuedBytes = 4L * 1024 * 1024;
    /// <summary>Bu süre görüntü değişmezse ekran "idle" sayılır.</summary>
    internal const long IdleAfterMs = 1000;
    /// <summary>Durağan ekranda H.264 canlılık karesi aralığı.</summary>
    internal const long HeartbeatMs = 2000;

    private readonly IVideoSink _mux;
    private readonly Func<MonitorInfo, IGpuCapturer?> _createGpuCapturer;
    private readonly Func<List<MonitorInfo>> _getMonitors;
    private string? _lastDxgiError;
    private readonly RateController _rate = new();
    private Thread? _thread;
    private volatile bool _running;

    private readonly object _gate = new();
    private int _monitorIndex;
    private int _jpegQuality = 70;
    private int _maxFps = 30;
    private double _scale = 1.0;
    private int _maxKbps = 10000;
    private bool _forceKeyframe = true;
    private bool _enabled = true;
    private string[]? _codecs;          // null: controller henüz bildirmedi
    private bool _codecsChanged;

    public ScreenStreamer(Mux mux) : this(new MuxSink(mux), null, null) { }

    /// <summary>Test/gömme için: çıkış hedefi, GPU yakalayıcı fabrikası (null dönerse GDI) ve monitör listesi.</summary>
    internal ScreenStreamer(IVideoSink sink, Func<MonitorInfo, IGpuCapturer?>? createGpuCapturer, Func<List<MonitorInfo>>? getMonitors)
    {
        _mux = sink;
        _getMonitors = getMonitors ?? MonitorEnumerator.GetMonitors;
        _createGpuCapturer = createGpuCapturer ?? CreateDxgi;
    }

    private IGpuCapturer? CreateDxgi(MonitorInfo mon)
    {
        var dxgi = DxgiCapturer.TryCreate(mon, out var err);
        _lastDxgiError = err;
        return dxgi;
    }

    public event Action<IReadOnlyList<MonitorInfo>>? MonitorsChanged;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "TME-Screen" };
        _thread.Start();
    }

    public void SetMonitor(int index) { lock (_gate) { _monitorIndex = index; _forceKeyframe = true; } }
    public void SetEnabled(bool on) { lock (_gate) { _enabled = on; if (on) _forceKeyframe = true; } }
    public void SetQuality(int jpeg, int maxFps, double scale, int? maxKbps = null)
    {
        lock (_gate)
        {
            _jpegQuality = Math.Clamp(jpeg, 10, 95);
            _maxFps = Math.Clamp(maxFps, 1, 60);
            _scale = Math.Clamp(scale, 0.25, 1.0);
            if (maxKbps is int k) _maxKbps = Math.Clamp(k, RateController.MinKbps, RateController.AbsMaxKbps);
            _forceKeyframe = true;
        }
    }
    /// <summary>Controller'ın çözebildiği codec'ler, tercih sırasıyla ("h264", "jpeg").</summary>
    public void SetCodecs(IEnumerable<string> codecs)
    {
        lock (_gate)
        {
            _codecs = codecs.Select(c => c.ToLowerInvariant()).ToArray();
            _codecsChanged = true;
            _forceKeyframe = true;
        }
    }
    public void ForceKeyframe() { lock (_gate) _forceKeyframe = true; }
    public void OnAck(uint frameNo) => _rate.OnAck(frameNo, Environment.TickCount64);

    private void Send(object control) => _ = _mux.SendControlAsync(control);

    private void Loop()
    {
        Native.SetThreadDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        var clock = Stopwatch.StartNew();
        var st = new LoopState();
        var monitors = _getMonitors();
        long lastMonitorPoll = 0, lastStats = 0, nextFrameAt = 0, lastCursorSent = 0;
        long lastChange = Environment.TickCount64, lastSent = lastChange;
        bool pendingKey = true;

        try
        {
            while (_running)
            {
                int idx, quality, maxFps, maxKbps; double scale; bool enabled, codecsChanged; string[]? codecs;
                lock (_gate)
                {
                    idx = _monitorIndex; quality = _jpegQuality; maxFps = _maxFps; scale = _scale; maxKbps = _maxKbps;
                    pendingKey |= _forceKeyframe; _forceKeyframe = false;
                    enabled = _enabled; codecs = _codecs; codecsChanged = _codecsChanged; _codecsChanged = false;
                }
                long now = Environment.TickCount64;

                if (!enabled) { Thread.Sleep(50); continue; }
                // Controller hello'su codec listesini getirir; gelmezse 1 sn sonra v1 davranışı (JPEG).
                if (codecs is null && clock.ElapsedMilliseconds < 1000) { Thread.Sleep(10); continue; }

                if (codecsChanged) { st.DisposeEncoders(); st.H264Disabled = false; st.AllowHardware = true; _rate.Reset(); }
                bool wantH264 = codecs is not null && codecs.Contains("h264") && !st.H264Disabled;
                _rate.Configure(maxKbps, maxFps, scale);

                // Monitör değişikliklerini algıla
                if (now - lastMonitorPoll >= MonitorPollMs)
                {
                    lastMonitorPoll = now;
                    var cur = _getMonitors();
                    if (cur.Count != monitors.Count || !cur.SequenceEqual(monitors))
                    {
                        monitors = cur;
                        MonitorsChanged?.Invoke(monitors);
                        st.Monitor = -1;
                    }
                }
                if (idx < 0 || idx >= monitors.Count) idx = monitors.FindIndex(m => m.Primary);
                if (idx < 0) { Thread.Sleep(100); continue; }
                var mon = monitors[idx];

                if (st.Monitor != idx)
                {
                    st.DisposeAll();
                    st.Monitor = idx;
                    st.Cursor.Reset();
                    _rate.Reset();
                    pendingKey = true;
                }

                EnsureCapturer(st, mon, now);

                // İmleç: şekil + konum ayrı mesajlar (yüksek öncelik, kare akışından bağımsız)
                if (now - lastCursorSent >= CursorMinIntervalMs && st.Cursor.Poll(mon, out int cx, out int cy, out bool cv, out var shape))
                {
                    lastCursorSent = now;
                    if (shape is not null)
                        Send(new { type = "cursorShape", id = shape.Id, hx = shape.HotX, hy = shape.HotY, w = shape.W, h = shape.H, png = Convert.ToBase64String(shape.Png) });
                    Send(new { type = "cursor", x = cx, y = cy, v = cv });
                }

                // Gecikmiş kodlayıcı çıktıları (asenkron donanım MFT)
                if (st.H264 is not null) DrainH264(st, 0);

                if (now - lastStats >= StatsMs)
                {
                    lastStats = now;
                    var (kbps, fps) = _rate.Actual(now);
                    long idleMs = now - lastChange;
                    Send(new { type = "vstats", rtt = Math.Round(_rate.SmoothRttMs), kbps, fps, targetKbps = _rate.TargetKbps, targetFps = _rate.TargetFps, scale = _rate.Scale,
                        idle = idleMs >= IdleAfterMs, idleMs });
                }

                // Akış kontrolü: uçuştaki kare / kuyruk dolu → bekle
                if (_rate.InFlight(now) >= (wantH264 ? _rate.MaxInFlight : Wire.MaxUnackedFrames) || _mux.PendingNormalBytes > MaxQueuedBytes)
                {
                    _rate.Evaluate(now, _mux.PendingNormalBytes);
                    Thread.Sleep(2);
                    continue;
                }

                // FPS sınırı
                int targetFps = wantH264 ? _rate.TargetFps : maxFps;
                long interval = 1000 / Math.Max(1, targetFps);
                if (now < nextFrameAt) { Thread.Sleep((int)Math.Min(nextFrameAt - now, 16)); continue; }

                // Yakala. changed: görüntü değişti; send: değişmese de son kare kodlanacak (zorunlu/canlılık).
                bool changed, send;
                bool heartbeat = wantH264 && now - lastSent >= HeartbeatMs;
                CaptureFrame gdiFrame = default;
                if (st.Dxgi is not null)
                {
                    var r = st.Dxgi.Acquire(16);
                    if (r == DxgiAcquire.Lost)
                    {
                        // Erişim kaybı (UAC/güvenli masaüstü, mod değişimi): hemen yeniden kurmayı dene, olmazsa GDI.
                        st.DisposeCapture();
                        st.NextDxgiRetry = 0;
                        pendingKey = true;
                        continue;
                    }
                    changed = r == DxgiAcquire.NewFrame;
                    // Durağan/kapalı ekranda DXGI ilk kareyi hiç vermeyebilir: zorunlu kare için dokuyu tohumla.
                    if (!changed && (pendingKey || heartbeat) && !st.Dxgi.HasFrame) st.Dxgi.EnsureFrame();
                    send = changed || ((pendingKey || heartbeat) && st.Dxgi.HasFrame);
                }
                else if (st.Gdi is not null)
                {
                    gdiFrame = st.Gdi.Capture();
                    // JPEG karo kendi farkını alır (değişiklik yoksa boş çıktı); tam kare karşılaştırma yalnız H.264'te.
                    changed = wantH264 && st.GdiChanged(gdiFrame);
                    send = changed || pendingKey || heartbeat || !wantH264;
                    if (!send) Thread.Sleep((int)Math.Min(interval, 16));
                }
                else { Thread.Sleep(100); continue; }

                if (changed) lastChange = now;
                if (!send) continue;
                nextFrameAt = now + interval;

                bool sent = wantH264
                    ? EncodeH264(st, gdiFrame, ref pendingKey, maxFps)
                    : EncodeJpeg(st, gdiFrame, quality, scale, ref pendingKey);
                if (!sent && wantH264 && st.H264Disabled) pendingKey = true; // JPEG'e geçildi: tam kare
                if (sent) lastSent = now;
                if (sent && st.Dxgi is null && !wantH264) lastChange = now; // GDI+JPEG: boş olmayan çıktı = değişiklik

                // Ölçek değişirse sonraki karede kodlayıcı yeni boyutla kurulur (ilk kare IDR).
                _rate.Evaluate(Environment.TickCount64, _mux.PendingNormalBytes);
                if (st.H264 is not null && st.H264.BitrateKbps != _rate.TargetKbps)
                    st.H264.SetBitrate(_rate.TargetKbps);
            }
        }
        catch { /* yakalama iş parçacığı sonlandı */ }
        finally { st.DisposeAll(); }
    }

    private void EnsureCapturer(LoopState st, MonitorInfo mon, long now)
    {
        if (st.Dxgi is not null || (st.Gdi is not null && now < st.NextDxgiRetry)) return;
        _lastDxgiError = null;
        var dxgi = _createGpuCapturer(mon);
        st.DxgiError = dxgi is null ? _lastDxgiError ?? "GPU yakalayıcı yok" : null;
        if (dxgi is not null)
        {
            st.DisposeCapture();
            st.Dxgi = dxgi;
            return;
        }
        st.NextDxgiRetry = now + DxgiRetryMs;
        if (st.Gdi is null)
        {
            st.DisposeEncoders(); // D3D cihazı değişti
            st.Gdi = new GdiCapturer(mon, drawCursor: false);
        }
    }

    private bool EncodeH264(LoopState st, CaptureFrame gdiFrame, ref bool pendingKey, int maxFps)
    {
        int srcW = st.Dxgi?.Width ?? gdiFrame.Width, srcH = st.Dxgi?.Height ?? gdiFrame.Height;
        int outW = (int)Math.Round(srcW * _rate.Scale), outH = (int)Math.Round(srcH * _rate.Scale);

        if (st.H264 is null || st.H264.SourceWidth != srcW || st.H264.SourceHeight != srcH
            || st.H264.Width != Math.Max(16, outW & ~1) || st.H264.Height != Math.Max(16, outH & ~1))
        {
            st.DisposeEncoders();
            var d3d = st.Dxgi?.D3D ?? (st.GdiD3D ??= TryCreateD3D());
            try
            {
                if (d3d is null) throw new NotSupportedException("D3D11 cihazı yok");
                st.H264 = H264Encoder.Create(d3d, srcW, srcH, outW, outH, maxFps, _rate.TargetKbps, st.AllowHardware);
            }
            catch
            {
                if (st.AllowHardware) st.AllowHardware = false; // sonraki karede yazılım MFT
                else st.H264Disabled = true;                    // yazılım da yok → JPEG karo
                return false;
            }
            pendingKey = true;
            SendVideoInfo(st, st.H264);
        }

        var enc = st.H264;
        ID3D11Texture2D tex;
        if (st.Dxgi is not null) tex = st.Dxgi.Texture;
        else
        {
            if (st.Upload is null || st.UploadW != srcW || st.UploadH != srcH)
            {
                st.Upload?.Dispose();
                st.Upload = st.GdiD3D!.CreateBgraTexture(srcW, srcH);
                st.UploadW = srcW; st.UploadH = srcH;
            }
            st.GdiD3D!.Context.UpdateSubresource(st.Upload, 0, null, gdiFrame.Bits, (uint)gdiFrame.Stride, 0);
            tex = st.Upload;
        }

        long ts = Stopwatch.GetTimestamp() * 10_000_000 / Stopwatch.Frequency;
        bool ok = enc.Submit(tex, ts, pendingKey, 30);
        if (!ok)
        {
            if (enc.Error is not null) FailEncoder(st);
            return false;
        }
        pendingKey = false;
        DrainH264(st, 30); // düşük gecikme modunda çıktı hemen gelir
        if (enc.Error is not null) { FailEncoder(st); pendingKey = true; }
        return true;
    }

    private void FailEncoder(LoopState st)
    {
        bool wasHw = st.H264?.IsHardware ?? false;
        st.DisposeEncoders();
        if (wasHw) st.AllowHardware = false; else st.H264Disabled = true;
    }

    private void DrainH264(LoopState st, int firstWaitMs)
    {
        var enc = st.H264!;
        int wait = firstWaitMs;
        while (enc.TryReceive(out var f, wait))
        {
            wait = 0;
            uint frameNo = ++st.H264FrameNo;
            foreach (var part in H264Packetizer.Build(frameNo, enc.Width, enc.Height, f.Keyframe, f.Data))
                _mux.SendAsync(MsgType.VideoH264, 0, part, Priority.Normal).AsTask().Wait();
            _rate.OnSent(frameNo, f.Data.Length, Environment.TickCount64);
        }
    }

    private bool EncodeJpeg(LoopState st, CaptureFrame gdiFrame, int quality, double scale, ref bool pendingKey)
    {
        var frame = st.Dxgi is not null ? st.Dxgi.MapToCpu() : gdiFrame;
        if (st.Jpeg is null)
        {
            st.Jpeg = new FrameEncoder();
            SendVideoInfo(st, null);
        }
        st.Jpeg.JpegQuality = quality;
        st.Jpeg.Scale = scale;
        if (pendingKey) st.Jpeg.ForceKeyframe();
        pendingKey = false;

        IReadOnlyList<byte[]> payloads;
        try { payloads = st.Jpeg.Encode(frame); }
        catch { return false; }
        if (payloads.Count == 0) return false;
        int bytes = 0;
        foreach (var p in payloads)
        {
            bytes += p.Length;
            _mux.SendAsync(MsgType.VideoFrame, 0, p, Priority.Normal).AsTask().Wait();
        }
        _rate.OnSent(BinaryPrimitives.ReadUInt32LittleEndian(payloads[^1]), bytes, Environment.TickCount64);
        return true;
    }

    /// <summary>Codec/kodlayıcı/yakalayıcı bilgisi değişince controller'a bildirir (gösterge için).</summary>
    private void SendVideoInfo(LoopState st, H264Encoder? enc)
    {
        int srcW = st.Dxgi?.Width ?? st.Gdi?.Monitor.W ?? 0, srcH = st.Dxgi?.Height ?? st.Gdi?.Monitor.H ?? 0;
        Send(new
        {
            type = "video",
            codec = enc is null ? "jpeg" : "h264",
            hw = enc?.IsHardware ?? false,
            encoder = enc?.Name ?? "JPEG karo",
            capture = st.Dxgi?.Kind ?? "gdi",
            captureError = st.Dxgi is null ? st.DxgiError : null, // GDI'ya neden düşüldü
            adapter = st.Dxgi?.D3D.AdapterName ?? st.GdiD3D?.AdapterName ?? "",
            srcW, srcH,
            w = enc?.Width ?? (int)Math.Round(srcW * _scale),
            h = enc?.Height ?? (int)Math.Round(srcH * _scale),
        });
    }

    private static D3DDevice? TryCreateD3D()
    {
        try { return D3DDevice.Create(null); } catch { return null; }
    }

    /// <summary>Döngüye ait kaynaklar (yalnızca yakalama iş parçacığında kullanılır).</summary>
    private sealed class LoopState
    {
        public int Monitor = -1;
        public IGpuCapturer? Dxgi;
        public GdiCapturer? Gdi;
        public long NextDxgiRetry;
        public string? DxgiError;
        public D3DDevice? GdiD3D;           // GDI yolunda H.264 için cihaz
        public ID3D11Texture2D? Upload;     // GDI karesinin GPU kopyası
        public int UploadW, UploadH;
        public H264Encoder? H264;
        public FrameEncoder? Jpeg;
        public bool AllowHardware = true, H264Disabled;
        public uint H264FrameNo;
        public readonly CursorTracker Cursor = new();
        private byte[]? _gdiPrev;

        /// <summary>GDI karesi öncekinden farklı mı (H.264'te durağan ekranda kare üretmemek için).</summary>
        public bool GdiChanged(CaptureFrame f)
        {
            var cur = f.All();
            if (_gdiPrev is not null && _gdiPrev.Length == cur.Length && cur.SequenceEqual(_gdiPrev)) return false;
            if (_gdiPrev is null || _gdiPrev.Length != cur.Length) _gdiPrev = new byte[cur.Length];
            cur.CopyTo(_gdiPrev);
            return true;
        }

        public void DisposeEncoders()
        {
            H264?.Dispose(); H264 = null;
            Jpeg?.Dispose(); Jpeg = null;
        }

        public void DisposeCapture()
        {
            DisposeEncoders(); // kodlayıcı yakalayıcının D3D cihazına bağlı
            Dxgi?.Dispose(); Dxgi = null;
            Gdi?.Dispose(); Gdi = null;
            Upload?.Dispose(); Upload = null;
            GdiD3D?.Dispose(); GdiD3D = null;
            _gdiPrev = null;
        }

        public void DisposeAll() => DisposeCapture();
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1000);
    }

    /// <summary>Yayının çıkış hedefi (gerçekte <see cref="Mux"/>).</summary>
    internal interface IVideoSink
    {
        ValueTask SendAsync(MsgType type, uint channel, ReadOnlyMemory<byte> payload, Priority prio);
        ValueTask SendControlAsync(object message);
        long PendingNormalBytes { get; }
    }

    private sealed class MuxSink(Mux mux) : IVideoSink
    {
        public ValueTask SendAsync(MsgType type, uint channel, ReadOnlyMemory<byte> payload, Priority prio) => mux.SendAsync(type, channel, payload, prio);
        public ValueTask SendControlAsync(object message) => mux.SendControlAsync(message);
        public long PendingNormalBytes => mux.PendingNormalBytes;
    }
}
