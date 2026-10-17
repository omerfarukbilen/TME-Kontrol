using System.Text.Json;
using Tme.Core.Devices;
using Tme.Core.Ether;

namespace Tme.Core.Sessions;

/// <summary>Sürücü kurulum bilgisi (device.installDriver yanıtı). Uygulama hiçbir sürücüyü kendisi kurmaz/indirmez.</summary>
public sealed record DriverInstallInfo(string Id, string Name, string Side, string Status, string? InstallHint, string? InstallUrl);

/// <summary>
/// LocalBridge'in v2 çevre birimi komutları (UI-API §6.3–6.4): <c>ether.getState</c>, <c>ether.enable</c>,
/// <c>ether.disable</c>, <c>device.list</c>, <c>device.attach</c>, <c>device.detach</c>, <c>device.installDriver</c>.
/// Hata mesajları Türkçe (<see cref="InvalidOperationException"/>).
/// </summary>
public sealed class PeripheralCommands
{
    public static readonly IReadOnlyList<string> Names =
        ["ether.getState", "ether.enable", "ether.disable", "device.list", "device.attach", "device.detach", "device.installDriver"];

    private readonly Func<string?, ControllerPeripherals?> _resolve;
    private readonly Func<string, DriverInstallInfo?> _driverLookup;

    /// <param name="resolve">sessionId (null = tek açık oturum) → oturumun çevre birimleri.</param>
    /// <param name="driverLookup">Sürücü kimliği → kurulum bilgisi (varsayılan: salt-okunur yerel tespit).</param>
    public PeripheralCommands(Func<string?, ControllerPeripherals?> resolve, Func<string, DriverInstallInfo?>? driverLookup = null)
    {
        _resolve = resolve;
        _driverLookup = driverLookup ?? DefaultDriverLookup;
    }

    public static bool Handles(string cmd) => Names.Contains(cmd);

    public async Task<object?> RunAsync(string cmd, JsonElement args, CancellationToken ct = default)
    {
        switch (cmd)
        {
            case "ether.getState":
                return await Session(args).GetEtherStateAsync(ct).ConfigureAwait(false);
            case "ether.enable":
            {
                var p = Session(args);
                string nic = Str(args, "remoteNicId") ?? throw new InvalidOperationException("Köprülenecek uzak ağ kartı seçilmedi.");
                return p.EnableEther(nic);
            }
            case "ether.disable":
                return await Session(args).DisableEtherAsync(ct).ConfigureAwait(false);
            case "device.list":
                return await Session(args).Devices.ListAsync(ct).ConfigureAwait(false);
            case "device.attach":
            {
                var dc = Session(args).Devices;
                string id = Str(args, "deviceId") ?? throw new InvalidOperationException("Cihaz belirtilmedi.");
                // Bağlama arka planda sürer (sanal COM çifti oluşturma uzun sürebilir); hemen "attaching" döner,
                // sonuç device.update ile gelir. Anında reddedilenler (listede yok / zaten bağlı) burada hata olur.
                var task = dc.AttachAsync(id, Str(args, "localPort"), CancellationToken.None);
                if (task.IsFaulted) throw Translate(task.Exception!.GetBaseException());
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return task.IsCompletedSuccessfully ? task.Result : dc.GetDevice(id);
            }
            case "device.detach":
            {
                var dc = Session(args).Devices;
                string id = Str(args, "deviceId") ?? throw new InvalidOperationException("Cihaz belirtilmedi.");
                var task = dc.DetachAsync(id, CancellationToken.None);
                if (task.IsFaulted) throw Translate(task.Exception!.GetBaseException());
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return task.IsCompletedSuccessfully ? task.Result : dc.GetDevice(id);
            }
            case "device.installDriver":
                return InstallDriver(Str(args, "driverId") ?? throw new InvalidOperationException("Sürücü belirtilmedi."));
            default:
                throw new InvalidOperationException($"Bilinmeyen komut: {cmd}");
        }
    }

    /// <summary>
    /// Kurulum YAPMAZ: yalnız yönerge + bağlantı döner. Sürücü yükleme yönetici yetkisi ve kullanıcının bilinçli
    /// kararını gerektirir; uygulama sessizce sürücü kurmaz/indirmez.
    /// </summary>
    private object InstallDriver(string driverId)
    {
        var info = _driverLookup(driverId) ?? throw new InvalidOperationException($"Bilinmeyen sürücü: {driverId}");
        string message = info.Side == "remote"
            ? $"{info.Name} uzak bilgisayarda kurulmalı. Elle kurun: {info.InstallHint ?? info.InstallUrl}"
            : info.Status == "ok"
                ? $"{info.Name} zaten kurulu."
                : $"{info.Name} otomatik kurulmaz. Elle kurun: {info.InstallHint ?? info.InstallUrl}";
        return new
        {
            driverId = info.Id, name = info.Name, side = info.Side, status = info.Status,
            installed = false, manual = true,
            installHint = info.InstallHint, installUrl = info.InstallUrl, message,
        };
    }

    private ControllerPeripherals Session(JsonElement args)
        => _resolve(Str(args, "sessionId")) ?? throw new InvalidOperationException(
            Str(args, "sessionId") is null ? "Oturum belirtilmedi." : "Oturum bulunamadı.");

    private static string? Str(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static Exception Translate(Exception ex) => ex switch
    {
        DeviceException de => new InvalidOperationException(de.Text),
        InvalidOperationException => ex,
        _ => new InvalidOperationException(ex.Message),
    };

    /// <summary>Salt-okunur tespit (registry/servis/dosya); hiçbir şey kurmaz.</summary>
    public static DriverInstallInfo? DefaultDriverLookup(string driverId)
    {
        switch (driverId)
        {
            case "tap":
            {
                var d = TapAdapter.Detect();
                return new(d.Id, d.Name, d.Side, EtherState.StatusString(d.Status),
                    "Yerel bilgisayara TAP-Windows6 (OpenVPN, imzalı) sürücüsünü kurun ve adaptörü \"TME Uzak Ağ\" olarak adlandırın.",
                    d.InstallUrl ?? TapAdapter.InstallHint);
            }
            case "npcap":
                return new("npcap", "Npcap", "remote", "missing",
                    "Uzak bilgisayara Npcap kurulmalı (bu uygulama kurulum yapmaz).", NpcapNics.InstallHint);
            case "vcom":
            {
                var d = new VirtualComManager().GetDriverStatus();
                return new(d.Id, d.Name, d.Side, d.Status, d.InstallHint ?? VirtualComManager.InstallHint, d.InstallUrl ?? VirtualComManager.InstallUrl);
            }
            case "usbip":
            {
                var d = new UsbipWin2Vhci().GetStatus();
                return new(d.Id, d.Name, d.Side, d.Status, d.InstallHint, d.InstallUrl ?? UsbipWin2Vhci.InstallUrl);
            }
            case "usbip-host":
                return new("usbip-host", "USB/IP sunucu (usbipd-win)", "remote", "unsupported",
                    "Uzak bilgisayara usbipd-win (MSI) kurulmalı; bu uygulama kurulum yapmaz.", UsbipdWinBackend.InstallUrl);
            default:
                return null;
        }
    }
}
