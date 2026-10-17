using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Tme.Core.Ether;

/// <summary>
/// Katman-2 köprü motoru: bir <see cref="IFrameChannel"/> (cihaz) ile Mux stream'i (karşı uç) arasında
/// her çerçeveyi <c>len:u16 · frame</c> olarak çerçeveleyip taşır. docs/PROTOKOL.md ether bölümü.
///
/// Bir <see cref="Stream"/> olarak sunulur; Mux bunu açılan stream ile <c>StreamPump</c> aracılığıyla eşler.
/// - <b>Okuma</b> (cihaz → karşı uç): cihazdan yakalanan çerçeveler çerçevelenip döndürülür.
/// - <b>Yazma</b> (karşı uç → cihaz): çerçeveler çözülüp cihaza enjekte edilir.
///
/// Döngü önleme: enjekte edilen her çerçevenin karması kısa süre tutulur; promiscuous yakalamada aynı çerçeve
/// görülürse elenir. MAC öğrenme: yalnızca gerekli yöndeki trafik karşı uca iletilir (cihaz tarafında olduğu
/// bilinen hedefe giden unicast köprüye verilmez). Broadcast/çok noktaya yayın her zaman iletilir ve biriktirilmez.
/// </summary>
public sealed class EtherBridgeStream : Stream
{
    private const int MaxFrameSize = 1522; // Ethernet + VLAN etiketi payı

    private readonly IFrameChannel _device;
    private readonly EtherStats _stats;
    private readonly EtherBridgeOptions _opt;
    private readonly CancellationTokenSource _cts;

    // Cihaz → karşı uç: yakalanan çerçeveler burada çerçevelenmiş olarak sıraya girer.
    private readonly Channel<byte[]> _outbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private byte[]? _readCurrent;
    private int _readPos;

    // Karşı uç → cihaz: gelen bayt akışından çerçeveleri topla.
    private readonly List<byte> _deframe = new(MaxFrameSize + 2);
    private int _wantFrameLen = -1;

    // Döngü önleme: son enjekte edilen çerçevelerin karması → zaman damgası.
    private readonly ConcurrentDictionary<ulong, long> _injected = new();

    // MAC öğrenme: MAC → (taraf, zaman damgası). true = cihaz tarafı, false = karşı uç (mux) tarafı.
    private readonly ConcurrentDictionary<ulong, (bool DeviceSide, long Ticks)> _macTable = new();

    private int _disposed;

