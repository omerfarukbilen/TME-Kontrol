using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Tme.Core.Protocol;

namespace Tme.Core.Screen;

/// <summary>
/// Kareleri 64×64 karo farkıyla kodlar; değişen bölgeleri JPEG veya düz renk olarak VideoFrame
/// payload'larına paketler. docs/PROTOKOL.md §5. İş parçacığı-güvenli değildir (tek yakalama döngüsü).
/// </summary>
public sealed class FrameEncoder : IDisposable
{
    private const int Tile = 64;
    private const int MaxPayload = 900 * 1024; // mesaj başına ~900 KiB (kayıt sınırının altında)

    private int _jpegQuality = 70;
    private double _scale = 1.0;
    private uint _frameNo;

    private byte[]? _prev;      // önceki kare BGRA (çıkış çözünürlüğü)
    private int _outW, _outH;
    private readonly ImageCodecInfo _jpegCodec = GetJpegCodec();
    private Bitmap? _scaleTarget;

    public int JpegQuality { get => _jpegQuality; set => _jpegQuality = Math.Clamp(value, 10, 95); }
    public double Scale { get => _scale; set => _scale = Math.Clamp(value, 0.25, 1.0); }

    /// <summary>Bir sonraki Encode çağrısı tam kare (keyframe) üretsin.</summary>
    public void ForceKeyframe() => _prev = null;

    /// <summary>Kareyi kodlar. Gönderilecek VideoFrame payload listesini döndürür (boşsa değişiklik yok).</summary>
    public IReadOnlyList<byte[]> Encode(CaptureFrame frame)
    {
        int outW = Math.Max(1, (int)Math.Round(frame.Width * _scale));
        int outH = Math.Max(1, (int)Math.Round(frame.Height * _scale));
        var cur = BuildCurrent(frame, outW, outH, out var curBitmap);
        using var _ = curBitmap;

        bool keyframe = _prev is null || _outW != outW || _outH != outH;
        var rects = keyframe
            ? new List<Rectangle> { new(0, 0, outW, outH) }
            : DiffTiles(_prev!, cur, outW, outH);

        _frameNo++;
        var payloads = new List<byte[]>();
        if (rects.Count > 0)
            payloads = BuildPayloads(curBitmap, cur, outW, outH, rects, keyframe);

        _prev = cur;
        _outW = outW; _outH = outH;
        return payloads;
    }

