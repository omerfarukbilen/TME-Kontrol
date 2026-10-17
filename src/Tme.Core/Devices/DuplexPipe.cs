using System.Threading.Channels;

namespace Tme.Core.Devices;

/// <summary>
/// Bellek içi çift yönlü stream çifti. Host tarafında Mux'a bir uç verilir, diğer uçta köprü (seri/USB-IP)
/// mantığı çalışır. Bir uç kapanınca karşı uç okumada 0 (EOF) alır.
/// </summary>
public static class DuplexPipe
{
    public static (Stream A, Stream B) CreatePair(int capacity = 64)
    {
        var ab = Channel.CreateBounded<byte[]>(capacity);
        var ba = Channel.CreateBounded<byte[]>(capacity);
        return (new End(ba.Reader, ab.Writer), new End(ab.Reader, ba.Writer));
    }

    private sealed class End(ChannelReader<byte[]> reader, ChannelWriter<byte[]> writer) : Stream
    {
        private byte[]? _cur;
        private int _pos;
        private int _disposed;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_cur is null || _pos >= _cur.Length)
            {
                if (_disposed != 0) return 0;
                try
                {
                    if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false)) return 0;
                }
                catch (ChannelClosedException) { return 0; }
                if (reader.TryRead(out _cur)) _pos = 0;
            }
            int n = Math.Min(buffer.Length, _cur.Length - _pos);
            _cur.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0) return;
            try { await writer.WriteAsync(buffer.ToArray(), ct).ConfigureAwait(false); }
            catch (ChannelClosedException) { throw new IOException("Karşı uç kapandı."); }
        }

        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] b, int o, int c) => WriteAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => ReadAsync(b.AsMemory(o, c), ct).AsTask();
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) => WriteAsync(b.AsMemory(o, c), ct).AsTask();
        public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) writer.TryComplete();
            base.Dispose(disposing);
        }
    }
}