    public EtherBridgeStream(IFrameChannel device, EtherStats stats, EtherBridgeOptions? options = null, CancellationToken ct = default)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _stats = stats ?? throw new ArgumentNullException(nameof(stats));
        _opt = options ?? EtherBridgeOptions.Default;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(CaptureLoopAsync);
    }

    // ---- Cihaz → karşı uç yakalama döngüsü ----
    private async Task CaptureLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                byte[]? frame = await _device.ReadFrameAsync(_cts.Token).ConfigureAwait(false);
                if (frame is null) break; // cihaz kapandı
                if (frame.Length < 14) continue; // geçersiz çerçeve (MAC başlıkları eksik)

                // Döngü önleme: bu çerçeveyi biz mi enjekte ettik?
                if (_opt.EnableLoopPrevention && WasRecentlyInjected(frame)) continue;

                if (_opt.EnableMacLearning)
                {
                    Learn(SrcMac(frame), deviceSide: true);
                    // Hedef cihaz tarafında biliniyorsa köprüye verme (yerel trafik).
                    if (!IsGroupAddress(frame) && KnownSide(DstMac(frame)) == true) continue;
                }

                var framed = new byte[2 + frame.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)frame.Length);
                frame.CopyTo(framed, 2);
                _stats.AddUp(frame.Length);
                _outbound.Writer.TryWrite(framed);
            }
        }
        catch (OperationCanceledException) { }
        catch { /* cihaz hatası: akış kapanır */ }
        finally { _outbound.Writer.TryComplete(); }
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
        while (_readCurrent is null || _readPos >= _readCurrent.Length)
        {
            if (!await _outbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) return 0;
            if (_outbound.Reader.TryRead(out var chunk)) { _readCurrent = chunk; _readPos = 0; }
        }
        int n = Math.Min(buffer.Length, _readCurrent.Length - _readPos);
        _readCurrent.AsSpan(_readPos, n).CopyTo(buffer.Span);
        _readPos += n;
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        // Gelen bayt akışından çerçeveleri topla ve her tamamlanan çerçeveyi cihaza enjekte et.
        for (int i = 0; i < buffer.Length; i++)
        {
            _deframe.Add(buffer.Span[i]);
            if (_wantFrameLen < 0)
            {
                if (_deframe.Count == 2)
                {
                    _wantFrameLen = _deframe[0] | (_deframe[1] << 8);
                    _deframe.Clear();
                    if (_wantFrameLen == 0 || _wantFrameLen > MaxFrameSize)
                        throw new InvalidDataException($"Geçersiz çerçeve uzunluğu: {_wantFrameLen}");
                }
                continue;
            }
            if (_deframe.Count == _wantFrameLen)
            {
                var frame = _deframe.ToArray();
                _deframe.Clear();
                _wantFrameLen = -1;
                await InjectAsync(frame, ct).ConfigureAwait(false);
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private async ValueTask InjectAsync(byte[] frame, CancellationToken ct)
    {
        if (frame.Length < 14) return;
        if (_opt.EnableLoopPrevention) RememberInjected(frame);
        if (_opt.EnableMacLearning) Learn(SrcMac(frame), deviceSide: false);
        _stats.AddDown(frame.Length);
        await _device.WriteFrameAsync(frame, ct).ConfigureAwait(false);
    }

    // ---- Döngü önleme ----
    private void RememberInjected(byte[] frame)
    {
        long now = Environment.TickCount64;
        _injected[Fnv1a(frame)] = now;
        PruneInjected(now);
    }

    private bool WasRecentlyInjected(byte[] frame)
    {
        long now = Environment.TickCount64;
        if (_injected.TryGetValue(Fnv1a(frame), out var t) && now - t <= _opt.LoopWindow.TotalMilliseconds)
        {
            _injected.TryRemove(Fnv1a(frame), out _); // bir kez ele
            return true;
        }
        return false;
    }

    private void PruneInjected(long now)
    {
        if (_injected.Count < 4096) return;
        double win = _opt.LoopWindow.TotalMilliseconds;
        foreach (var kv in _injected)
            if (now - kv.Value > win) _injected.TryRemove(kv.Key, out _);
    }

    // ---- MAC öğrenme ----
    private void Learn(ulong mac, bool deviceSide)
    {
        if (mac == 0) return;
        _macTable[mac] = (deviceSide, Environment.TickCount64);
        _stats.SetMacsLearned(_macTable.Count);
    }

    /// <summary>true = cihaz tarafı, false = karşı uç, null = bilinmiyor/süresi dolmuş.</summary>
    private bool? KnownSide(ulong mac)
    {
        if (!_macTable.TryGetValue(mac, out var e)) return null;
        if (Environment.TickCount64 - e.Ticks > _opt.MacTtl.TotalMilliseconds) { _macTable.TryRemove(mac, out _); return null; }
        return e.DeviceSide;
    }

    // ---- Çerçeve yardımcıları ----
    private static ulong DstMac(byte[] f) => ReadMac(f, 0);
    private static ulong SrcMac(byte[] f) => ReadMac(f, 6);
    private static ulong ReadMac(byte[] f, int off)
    {
        ulong m = 0;
        for (int i = 0; i < 6; i++) m = (m << 8) | f[off + i];
        return m;
    }
    /// <summary>Broadcast (FF:FF:...) ya da çok noktaya yayın (ilk oktetin en düşük biti 1).</summary>
    private static bool IsGroupAddress(byte[] f) => (f[0] & 0x01) != 0;

    private static ulong Fnv1a(byte[] data)
    {
        const ulong offset = 14695981039346656037UL, prime = 1099511628211UL;
        ulong h = offset;
        foreach (byte b in data) { h ^= b; h *= prime; }
        return h;
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { base.Dispose(disposing); return; }
        if (disposing)
        {
            _cts.Cancel();
            _outbound.Writer.TryComplete();
            _ = _device.DisposeAsync().AsTask();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _outbound.Writer.TryComplete();
        try { await _device.DisposeAsync().ConfigureAwait(false); } catch { }
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }
}
