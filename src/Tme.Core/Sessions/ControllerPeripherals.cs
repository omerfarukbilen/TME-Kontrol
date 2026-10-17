using System.Text.Json;
using Tme.Core.Devices;
using Tme.Core.Ether;
using Tme.Core.Protocol;
using EtherDriverInfo = Tme.Core.Ether.DriverInfo;
using EtherDriverStatus = Tme.Core.Ether.DriverStatus;

namespace Tme.Core.Sessions;

/// <summary>
/// Controller oturumunun çevre birimi katmanı: Ethernet köprüsü (<see cref="EtherBridgeClient"/>, yerel TAP) ve
/// seri/USB cihazları (<see cref="DeviceClient"/>). Host'tan <c>etherInventory</c> ile uzak NIC listesi + Npcap durumunu
/// alıp köprü istemcisine besler; durum değişimlerini <see cref="EtherUpdated"/> / <see cref="DevicesUpdated"/> ile yayınlar.
/// </summary>
public sealed class ControllerPeripherals : IAsyncDisposable
{
    private readonly IControlChannel _ctl;
    private readonly Func<EtherDriverInfo> _tapDriver;
    private readonly object _lock = new();
    private EtherInventoryData? _remote;
    private int _disposed;

    public string SessionId { get; }
    public EtherBridgeClient EtherBridge { get; }
    public DeviceClient Devices { get; }

    public event Action<EtherState>? EtherUpdated;
    public event Action<DeviceState>? DevicesUpdated;

    /// <param name="tapFactory">Yerel TAP kanalı açıcı (varsayılan: <see cref="TapAdapter.Open"/>).</param>
    /// <param name="tapDriver">Yerel TAP sürücü durumu (varsayılan: <see cref="TapAdapter.Detect"/>).</param>
    /// <param name="devices">Test için hazır cihaz istemcisi (varsayılan: gerçek com0com/usbip-win2).</param>
    public ControllerPeripherals(string sessionId, IStreamMux mux, IControlChannel control,
        Func<CancellationToken, Task<IFrameChannel>>? tapFactory = null, Func<EtherDriverInfo>? tapDriver = null,
        DeviceClient? devices = null, bool emitPeriodicEtherStats = true)
    {
        SessionId = sessionId;
        _ctl = control;
        _tapDriver = tapDriver ?? TapAdapter.Detect;
        EtherBridge = new EtherBridgeClient(mux, sessionId,
            tapFactory ?? (ct => Task.Run<IFrameChannel>(() => TapAdapter.Open(), ct)),
            emitPeriodicStats: emitPeriodicEtherStats);
        Devices = devices ?? new DeviceClient(sessionId, mux, control);
        EtherBridge.StateChanged += s => EtherUpdated?.Invoke(s);
        Devices.Updated += s => DevicesUpdated?.Invoke(s);
        ApplyInventory();
        _ctl.ControlReceived += OnControl;
    }