    // Yakalanan kareyi çıkış çözünürlüğünde yönetilen BGRA tampona çevirir.
    private byte[] BuildCurrent(CaptureFrame frame, int outW, int outH, out Bitmap bitmap)
    {
        using var src = new Bitmap(frame.Width, frame.Height, frame.Stride, PixelFormat.Format32bppRgb, frame.Bits);
        if (outW == frame.Width && outH == frame.Height)
        {
            bitmap = new Bitmap(src); // kopya (kaynak bits yeniden kullanılır)
        }
        else
        {
            if (_scaleTarget is null || _scaleTarget.Width != outW || _scaleTarget.Height != outH)
            {
                _scaleTarget?.Dispose();
                _scaleTarget = new Bitmap(outW, outH, PixelFormat.Format32bppRgb);
            }
            using (var g = Graphics.FromImage(_scaleTarget))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(src, 0, 0, outW, outH);
            }
            bitmap = new Bitmap(_scaleTarget);
        }
        return LockToArray(bitmap);
    }

    private static byte[] LockToArray(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int bytes = data.Stride * bmp.Height;
            var buf = new byte[bmp.Width * 4 * bmp.Height];
            // Stride farkını hesaba kat
            if (data.Stride == bmp.Width * 4)
            {
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            }
            else
            {
                for (int y = 0; y < bmp.Height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * bmp.Width * 4, bmp.Width * 4);
            }
            return buf;
        }
        finally { bmp.UnlockBits(data); }
    }

    // 64×64 karo farkı; satır bazında bitişik kirli karoları dikdörtgen haline getirir.
    private static List<Rectangle> DiffTiles(byte[] prev, byte[] cur, int w, int h)
    {
        var rects = new List<Rectangle>();
        int rowBytes = w * 4;
        for (int ty = 0; ty < h; ty += Tile)
        {
            int th = Math.Min(Tile, h - ty);
            int runStart = -1;
            for (int tx = 0; tx <= w; tx += Tile)
            {
                bool dirty = tx < w && TileDiffers(prev, cur, tx, ty, Math.Min(Tile, w - tx), th, rowBytes);
                if (dirty && runStart < 0) runStart = tx;
                else if (!dirty && runStart >= 0)
                {
                    rects.Add(new Rectangle(runStart, ty, Math.Min(tx, w) - runStart, th));
                    runStart = -1;
                }
            }
        }
        return rects;
    }

    private static bool TileDiffers(byte[] prev, byte[] cur, int x, int y, int tw, int th, int rowBytes)
    {
        int xb = x * 4, wb = tw * 4;
        for (int row = 0; row < th; row++)
        {
            int off = (y + row) * rowBytes + xb;
            if (!prev.AsSpan(off, wb).SequenceEqual(cur.AsSpan(off, wb))) return true;
        }
        return false;
    }

    private List<byte[]> BuildPayloads(Bitmap curBitmap, byte[] cur, int outW, int outH, List<Rectangle> rects, bool keyframe)
    {
        var encoded = new List<(Rectangle Rect, byte Fmt, byte[] Data)>(rects.Count);
        foreach (var r in rects)
        {
            if (TrySolid(cur, outW, r, out var color))
                encoded.Add((r, (byte)TileFormat.Solid, color));
            else
                encoded.Add((r, (byte)TileFormat.Jpeg, EncodeJpeg(curBitmap, r)));
        }

        // Payload'lara böl (mesaj başına boyut sınırı)
        var payloads = new List<byte[]>();
        int i = 0;
        while (i < encoded.Count)
        {
            var chunk = new List<(Rectangle, byte, byte[])>();
            int size = 11; // başlık
            while (i < encoded.Count)
            {
                int tileSize = 13 + encoded[i].Data.Length;
                if (chunk.Count > 0 && size + tileSize > MaxPayload) break;
                chunk.Add(encoded[i]);
                size += tileSize;
                i++;
            }
            bool last = i >= encoded.Count;
            payloads.Add(WritePayload(outW, outH, keyframe, last, chunk));
        }
        return payloads;
    }

    private byte[] WritePayload(int outW, int outH, bool keyframe, bool last, List<(Rectangle Rect, byte Fmt, byte[] Data)> tiles)
    {
        int size = 11 + tiles.Sum(t => 13 + t.Data.Length);
        var buf = new byte[size];
        int p = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p), _frameNo); p += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), (ushort)outW); p += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), (ushort)outH); p += 2;
        byte flags = 0;
        if (keyframe) flags |= (byte)FrameFlags.Keyframe;
        if (last) flags |= (byte)FrameFlags.LastPart;
        buf[p++] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), (ushort)tiles.Count); p += 2;
        foreach (var (rect, fmt, data) in tiles)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), (ushort)rect.X); p += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), (ushort)rect.Y); p += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), (ushort)rect.Width); p += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(p), (ushort)rect.Height); p += 2;
            buf[p++] = fmt;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p), (uint)data.Length); p += 4;
            data.CopyTo(buf.AsSpan(p)); p += data.Length;
        }
        return buf;
    }

    private static bool TrySolid(byte[] cur, int w, Rectangle r, out byte[] color)
    {
        int rowBytes = w * 4;
        int baseOff = r.Y * rowBytes + r.X * 4;
        byte b = cur[baseOff], g = cur[baseOff + 1], rr = cur[baseOff + 2];
        for (int y = 0; y < r.Height; y++)
        {
            int off = (r.Y + y) * rowBytes + r.X * 4;
            for (int x = 0; x < r.Width; x++)
            {
                int o = off + x * 4;
                if (cur[o] != b || cur[o + 1] != g || cur[o + 2] != rr) { color = []; return false; }
            }
        }
        color = [b, g, rr, 255];
        return true;
    }

    private byte[] EncodeJpeg(Bitmap full, Rectangle r)
    {
        using var region = full.Clone(r, PixelFormat.Format24bppRgb);
        using var ms = new MemoryStream();
        using var pars = new EncoderParameters(1);
        pars.Param[0] = new EncoderParameter(Encoder.Quality, (long)_jpegQuality);
        region.Save(ms, _jpegCodec, pars);
        return ms.ToArray();
    }

    private static ImageCodecInfo GetJpegCodec()
        => ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public void Dispose() => _scaleTarget?.Dispose();
}
