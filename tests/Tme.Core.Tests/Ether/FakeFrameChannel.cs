using System.Threading.Channels;
using Tme.Core.Ether;

namespace Tme.Core.Tests.Ether;

/// <summary>
/// Bellek içi sahte çerçeve kanalı (gerçek TAP/Npcap olmadan test için).
/// <see cref="Inject"/> cihazın ürettiği (bridge'in okuyacağı) çerçeveyi besler;
/// <see cref="ReadInjectedAsync"/> bridge'in cihaza enjekte ettiği (yazdığı) çerçeveyi okutur.
/// <see cref="EchoWrites"/> açıksa, enjekte edilen çerçeve promiscuous NIC gibi okuma tarafına geri yankılanır
/// (döngü önleme testi için).
/// </summary>
public sealed class FakeFrameChannel : IFrameChannel
{
    private readonly Channel<byte[]> _toBridge = Channel.CreateUnbounded<byte[]>();   // cihaz → bridge (okuma)
    private readonly Channel<byte[]> _fromBridge = Channel.CreateUnbounded<byte[]>(); // bridge → cihaz (yazma)

    public bool EchoWrites { get; init; }
    public int Disposed { get; private set; }

    /// <summary>Cihazın bir çerçeve ürettiğini simüle eder (bridge bunu okur).</summary>
    public void Inject(byte[] frame) => _toBridge.Writer.TryWrite(frame);

    /// <summary>Bridge'in cihaza enjekte ettiği bir sonraki çerçeveyi okur.</summary>
    public async Task<byte[]> ReadInjectedAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        await _fromBridge.Reader.WaitToReadAsync(cts.Token);
        return _fromBridge.Reader.TryRead(out var f) ? f : throw new InvalidOperationException();
    }

    public int InjectedCount => _fromBridge.Reader.CanCount ? _fromBridge.Reader.Count : 0;

    public ValueTask<byte[]?> ReadFrameAsync(CancellationToken ct)
        => ReadFrameCore(ct);

    private async ValueTask<byte[]?> ReadFrameCore(CancellationToken ct)
    {
        if (!await _toBridge.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) return null;
        return _toBridge.Reader.TryRead(out var f) ? f : null;
    }

    public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        var copy = frame.ToArray();
        _fromBridge.Writer.TryWrite(copy);
        if (EchoWrites) _toBridge.Writer.TryWrite(copy); // promiscuous geri yankı
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed++;
        _toBridge.Writer.TryComplete();
        _fromBridge.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Tek bir NIC sunan sahte sağlayıcı.</summary>
public sealed class FakeNicProvider : INicProvider
{
    private readonly NicInfo _nic;
    private readonly Func<IFrameChannel> _open;

    public FakeNicProvider(NicInfo nic, Func<IFrameChannel> open) { _nic = nic; _open = open; }

    public IReadOnlyList<NicInfo> List() => new[] { _nic };
    public IFrameChannel Open(string nicId) => nicId == _nic.Id ? _open() : throw new IOException("yok");
    public DriverInfo DriverState() => new() { Id = "npcap", Name = "Npcap", Side = "remote", Status = DriverStatus.Ok };
}
