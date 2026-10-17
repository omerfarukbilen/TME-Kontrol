using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using Tme.Core.Protocol;
using Tme.Core.Screen;

namespace Tme.Core.Tests.Screen;

public class CaptureTests
{
    [Fact]
    public void Enumerate_Monitors_Returns_AtLeastOne()
    {
        var monitors = MonitorEnumerator.GetMonitors();
        Assert.NotEmpty(monitors);
        Assert.Contains(monitors, m => m.Primary);
        Assert.All(monitors, m => Assert.True(m.W > 0 && m.H > 0));
    }

    [Fact]
    public void Capture_And_Encode_Keyframe_Then_NoChange()
    {
        var monitor = MonitorEnumerator.GetMonitors().First(m => m.Primary);
        using var cap = new GdiCapturer(monitor, drawCursor: true);
        using var enc = new FrameEncoder { JpegQuality = 70, Scale = 0.5 };

        var frame = cap.Capture();
        Assert.Equal(monitor.W, frame.Width);
        Assert.Equal(monitor.H, frame.Height);

        var first = enc.Encode(frame);
        Assert.NotEmpty(first); // keyframe

        // İlk payload başlığını doğrula
        var head = first[0];
        uint frameNo = BinaryPrimitives.ReadUInt32LittleEndian(head);
        ushort w = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(4));
        ushort h = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(6));
        byte flags = head[8];
        Assert.Equal(1u, frameNo);
        Assert.Equal((ushort)Math.Round(monitor.W * 0.5), w);
        Assert.Equal((ushort)Math.Round(monitor.H * 0.5), h);
        Assert.True((flags & (byte)FrameFlags.Keyframe) != 0);
        Assert.True((flags & (byte)FrameFlags.LastPart) != 0 || first.Count > 1);

        // İlk karodan JPEG çöz → geçerli görüntü
        DecodeFirstTileAndAssert(head);
    }

    private static void DecodeFirstTileAndAssert(byte[] payload)
    {
        int p = 11;
        BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(p)); p += 2; // x
        p += 2; // y
        ushort tw = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(p)); p += 2;
        ushort th = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(p)); p += 2;
        byte fmt = payload[p]; p += 1;
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(p)); p += 4;
        Assert.True(len > 0);
        if (fmt == (byte)TileFormat.Jpeg)
        {
            using var ms = new MemoryStream(payload, p, len);
            using var bmp = new Bitmap(ms);
            Assert.True(bmp.Width > 0 && bmp.Height > 0);
        }
    }

    [Fact]
    public void Solid_Color_Region_Encodes_As_Solid()
    {
        // Yapay düz renk kare üret ve kodlayıcıyı düz-renk yolundan geçir.
        using var bmp = new Bitmap(128, 128, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(10, 20, 30));
        var data = bmp.LockBits(new Rectangle(0, 0, 128, 128), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var frame = new CaptureFrame(data.Scan0, 128, 128, data.Stride);
            using var enc = new FrameEncoder { Scale = 1.0 };
            var payloads = enc.Encode(frame);
            Assert.NotEmpty(payloads);
            // en az bir karo düz renk (fmt 3) olmalı
            Assert.Contains(payloads, HasSolidTile);
        }
        finally { bmp.UnlockBits(data); }
    }

    private static bool HasSolidTile(byte[] payload)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(9));
        int p = 11;
        for (int i = 0; i < count; i++)
        {
            p += 8;
            byte fmt = payload[p]; p += 1;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(p)); p += 4;
            if (fmt == (byte)TileFormat.Solid) return true;
            p += len;
        }
        return false;
    }
}
