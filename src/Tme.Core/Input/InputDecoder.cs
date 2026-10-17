using System.Buffers.Binary;
using System.Text;
using Tme.Core.Protocol;

namespace Tme.Core.Input;

/// <summary>Girdi mesajlarını kodlar/çözer (docs/PROTOKOL.md §6). Kodlayıcı controller'da, çözücü host'ta.</summary>
public static class InputCodec
{
    public static byte[] MouseMove(ushort x, ushort y)
    {
        var b = new byte[5];
        b[0] = (byte)InputKind.MouseMove;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), x);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(3), y);
        return b;
    }

    public static byte[] MouseButton(byte button, bool down) => [(byte)InputKind.MouseButton, button, (byte)(down ? 1 : 0)];

    public static byte[] Wheel(short dx, short dy)
    {
        var b = new byte[5];
        b[0] = (byte)InputKind.Wheel;
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(1), dx);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(3), dy);
        return b;
    }

    public static byte[] Key(ushort scan, bool down)
    {
        var b = new byte[4];
        b[0] = (byte)InputKind.Key;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), scan);
        b[3] = (byte)(down ? 1 : 0);
        return b;
    }

    public static byte[] Text(string text)
    {
        var t = Encoding.UTF8.GetBytes(text);
        var b = new byte[1 + t.Length];
        b[0] = (byte)InputKind.Text;
        t.CopyTo(b, 1);
        return b;
    }

    public static byte[] ReleaseAll() => [(byte)InputKind.ReleaseAll];
    public static byte[] SecureAttention() => [(byte)InputKind.SecureAttention];
}
