using System.Threading.Channels;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

/// <summary>
/// Mux üzerinde tek bir çift yönlü, kredi tabanlı akış kontrollü stream. docs/PROTOKOL.md §4.
/// </summary>
public sealed class MuxStream : Stream
{
    private readonly Mux _mux;
    private readonly uint _streamId;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private byte[]? _current;
    private int _currentPos;

    // Giden akış kontrolü: karşı tarafın bize verdiği kredi kadar yazabiliriz.
    private long _sendCreditAvailable = Wire.StreamInitialWindow;
    private readonly object _creditLock = new();
    private TaskCompletionSource? _creditWaiter;

    // Gelen akış kontrolü: tükettiğimiz baytları sayıp karşı tarafa kredi iade ederiz.
    private int _consumedSinceCredit;

    private volatile bool _remoteClosed;
    private volatile bool _localClosed;
    private int _disposed;

    internal MuxStream(Mux mux, uint streamId)
    {
        _mux = mux;
        _streamId = streamId;
    }

    public uint StreamId => _streamId;

    // ---- Mux tarafından çağrılır ----
    internal void OnData(byte[] data)
    {
        if (_remoteClosed || _localClosed) return;
        _incoming.Writer.TryWrite(data);
    }

    internal void OnRemoteClose()
    {
        _remoteClosed = true;
        _incoming.Writer.TryComplete();
    }

    internal void OnCredit(int bytes)
    {
        TaskCompletionSource? toWake = null;
        lock (_creditLock)
        {
            _sendCreditAvailable += bytes;
            toWake = _creditWaiter;
            _creditWaiter = null;
        }
        toWake?.TrySetResult();
    }

    /// <summary>En az 1 bayt kredi olana kadar bekler, sonra ayrılabilecek bayt miktarını döndürür (kredi düşülür).</summary>
    private async ValueTask<int> AcquireCreditAsync(int want, CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (_creditLock)
            {
                if (_sendCreditAvailable > 0)
                {
                    int take = (int)Math.Min(want, _sendCreditAvailable);
                    _sendCreditAvailable -= take;
                    return take;
                }
                _creditWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _creditWaiter.Task;
            }
            using (ct.Register(() => { lock (_creditLock) _creditWaiter?.TrySetCanceled(ct); }))
                await wait.ConfigureAwait(false);
        }
    }

    // ---- Stream API ----
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return 0;
        while (_current is null || _currentPos >= _current.Length)
        {
            if (!await _incoming.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                return 0; // uzak taraf kapandı, tampon boşaldı
            if (_incoming.Reader.TryRead(out var chunk))
            {
                _current = chunk;
                _currentPos = 0;
            }
        }
        int n = Math.Min(buffer.Length, _current.Length - _currentPos);
        _current.AsSpan(_currentPos, n).CopyTo(buffer.Span);
        _currentPos += n;
        ReturnCredit(n, ct);
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    private void ReturnCredit(int n, CancellationToken ct)
    {
        _consumedSinceCredit += n;
        if (_consumedSinceCredit >= Wire.StreamCreditThreshold)
        {
            int give = _consumedSinceCredit;
            _consumedSinceCredit = 0;
            _ = _mux.SendStreamCreditAsync(_streamId, give, ct);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (_localClosed) throw new IOException("Stream kapalı.");
        int offset = 0;
        while (offset < buffer.Length)
        {
            if (_remoteClosed) throw new IOException("Karşı taraf stream'i kapattı.");
            int want = Math.Min(Wire.MaxStreamDataChunk, buffer.Length - offset);
            int chunk = await AcquireCreditAsync(want, ct).ConfigureAwait(false);
            await _mux.SendStreamDataAsync(_streamId, buffer.Slice(offset, chunk), ct).ConfigureAwait(false);
            offset += chunk;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _localClosed = true;
        if (!_remoteClosed)
            _ = _mux.SendStreamCloseAsync(_streamId, 0, CancellationToken.None);
        _mux.RemoveStream(_streamId);
        _incoming.Writer.TryComplete();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _localClosed = true;
        if (!_remoteClosed)
            await _mux.SendStreamCloseAsync(_streamId, 0, CancellationToken.None).ConfigureAwait(false);
        _mux.RemoveStream(_streamId);
        _incoming.Writer.TryComplete();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
