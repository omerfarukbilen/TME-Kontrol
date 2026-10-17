using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

/// <summary>
/// Güvenli kanal üzerinde çoklama: öncelikli gönderim kuyruğu, kontrol JSON'u, video/girdi mesajları
/// ve akış kontrollü stream'ler. docs/PROTOKOL.md §4.
/// </summary>
public sealed class Mux : IStreamMux, IControlChannel, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly SecureChannel _channel;
    private readonly bool _isHost;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Gönderim: üç öncelik kuyruğu + sinyal
    // Kuyruk öğesi: çerçeve ya da FlushAsync işaretçisi (Frame null, Flush dolu).
    private readonly record struct SendItem(byte[]? Frame, TaskCompletionSource? Flush);
    private readonly ConcurrentQueue<SendItem>[] _sendQueues =
        [new ConcurrentQueue<SendItem>(), new ConcurrentQueue<SendItem>(), new ConcurrentQueue<SendItem>()];
    private readonly SemaphoreSlim _sendSignal = new(0);
    private long _pendingNormalBytes;

    private readonly ConcurrentDictionary<uint, MuxStream> _streams = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<MuxStream>> _pendingOpens = new();
    private int _nextStreamId;

    private long _lastRecvTicks = Stopwatch.GetTimestamp();
    private double _rttMs;

    private Task _sendLoop = Task.CompletedTask;
    // Düzenli kapanış: gönderim durur, alınanlar dağıtılmadan atılır (DisposeAsync).
    private volatile bool _closing;
    private int _disposed;

    public event Action<MsgType, ReadOnlyMemory<byte>>? MessageReceived;
    public event Action<JsonElement>? ControlReceived;
    public event Action<Exception?>? Closed;
    public Func<StreamTarget, CancellationToken, Task<Stream>>? StreamAcceptHandler { get; set; }

    /// <summary>Oturum kapanışında bye için <see cref="FlushAsync"/> azami beklemesi.</summary>
    public static readonly TimeSpan CloseFlushTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Kapanışta karşı tarafın EOF'unu bekleme süresi. Okunmamış veri varken soketi kapatmak RST gönderir ve
    /// karşı taraf henüz okumadığı kayıtları (bye dahil) kaybeder; bu yüzden önce FIN, sonra boşaltma.
    /// </summary>
    public static readonly TimeSpan CloseLingerTimeout = TimeSpan.FromSeconds(1);

    public Task Completion => _completion.Task;
    public double RttMs => _rttMs;
    public long PendingNormalBytes => Interlocked.Read(ref _pendingNormalBytes);

    public Mux(SecureChannel channel, bool isHost)
    {
        _channel = channel;
        _isHost = isHost;
        _nextStreamId = isHost ? 2 : 1; // host çift, controller tek
    }

    public void Start()
    {
        _sendLoop = Task.Run(SendLoop);
        _ = Task.Run(ReceiveLoop);
        _ = Task.Run(PingLoop);
    }

    // ---- Gönderim ----
    private void Enqueue(Priority prio, byte[] framed) => Enqueue(prio, new SendItem(framed, null));

    private void Enqueue(Priority prio, SendItem item)
    {
        _sendQueues[(int)prio].Enqueue(item);
        _sendSignal.Release();
    }

    /// <summary>
    /// Bu çağrıdan önce kuyruğa alınmış tüm mesajlar kanala yazılana dek bekler (her öncelik kuyruğuna bir
    /// işaretçi koyar; kuyruklar FIFO olduğundan işaretçi işlendiğinde öncekiler yazılmıştır).
    /// Süre dolarsa ya da mux kapanırsa false döner. Kapanışta bye'ın karşıya gitmesi için.
    /// </summary>
    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        if (_cts.IsCancellationRequested) return false;
        var markers = new Task[_sendQueues.Length];
        try
        {
            for (int i = 0; i < _sendQueues.Length; i++)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                markers[i] = tcs.Task;
                Enqueue((Priority)i, new SendItem(null, tcs));
            }
        }
        catch (ObjectDisposedException) { return false; }
        var all = Task.WhenAll(markers);
        await Task.WhenAny(all, _completion.Task, Task.Delay(timeout)).ConfigureAwait(false);
        return all.IsCompletedSuccessfully;
    }

    /// <summary>Mux çerçevesi: type(1) + channel(4) + payload.</summary>
    private static byte[] Frame(MsgType type, uint channel, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[5 + payload.Length];
        buf[0] = (byte)type;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1), channel);
        payload.CopyTo(buf.AsSpan(5));
        return buf;
    }

    public ValueTask SendAsync(MsgType type, uint channel, ReadOnlyMemory<byte> payload, Priority prio, CancellationToken ct = default)
    {
        var framed = Frame(type, channel, payload.Span);
        if (prio == Priority.Normal) Interlocked.Add(ref _pendingNormalBytes, framed.Length);
        Enqueue(prio, framed);
        return ValueTask.CompletedTask;
    }

    private async Task SendLoop()
    {
        int lowSkip = 0;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _sendSignal.WaitAsync(_cts.Token).ConfigureAwait(false);
                if (_closing) return;
                // Sinyal başına bir mesaj gönder; önceliğe göre seç.
                SendItem item;
                if (_sendQueues[(int)Priority.High].TryDequeue(out item)) { }
                else if (lowSkip < 8 && _sendQueues[(int)Priority.Normal].TryDequeue(out item)) lowSkip++;
                else if (_sendQueues[(int)Priority.Low].TryDequeue(out item)) lowSkip = 0;
                else if (_sendQueues[(int)Priority.Normal].TryDequeue(out item)) lowSkip++;

                if (item.Flush is not null) { item.Flush.TrySetResult(); continue; }
                var frame = item.Frame;
                if (frame is null) continue;
                if (frame.Length >= 5 && (frame[0] == (byte)MsgType.VideoFrame || frame[0] == (byte)MsgType.VideoH264))
                    Interlocked.Add(ref _pendingNormalBytes, -frame.Length);
                await _channel.WriteRecordAsync(frame, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
    }

    // ---- Alım ----
    private async Task ReceiveLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (buf, len) = await _channel.ReadRecordAsync(_cts.Token).ConfigureAwait(false);
                _lastRecvTicks = Stopwatch.GetTimestamp();
                try { if (!_closing) Dispatch(buf.AsMemory(0, len)); }
                finally { SecureChannel.ReturnBuffer(buf); }
            }
        }
        catch (OperationCanceledException) { Fail(null); }
        catch (Exception) when (_closing) { Fail(null); } // kapanışta boşaltma bitti (EOF/hata)
        catch (EndOfStreamException ex)
        {
            Fail(ex);
            // Karşı taraf yazmayı bitirdi: biz de FIN gönderelim ki onun kapanış beklemesi hemen bitsin.
            _ = _channel.ShutdownSendAsync(CloseLingerTimeout).AsTask();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Dispatch(ReadOnlyMemory<byte> record)
    {
        if (record.Length < 5) return;
        var span = record.Span;
        var type = (MsgType)span[0];
        uint channel = BinaryPrimitives.ReadUInt32LittleEndian(span[1..]);
        var payload = record[5..];

        switch (type)
        {
            case MsgType.Control:
                var el = JsonSerializer.Deserialize<JsonElement>(payload.Span);
                ControlReceived?.Invoke(el.Clone());
                break;
            case MsgType.Ping:
                _ = SendAsync(MsgType.Pong, 0, payload, Priority.High);
                break;
            case MsgType.Pong:
                long sentTicks = BinaryPrimitives.ReadInt64LittleEndian(payload.Span);
                _rttMs = Stopwatch.GetElapsedTime(sentTicks).TotalMilliseconds;
                break;
            case MsgType.VideoFrame:
            case MsgType.VideoH264:
            case MsgType.VideoAck:
            case MsgType.Input:
                MessageReceived?.Invoke(type, payload);
                break;
            case MsgType.StreamOpen:
                _ = HandleStreamOpen(channel, payload.ToArray());
                break;
            case MsgType.StreamOpenResult:
                HandleStreamOpenResult(channel, payload.Span);
                break;
            case MsgType.StreamData:
                if (_streams.TryGetValue(channel, out var ds)) ds.OnData(payload.ToArray());
                break;
            case MsgType.StreamClose:
                if (_streams.TryGetValue(channel, out var cs)) cs.OnRemoteClose();
                break;
            case MsgType.StreamCredit:
                if (_streams.TryGetValue(channel, out var crs))
                    crs.OnCredit((int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Span));
                break;
        }
    }

    // ---- Kontrol kanalı ----
    public ValueTask SendControlAsync(object message, CancellationToken ct = default)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, JsonOpts);
        return SendAsync(MsgType.Control, 0, json, Priority.High, ct);
    }

    // ---- Stream açma (yerel) ----
    public async Task<Stream> OpenStreamAsync(StreamTarget target, CancellationToken ct = default)
    {
        uint id = (uint)Interlocked.Add(ref _nextStreamId, 2) - 2;
        var tcs = new TaskCompletionSource<MuxStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingOpens[id] = tcs;
        var stream = new MuxStream(this, id);
        _streams[id] = stream;
        try
        {
            await SendAsync(MsgType.StreamOpen, id, target.ToJsonBytes(), Priority.High, ct).ConfigureAwait(false);
            using (ct.Register(() => tcs.TrySetCanceled(ct)))
                return await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            _streams.TryRemove(id, out _);
            _pendingOpens.TryRemove(id, out _);
            throw;
        }
    }

    private async Task HandleStreamOpen(uint id, byte[] json)
    {
        // Karşı taraf bize stream açmak istedi.
        if (StreamAcceptHandler is null)
        {
            await SendStreamOpenResultAsync(id, false, "Stream kabul edilmiyor.").ConfigureAwait(false);
            return;
        }
        StreamTarget target;
        try { target = StreamTarget.FromJson(json); }
        catch (Exception ex) { await SendStreamOpenResultAsync(id, false, "Geçersiz hedef: " + ex.Message).ConfigureAwait(false); return; }

        Stream endpoint;
        try { endpoint = await StreamAcceptHandler(target, _cts.Token).ConfigureAwait(false); }
        catch (Exception ex) { await SendStreamOpenResultAsync(id, false, ex.Message).ConfigureAwait(false); return; }

        var mstream = new MuxStream(this, id);
        _streams[id] = mstream;
        await SendStreamOpenResultAsync(id, true, null).ConfigureAwait(false);
        _ = StreamPump.PumpAsync(endpoint, mstream, ct: _cts.Token);
    }

    private void HandleStreamOpenResult(uint id, ReadOnlySpan<byte> payload)
    {
        if (!_pendingOpens.TryRemove(id, out var tcs)) return;
        bool ok = payload.Length > 0 && payload[0] == 1;
        if (ok)
        {
            if (_streams.TryGetValue(id, out var s)) tcs.TrySetResult(s);
        }
        else
        {
            string msg = payload.Length > 1 ? System.Text.Encoding.UTF8.GetString(payload[1..]) : "Stream açılamadı.";
            _streams.TryRemove(id, out _);
            tcs.TrySetException(new StreamOpenException(msg));
        }
    }

    private ValueTask SendStreamOpenResultAsync(uint id, bool ok, string? error)
    {
        var errBytes = ok || error is null ? [] : System.Text.Encoding.UTF8.GetBytes(error);
        var payload = new byte[1 + errBytes.Length];
        payload[0] = (byte)(ok ? 1 : 0);
        errBytes.CopyTo(payload, 1);
        return SendAsync(MsgType.StreamOpenResult, id, payload, Priority.High);
    }

    internal ValueTask SendStreamDataAsync(uint id, ReadOnlyMemory<byte> data, CancellationToken ct)
        => SendAsync(MsgType.StreamData, id, data, Priority.Low, ct);

    internal ValueTask SendStreamCloseAsync(uint id, byte reason, CancellationToken ct)
        => SendAsync(MsgType.StreamClose, id, new[] { reason }, Priority.High, ct);

    internal ValueTask SendStreamCreditAsync(uint id, int bytes, CancellationToken ct)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)bytes);
        return SendAsync(MsgType.StreamCredit, id, p, Priority.High, ct);
    }

    internal void RemoveStream(uint id) => _streams.TryRemove(id, out _);

    // ---- Ping ----
    private async Task PingLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                var p = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(p, Stopwatch.GetTimestamp());
                await SendAsync(MsgType.Ping, 0, p, Priority.High, _cts.Token).ConfigureAwait(false);
                if (Stopwatch.GetElapsedTime(_lastRecvTicks) > TimeSpan.FromSeconds(15))
                    throw new IOException("Karşı taraftan 15 sn yanıt alınamadı.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception? ex)
    {
        if (!_cts.IsCancellationRequested) _cts.Cancel();
        foreach (var s in _streams.Values) s.OnRemoteClose();
        foreach (var o in _pendingOpens.Values) o.TrySetException(ex ?? new IOException("Bağlantı kapandı."));
        _completion.TrySetResult();
        Closed?.Invoke(ex);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (!_cts.IsCancellationRequested) await LingerAsync().ConfigureAwait(false);
        if (!_cts.IsCancellationRequested) _cts.Cancel();
        _completion.TrySetResult();
        await _channel.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
        _sendSignal.Dispose();
    }

    /// <summary>
    /// Düzenli kapanış: gönderim döngüsü (yazdığı kaydı bitirip) durur, yazma yönü kapanır (FIN), karşı taraf
    /// EOF verene dek gelenler okunup atılır. Böylece soket okunmamış veriyle kapanmaz (RST yok) ve karşı
    /// taraf kendisine yazılmış her kaydı, bye dahil, okuyabilir. Süre dolarsa ya da FIN desteklenmezse sert kapanış.
    /// </summary>
    private async Task LingerAsync()
    {
        _closing = true;
        try { _sendSignal.Release(); } catch (ObjectDisposedException) { return; }
        var deadline = Task.Delay(CloseLingerTimeout);
        if (await Task.WhenAny(_sendLoop, deadline).ConfigureAwait(false) != _sendLoop) return;
        if (!await _channel.ShutdownSendAsync(CloseLingerTimeout).ConfigureAwait(false)) return;
        await Task.WhenAny(_completion.Task, deadline).ConfigureAwait(false);
    }
}
