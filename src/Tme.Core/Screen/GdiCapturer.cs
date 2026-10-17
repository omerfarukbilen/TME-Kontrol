namespace Tme.Core.Screen;

/// <summary>Yakalanan tek kare: üstten-aşağı BGRA, Stride = Width*4. Bits bir sonraki yakalamaya kadar geçerlidir.</summary>
public readonly struct CaptureFrame(IntPtr bits, int width, int height, int stride)
{
    public IntPtr Bits { get; } = bits;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride { get; } = stride;
    public unsafe ReadOnlySpan<byte> Row(int y) => new((byte*)Bits + (long)y * Stride, Width * 4);
    public unsafe ReadOnlySpan<byte> All() => new((byte*)Bits, Height * Stride);
}

public interface ICapturer : IDisposable
{
    MonitorInfo Monitor { get; }
    /// <summary>Monitörü yakalar (imleç dahil). Başarısızlıkta son kareyi döndürür.</summary>
    CaptureFrame Capture();
}

/// <summary>GDI BitBlt ile ekran yakalama. Hibrit GPU'lu dizüstülerde güvenilir yol budur.</summary>
public sealed class GdiCapturer : ICapturer
{
    private readonly bool _drawCursor;
    private MonitorInfo _monitor;
    private IntPtr _screenDc;
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _bits;
    private IntPtr _oldObj;
    private int _w, _h;
    private bool _disposed;

    public MonitorInfo Monitor => _monitor;

    public GdiCapturer(MonitorInfo monitor, bool drawCursor = true)
    {
        _monitor = monitor;
        _drawCursor = drawCursor;
        _screenDc = Native.GetDC(IntPtr.Zero);
        _memDc = Native.CreateCompatibleDC(_screenDc);
        Allocate(monitor.W, monitor.H);
    }

    private void Allocate(int w, int h)
    {
        FreeDib();
        _w = Math.Max(1, w);
        _h = Math.Max(1, h);
        var bmi = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = _w,
            biHeight = -_h, // üstten-aşağı
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };
        _dib = Native.CreateDIBSection(_memDc, ref bmi, Native.DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        _oldObj = Native.SelectObject(_memDc, _dib);
    }

    public CaptureFrame Capture()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(GdiCapturer));
        if (_w != _monitor.W || _h != _monitor.H) Allocate(_monitor.W, _monitor.H);

        // Ekranı belleğe kopyala. Güvenli masaüstü/UAC sırasında başarısız olabilir → son kare kalır.
        bool ok = Native.BitBlt(_memDc, 0, 0, _w, _h, _screenDc, _monitor.X, _monitor.Y,
            Native.SRCCOPY | Native.CAPTUREBLT);

        if (ok && _drawCursor) DrawCursor();

        return new CaptureFrame(_bits, _w, _h, _w * 4);
    }

    private void DrawCursor()
    {
        var ci = new Native.CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref ci) || ci.flags != Native.CURSOR_SHOWING || ci.hCursor == IntPtr.Zero) return;

        int hotX = 0, hotY = 0;
        if (Native.GetIconInfo(ci.hCursor, out var ii))
        {
            hotX = ii.xHotspot; hotY = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
        }
        int x = ci.ptScreenPos.X - _monitor.X - hotX;
        int y = ci.ptScreenPos.Y - _monitor.Y - hotY;
        Native.DrawIconEx(_memDc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, Native.DI_NORMAL);
    }

    public void UpdateMonitor(MonitorInfo monitor) => _monitor = monitor;

    private void FreeDib()
    {
        if (_memDc != IntPtr.Zero && _oldObj != IntPtr.Zero) Native.SelectObject(_memDc, _oldObj);
        if (_dib != IntPtr.Zero) { Native.DeleteObject(_dib); _dib = IntPtr.Zero; }
        _oldObj = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FreeDib();
        if (_memDc != IntPtr.Zero) Native.DeleteDC(_memDc);
        if (_screenDc != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, _screenDc);
    }
}
