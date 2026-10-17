using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Tme.Core.Screen;

/// <summary>İmleç şekli: PNG (RGBA), sıcak nokta. Kimlik her yeni şekilde artar.</summary>
public sealed record CursorShape(int Id, int HotX, int HotY, int W, int H, byte[] Png);

/// <summary>
/// İmleç konumunu ve şeklini izler; kareye çizilmez, ayrı Control mesajlarıyla gönderilir (PROTOKOL §7).
/// Konum monitöre göre fiziksel pikseldir — çağıran iş parçacığı Per-Monitor DPI farkında olmalıdır.
/// </summary>
public sealed class CursorTracker
{
    private readonly Dictionary<IntPtr, CursorShape> _cache = new();
    private IntPtr _lastHandle;
    private int _lastX = int.MinValue, _lastY = int.MinValue;
    private bool _lastVisible;
    private int _nextId = 1;

    /// <summary>Son gönderilen şekli unut (yeni controller / monitör değişimi sonrası şekil yeniden yollanır).</summary>
    public void Reset()
    {
        _lastHandle = IntPtr.Zero;
        _lastX = _lastY = int.MinValue;
    }

    /// <summary>Değişiklik varsa true. <paramref name="shape"/> yalnızca şekil değiştiğinde dolu.</summary>
    public bool Poll(MonitorInfo mon, out int x, out int y, out bool visible, out CursorShape? shape)
    {
        shape = null;
        var ci = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref ci)) { x = _lastX; y = _lastY; visible = _lastVisible; return false; }

        visible = ci.flags == Native.CURSOR_SHOWING && ci.hCursor != IntPtr.Zero;
        x = ci.ptScreenPos.X - mon.X;
        y = ci.ptScreenPos.Y - mon.Y;

        bool changed = x != _lastX || y != _lastY || visible != _lastVisible;
        if (visible && ci.hCursor != _lastHandle)
        {
            if (!_cache.TryGetValue(ci.hCursor, out shape))
            {
                shape = Render(ci.hCursor, _nextId++);
                if (shape is not null)
                {
                    if (_cache.Count > 64) _cache.Clear();
                    _cache[ci.hCursor] = shape;
                }
            }
            _lastHandle = ci.hCursor;
            changed = true;
        }
        _lastX = x; _lastY = y; _lastVisible = visible;
        return changed;
    }

    /// <summary>
    /// İmleci siyah ve beyaz zemine çizip alfa çıkarır. Ters çeviren (XOR) pikseller siyah + beyaz kenar olur,
    /// böylece I-beam gibi imleçler her zeminde görünür kalır.
    /// </summary>
    internal static CursorShape? Render(IntPtr hCursor, int id)
    {
        if (!Native.GetIconInfo(hCursor, out var ii)) return null;
        int w, h;
        try
        {
            if (ii.hbmMask == IntPtr.Zero) return null;
            using var mask = Image.FromHbitmap(ii.hbmMask);
            w = mask.Width;
            h = ii.hbmColor == IntPtr.Zero ? mask.Height / 2 : mask.Height;
        }
        finally
        {
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
        }
        if (w <= 0 || h <= 0 || w > 512 || h > 512) return null;

        var onBlack = DrawOn(hCursor, w, h, Color.Black);
        var onWhite = DrawOn(hCursor, w, h, Color.White);
        var rgba = new byte[w * h * 4];   // BGRA (Format32bppArgb düzeni)
        var inverted = new bool[w * h];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            int b0 = onBlack[o], g0 = onBlack[o + 1], r0 = onBlack[o + 2];
            int b1 = onWhite[o], g1 = onWhite[o + 1], r1 = onWhite[o + 2];
            int diff = ((b1 - b0) + (g1 - g0) + (r1 - r0)) / 3;
            if (diff < -64) { inverted[i] = true; continue; }
            int a = Math.Clamp(255 - diff, 0, 255);
            if (a == 0) continue;
            rgba[o] = (byte)Math.Min(255, b0 * 255 / a);
            rgba[o + 1] = (byte)Math.Min(255, g0 * 255 / a);
            rgba[o + 2] = (byte)Math.Min(255, r0 * 255 / a);
            rgba[o + 3] = (byte)a;
        }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (!inverted[i]) continue;
                rgba[i * 4 + 3] = 255; // siyah, opak
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        int n = ny * w + nx;
                        if (inverted[n] || rgba[n * 4 + 3] != 0) continue;
                        rgba[n * 4] = rgba[n * 4 + 1] = rgba[n * 4 + 2] = 255;
                        rgba[n * 4 + 3] = 220;
                    }
            }

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++) Marshal.Copy(rgba, y * w * 4, data.Scan0 + y * data.Stride, w * 4);
        }
        finally { bmp.UnlockBits(data); }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return new CursorShape(id, ii.xHotspot, ii.yHotspot, w, h, ms.ToArray());
    }

    private static byte[] DrawOn(IntPtr hCursor, int w, int h, Color bg)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(bg);
            var hdc = g.GetHdc();
            try { Native.DrawIconEx(hdc, 0, 0, hCursor, w, h, 0, IntPtr.Zero, Native.DI_NORMAL); }
            finally { g.ReleaseHdc(hdc); }
        }
        var buf = new byte[w * h * 4];
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < h; y++) Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * w * 4, w * 4);
        }
        finally { bmp.UnlockBits(data); }
        return buf;
    }
}
