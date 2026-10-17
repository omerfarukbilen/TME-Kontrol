namespace Tme.Core.Ether;

/// <summary>
/// Bir katman-2 cihazının (yerel TAP sanal adaptörü ya da uzak fiziksel NIC) çift yönlü çerçeve yüzeyi.
/// Okuma = cihazın ürettiği (işletim sistemi yığını / tel) bir Ethernet çerçevesi; yazma = cihaza çerçeve enjeksiyonu.
/// Gerçek sürücü olmadan test edilebilmesi için bellek içi sahte uygulamalar (bkz. testler) bu arayüzü karşılar.
/// </summary>
public interface IFrameChannel : IAsyncDisposable
{
    /// <summary>Cihazdan tek bir ham L2 çerçevesi okur. null = kapandı.</summary>
    ValueTask<byte[]?> ReadFrameAsync(CancellationToken ct);

    /// <summary>Cihaza tek bir ham L2 çerçevesi enjekte eder.</summary>
    ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct);
}

/// <summary>Uzak tarafta köprülenebilir fiziksel NIC'leri listeler ve açar (host tarafı).</summary>
public interface INicProvider
{
    /// <summary>Kullanılabilir NIC'ler. Sürücü yoksa boş liste döndürür (çökmez).</summary>
    IReadOnlyList<NicInfo> List();

    /// <summary>Seçilen NIC'te promiscuous yakalama + enjeksiyon kanalı açar. Hata/izin yoksa istisna.</summary>
    IFrameChannel Open(string nicId);

    /// <summary>Sürücü durumu (ör. Npcap kurulu mu).</summary>
    DriverInfo DriverState();
}

/// <summary>UI-API.md EtherState.nics öğesi.</summary>
public sealed record NicInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string Mac { get; init; } = "";
    public IReadOnlyList<string> Ipv4 { get; init; } = Array.Empty<string>();
    public int SpeedMbps { get; init; }
    public bool Up { get; init; }
    public bool Bridgeable { get; init; } = true;
    /// <summary>Köprülenemiyorsa gerekçe (ör. Wi-Fi).</summary>
    public string? Reason { get; init; }
}

/// <summary>UI-API.md DriverStatus.</summary>
public enum DriverStatus
{
    Ok, Missing, Outdated, Installing, Error, Unsupported,
}

/// <summary>UI-API.md Driver.</summary>
public sealed record DriverInfo
{
    /// <summary>"tap" | "npcap" | ...</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>"local" | "remote" — sürücünün gerektiği makine.</summary>
    public required string Side { get; init; }
    public DriverStatus Status { get; init; } = DriverStatus.Missing;
    public string? Version { get; init; }
    public string? Detail { get; init; }
    /// <summary>Bilgi amaçlı kurulum bağlantısı.</summary>
    public string? InstallUrl { get; init; }
}
