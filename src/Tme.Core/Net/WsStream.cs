using System.Net.WebSockets;

namespace Tme.Core.Net;

/// <summary>
/// WebSocket'i bayt akışı olarak sunar (docs/PROTOKOL.md "WebSocket taşıma").
/// Yazılan baytlar binary mesajlar olarak gider; okunan binary mesajların (ve parçalarının) sınırları yok sayılır.
/// Tek okuyucu + çok yazıcı güvenlidir (yazmalar kilitle sıralanır). Dispose kapanış el sıkışmasını başlatır.
/// </summary>
public sealed class WebSocketStream : Stream
{
    /// <summary>Tek bir binary mesajın azami boyu; daha büyük yazmalar bölünür.</summary>
    public const int MaxSendMessage = 64 * 1024;
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private readonly WebSocket _ws;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;
    private int _reading;
    private bool _eof;

    public WebSocketStream(WebSocket ws) => _ws = ws;

    public WebSocket WebSocket => _ws;
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        if (_eof) return 0;
        Interlocked.Exchange(ref _reading, 1);
        try
        {
            while (true)
            {
                if (_ws.State is WebSocketState.Closed or WebSocketState.CloseReceived or WebSocketState.Aborted)
                {
                    _eof = true;
                    return 0;
                }
                ValueWebSocketReceiveResult r;
                try { r = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _ws.State == WebSocketState.Closed) { _eof = true; return 0; }
                    throw new IOException("WebSocket bağlantısı koptu: " + ex.Message, ex);
                }

                if (r.MessageType == WebSocketMessageType.Close)
                {
                    _eof = true;
                    await ReplyCloseAsync().ConfigureAwait(false);
                    return 0;
                }
                if (r.MessageType != WebSocketMessageType.Binary)
                {
                    _eof = true;
                    await CloseOutputAsync(WebSocketCloseStatus.InvalidMessageType).ConfigureAwait(false);
                    throw new InvalidDataException("WebSocket üzerinden yalnız binary mesaj kabul edilir.");
                }
                // Boş çerçeve akış sonu değildir: bir sonrakini bekle.
                if (r.Count > 0) return r.Count;
            }
        }
        finally { Interlocked.Exchange(ref _reading, 0); }
    }

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (buffer.Length > 0)
            {
                int n = Math.Min(buffer.Length, MaxSendMessage);
                try { await _ws.SendAsync(buffer[..n], WebSocketMessageType.Binary, true, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
                {
                    throw new IOException("WebSocket'e yazılamadı: " + ex.Message, ex);
                }
                buffer = buffer[n..];
            }
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>Karşı taraf kapattı: kapanış çerçevesini yanıtla (el sıkışmayı tamamla).</summary>
    private async Task ReplyCloseAsync()
    {
        if (_ws.State != WebSocketState.CloseReceived) return;
        await CloseOutputAsync(WebSocketCloseStatus.NormalClosure).ConfigureAwait(false);
    }

    private async Task CloseOutputAsync(WebSocketCloseStatus status)
    {
        try
        {
            using var cts = new CancellationTokenSource(CloseTimeout);
            await _writeLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await _ws.CloseOutputAsync(status, null, cts.Token).ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }
        catch { /* kapanışta hata yut */ }
    }

    private async Task DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await CloseOutputAsync(WebSocketCloseStatus.NormalClosure).ConfigureAwait(false);

        // Okuyan yoksa karşı tarafın kapanış onayını kısa süre bekle (temiz el sıkışma).
        if (Volatile.Read(ref _reading) == 0 && _ws.State == WebSocketState.CloseSent)
        {
            var scratch = new byte[1024];
            try
            {
                using var cts = new CancellationTokenSource(CloseTimeout);
                while (_ws.State == WebSocketState.CloseSent)
                {
                    var r = await _ws.ReceiveAsync(scratch.AsMemory(), cts.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch { }
        }
        _ws.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeCoreAsync().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await DisposeCoreAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
