using System.Buffers.Binary;
using Tme.Core.Protocol;

namespace Tme.Core.Codecs;

/// <summary>
/// VideoH264 (0x22) payload'ı: <c>frameNo:u32 · w:u16 · h:u16 · flags:u8 · data</c> (PROTOKOL §5b).
/// flags bit0 = IDR, bit1 = son parça. Büyük kareler aynı frameNo ile parçalanır.
/// </summary>
public static class H264Packetizer
{
    public const int HeaderSize = 9;
    public const int MaxChunk = 900 * 1024;

    public static List<byte[]> Build(uint frameNo, int w, int h, bool keyframe, ReadOnlySpan<byte> data, int maxChunk = MaxChunk)
    {
        var parts = new List<byte[]>();
        int off = 0;
        do
        {
            int n = Math.Min(maxChunk, data.Length - off);
            bool last = off + n >= data.Length;
            var buf = new byte[HeaderSize + n];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, frameNo);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4), (ushort)w);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6), (ushort)h);
            byte flags = 0;
            if (keyframe) flags |= (byte)FrameFlags.Keyframe;
            if (last) flags |= (byte)FrameFlags.LastPart;
            buf[8] = flags;
            data.Slice(off, n).CopyTo(buf.AsSpan(HeaderSize));
            parts.Add(buf);
            off += n;
        } while (off < data.Length);
        return parts;
    }
}
