using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Screen;

namespace Tme.Core.Sessions;

/// <summary>
/// Host tarafı ekran yayını: adanmış bir iş parçacığında yakalar, kodlar ve mux'a VideoFrame yollar.
/// Onaylanmamış kare sayısı ve gönderim kuyruğu dolunca kendini yavaşlatır (adaptif FPS).
/// </summary>
public sealed class ScreenStreamer : IDisposable
{
    private readonly Mux _mux;
    private Thread? _thread;
    private volatile bool _running;

    private readonly object _gate = new();
    private int _monitorIndex;
    private int _jpegQuality = 70;
    private int _maxFps = 30;
    private double _scale = 1.0;
    private bool _forceKeyframe = true;
    private long _lastSentFrame, _lastAckedFrame;
    private bool _enabled = true;

    public ScreenStreamer(Mux mux) => _mux = mux;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "TME-Screen" };
        _thread.Start();
    }

    public void SetMonitor(int index) { lock (_gate) { _monitorIndex = index; _forceKeyframe = true; } }
    public void SetEnabled(bool on) { lock (_gate) { _enabled = on; if (on) _forceKeyframe = true; } }
    public void SetQuality(int jpeg, int maxFps, double scale)
    {
        lock (_gate) { _jpegQuality = Math.Clamp(jpeg, 10, 95); _maxFps = Math.Clamp(maxFps, 1, 60); _scale = Math.Clamp(scale, 0.25, 1.0); _forceKeyframe = true; }
    }
    public void ForceKeyframe() { lock (_gate) _forceKeyframe = true; }
    public void OnAck(uint frameNo) => Interlocked.Exchange(ref _lastAckedFrame, frameNo);

    public event Action<IReadOnlyList<MonitorInfo>>? MonitorsChanged;

    private void Loop()
    {
        Native.SetThreadDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        GdiCapturer? capturer = null;
        FrameEncoder? encoder = null;
        var monitors = MonitorEnumerator.GetMonitors();
        int curMonitor = -1;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            while (_running)
            {
                int idx; int quality; int maxFps; double scale; bool force; bool enabled;
                lock (_gate) { idx = _monitorIndex; quality = _jpegQuality; maxFps = _maxFps; scale = _scale; force = _forceKeyframe; _forceKeyframe = false; enabled = _enabled; }

                if (!enabled) { Thread.Sleep(50); continue; }

                // Monitör değişikliklerini algıla
                var now = MonitorEnumerator.GetMonitors();
                if (now.Count != monitors.Count || !now.SequenceEqual(monitors))
                {
                    monitors = now;
                    MonitorsChanged?.Invoke(monitors);
                    curMonitor = -1; // yeniden kur
                }
                if (idx < 0 || idx >= monitors.Count) idx = monitors.FindIndex(m => m.Primary);
                if (idx < 0) { Thread.Sleep(100); continue; }

                if (curMonitor != idx || capturer is null)
                {
                    capturer?.Dispose();
                    capturer = new GdiCapturer(monitors[idx], drawCursor: true);
                    encoder?.Dispose();
                    encoder = new FrameEncoder();
                    curMonitor = idx;
                    force = true;
                }
                encoder!.JpegQuality = quality;
                encoder.Scale = scale;
                if (force) encoder.ForceKeyframe();

                // Akış kontrolü: çok fazla onaylanmamış kare veya kuyruk dolu → bekle
                long unacked = Interlocked.Read(ref _lastSentFrame) - Interlocked.Read(ref _lastAckedFrame);
                if (unacked >= Wire.MaxUnackedFrames || _mux.PendingNormalBytes > 4L * 1024 * 1024)
                {
                    Thread.Sleep(5);
                    continue;
                }

                long frameStart = sw.ElapsedMilliseconds;
                CaptureFrame frame;
                try { frame = capturer!.Capture(); }
                catch { Thread.Sleep(100); continue; }

                IReadOnlyList<byte[]> payloads;
                try { payloads = encoder.Encode(frame); }
                catch { Thread.Sleep(50); continue; }

                if (payloads.Count > 0)
                {
                    foreach (var p in payloads)
                        _mux.SendAsync(MsgType.VideoFrame, 0, p, Priority.Normal).AsTask().Wait();
                    Interlocked.Increment(ref _lastSentFrame);
                }

                // FPS sınırı
                long elapsed = sw.ElapsedMilliseconds - frameStart;
                long target = 1000 / Math.Max(1, maxFps);
                if (elapsed < target) Thread.Sleep((int)(target - elapsed));
            }
        }
        catch { /* yakalama iş parçacığı sonlandı */ }
        finally
        {
            capturer?.Dispose();
            encoder?.Dispose();
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(500);
    }
}
