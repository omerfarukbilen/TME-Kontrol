using System.Buffers.Binary;
using System.Net.Sockets;

namespace Tme.Core.Net;

/// <summary>Little-endian okuma/yazma yardımcıları ve tam-tampon akış işlemleri.</summary>
internal static class ByteIO
{
    public static async Task ReadExactlyAsync(this Stream s, Memory<byte> buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await s.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Bağlantı beklenenden önce kapandı.");
            read += n;
        }
    }

    public static async Task<byte[]> ReadExactlyAsync(this Stream s, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        await s.ReadExactlyAsync(buf.AsMemory(), ct).ConfigureAwait(false);
        return buf;
    }

    public sealed class Writer(byte[] buffer)
    {
        private int _pos;
        public int Position => _pos;
        public void U8(byte v) => buffer[_pos++] = v;
        public void U16(ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(_pos), v); _pos += 2; }
        public void U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(_pos), v); _pos += 4; }
        public void I64(long v) { BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(_pos), v); _pos += 8; }
        public void Bytes(ReadOnlySpan<byte> v) { v.CopyTo(buffer.AsSpan(_pos)); _pos += v.Length; }
    }

    public ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = 0;
        public int Remaining => _data.Length - _pos;
        public byte U8() => _data[_pos++];
        public ushort U16() { var v = BinaryPrimitives.ReadUInt16LittleEndian(_data[_pos..]); _pos += 2; return v; }
        public uint U32() { var v = BinaryPrimitives.ReadUInt32LittleEndian(_data[_pos..]); _pos += 4; return v; }
        public long I64() { var v = BinaryPrimitives.ReadInt64LittleEndian(_data[_pos..]); _pos += 8; return v; }
        public ReadOnlySpan<byte> Bytes(int n) { var v = _data.Slice(_pos, n); _pos += n; return v; }
        public ReadOnlySpan<byte> Rest() { var v = _data[_pos..]; _pos = _data.Length; return v; }
    }

    public static void TryNoDelay(this Socket socket)
    {
        try { socket.NoDelay = true; } catch { /* yok say */ }
    }
}
