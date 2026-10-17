namespace Tme.Core.Ether;

/// <summary>
/// Host tarafı köprü (stream başına): seçilen uzak fiziksel NIC'te promiscuous yakalama + enjeksiyon kanalını açar
/// ve bir <see cref="EtherBridgeStream"/> olarak sunar. Mux, bu stream'i açılan ether stream'i ile eşler.
/// </summary>
public sealed class EtherBridgeHost : IAsyncDisposable
{
    private readonly EtherBridgeStream _bridge;

    public EtherStats Stats { get; }

    /// <summary>Mux'un pompalayacağı stream.</summary>
    public Stream Stream => _bridge;

    public EtherBridgeHost(INicProvider provider, string nicId, EtherBridgeOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrEmpty(nicId)) throw new ArgumentException("NIC kimliği boş.", nameof(nicId));

        var nic = provider.List().FirstOrDefault(n => n.Id == nicId)
            ?? throw new IOException($"NIC bulunamadı: {nicId}");
        if (!nic.Bridgeable)
            throw new IOException(nic.Reason ?? "Bu NIC köprülenemez.");

        IFrameChannel channel = provider.Open(nicId);
        Stats = new EtherStats();
        _bridge = new EtherBridgeStream(channel, Stats, options, ct);
    }

    /// <summary>Doğrudan bir çerçeve kanalı ile (test / özel durum).</summary>
    public EtherBridgeHost(IFrameChannel channel, EtherBridgeOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        Stats = new EtherStats();
        _bridge = new EtherBridgeStream(channel, Stats, options, ct);
    }

    public ValueTask DisposeAsync() => _bridge.DisposeAsync();
}
