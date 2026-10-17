using System.Buffers.Binary;
using System.Net.Sockets;

namespace Tme.Core.Tunnels;

/// <summary>
/// UDP datagramlarını mux stream'i üzerinde len:u16 + data olarak çerçeveler (docs/PROTOKOL.md §4, UDP akışı).
/// Stream.Write → datagramları ayrıştırıp gönderir; Stream.Read → gelen datagramı çerçeveleyerek döndürür.
/// </summary>
public sealed class DatagramFramingStream : Stream
{
    private readonly UdpClient _udp;
    private readonly List<byte> _writeAccum = new();
    private readonly Queue<byte[]> _readQueue = new();
    private byte[]? _readCur;
    private int _readPos;

    public DatagramFramingStream(UdpClient connectedUdp) => _udp = connectedUdp;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        _writeAccum.AddRange(buffer.ToArray());
        while (_writeAccum.Count >= 2)
        {
            int len = _writeAccum[0] | (_writeAccum[1] << 8);
            if (_writeAccum.Count < 2 + len) break;
            var datagram = _writeAccum.GetRange(2, len).ToArray();
            _writeAccum.RemoveRange(0, 2 + len);
            try { await _udp.SendAsync(datagram, ct).ConfigureAwait(false); } catch { }
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_readCur is null || _readPos >= _readCur.Length)
        {
            if (_readQueue.Count > 0) { _readCur = _readQueue.Dequeue(); _readPos = 0; continue; }
            UdpReceiveResult res;
            try { res = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return 0; }
            catch { return 0; }
            var framed = new byte[2 + res.Buffer.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)res.Buffer.Length);
            res.Buffer.CopyTo(framed, 2);
            _readQueue.Enqueue(framed);
        }
        int n = Math.Min(buffer.Length, _readCur.Length - _readPos);
        _readCur.AsSpan(_readPos, n).CopyTo(buffer.Span);
        _readPos += n;
        return n;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set { } }
    public override void Flush() { }
    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] b, int o, int c) => WriteAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _udp.Dispose(); base.Dispose(disposing); }
}