    private void OnControl(JsonElement msg)
    {
        if (!msg.TryGetProperty("type", out var t)) return;
        switch (t.GetString())
        {
            case "welcome":
            case "permissions":
                // İzin geldi: Ethernet izinliyse envanteri hemen iste (UI sekmesi açılınca hazır olsun).
                var p = msg.TryGetProperty("permissions", out var pe) ? pe : msg;
                if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("ether", out var e) && e.ValueKind == JsonValueKind.True)
                    _ = RequestEtherInventorySafe();
                break;
            case "etherInventory":
                if (!msg.TryGetProperty("data", out var data)) return;
                try
                {
                    var inv = data.Deserialize<EtherInventoryData>();
                    lock (_lock) _remote = inv;
                }
                catch { return; }
                ApplyInventory();
                EtherUpdated?.Invoke(EtherBridge.Current);
                break;
        }
    }

    private async Task RequestEtherInventorySafe()
    {
        try { await RequestEtherInventoryAsync().ConfigureAwait(false); } catch { }
    }

    /// <summary>Host'tan güncel NIC listesini ister (yanıt gelince <see cref="EtherUpdated"/>).</summary>
    public ValueTask RequestEtherInventoryAsync(CancellationToken ct = default)
        => _ctl.SendControlAsync(new { type = "etherInventory" }, ct);

    private void ApplyInventory()
    {
        EtherInventoryData? inv;
        lock (_lock) inv = _remote;
        EtherDriverInfo tap;
        try { tap = _tapDriver(); }
        catch (Exception ex)
        {
            tap = new EtherDriverInfo { Id = "tap", Name = "TAP-Windows6 · TME Uzak Ağ", Side = "local", Status = EtherDriverStatus.Error, Detail = ex.Message };
        }

        var drivers = new List<EtherDriverInfo> { tap };
        var remoteNpcap = inv?.Drivers.FirstOrDefault(d => d.Id == "npcap");
        if (remoteNpcap is not null) drivers.Add(FromDto(remoteNpcap));
        else
            drivers.Add(new EtherDriverInfo
            {
                Id = "npcap", Name = "Npcap", Side = "remote",
                Status = inv is null ? EtherDriverStatus.Missing : EtherDriverStatus.Unsupported,
                Detail = inv is null ? "Uzak sürücü durumu henüz alınmadı." : "Ethernet köprüsü için karşı tarafın izni yok.",
            });

        var nics = inv?.Nics.Select(FromDto).ToArray() ?? Array.Empty<NicInfo>();
        EtherBridge.SetInventory(nics, drivers);
    }

    /// <summary>ether.getState: envanteri tazeler (yerel sürücü dahil) ve mevcut durumu döndürür.</summary>
    public async Task<EtherState> GetEtherStateAsync(CancellationToken ct = default)
    {
        ApplyInventory();
        await RequestEtherInventoryAsync(ct).ConfigureAwait(false);
        return EtherBridge.Current;
    }

    /// <summary>
    /// ether.enable: köprüyü arka planda başlatır ve hemen <c>starting</c> durumunu döndürür; sonuç <c>ether.update</c>
    /// ile gelir. Uzak NIC listede yoksa ya da köprülenemezse Türkçe hata fırlatır.
    /// </summary>
    public EtherState EnableEther(string remoteNicId)
    {
        if (string.IsNullOrWhiteSpace(remoteNicId)) throw new InvalidOperationException("Köprülenecek uzak ağ kartı seçilmedi.");
        EtherInventoryData? inv;
        lock (_lock) inv = _remote;
        if (inv is not null && !inv.Allowed) throw new InvalidOperationException("Ethernet köprüsü için karşı tarafın izni yok.");
        var nic = inv?.Nics.FirstOrDefault(n => n.Id == remoteNicId);
        if (inv is not null && nic is null) throw new InvalidOperationException("Seçilen uzak ağ kartı bulunamadı.");
        if (nic is { Bridgeable: false }) throw new InvalidOperationException(nic.Reason ?? "Bu ağ kartı köprülenemez.");

        var task = EtherBridge.StartAsync(remoteNicId);
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return task.IsCompleted && task.Status == TaskStatus.RanToCompletion ? task.Result : EtherBridge.Current;
    }

    /// <summary>ether.disable.</summary>
    public Task<EtherState> DisableEtherAsync(CancellationToken ct = default) => EtherBridge.StopAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ctl.ControlReceived -= OnControl;
        // Birlikte: takılan bir Ethernet köprüsü kapanışı sanal COM uçlarının bırakılmasını geciktirmesin.
        await Task.WhenAll(SafeDispose(Devices), SafeDispose(EtherBridge)).ConfigureAwait(false);
    }

    private static async Task SafeDispose(IAsyncDisposable d)
    {
        try { await d.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private static NicInfo FromDto(EtherState.NicDto n) => new()
    {
        Id = n.Id, Name = n.Name, Description = n.Description, Mac = n.Mac, Ipv4 = n.Ipv4,
        SpeedMbps = n.SpeedMbps, Up = n.Up, Bridgeable = n.Bridgeable, Reason = n.Reason,
    };

    private static EtherDriverInfo FromDto(EtherState.DriverDto d) => new()
    {
        Id = d.Id, Name = d.Name, Side = d.Side, Version = d.Version, Detail = d.Detail, InstallUrl = d.InstallUrl,
        Status = d.Status switch
        {
            "ok" => EtherDriverStatus.Ok,
            "missing" => EtherDriverStatus.Missing,
            "outdated" => EtherDriverStatus.Outdated,
            "installing" => EtherDriverStatus.Installing,
            "unsupported" => EtherDriverStatus.Unsupported,
            _ => EtherDriverStatus.Error,
        },
    };
}
