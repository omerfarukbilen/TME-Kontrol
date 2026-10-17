using System.Text.Json.Serialization;

namespace Tme.Core.Devices;

/// <summary>Sürücü durumları (UI-API §6.2 DriverStatus).</summary>
public static class DriverStatus
{
    public const string Ok = "ok", Missing = "missing", Outdated = "outdated", Installing = "installing",
        Error = "error", Unsupported = "unsupported";
}

/// <summary>Cihaz durumları (UI-API §6.4 Device.state).</summary>
public static class DeviceStates
{
    public const string Available = "available", Attaching = "attaching", Attached = "attached",
        Detaching = "detaching", Busy = "busy", Error = "error", Unsupported = "unsupported";
}

/// <summary>Sürücü bilgisi (UI-API §6.2 Driver). id: vcom | usbip (yerel) | usbip-host (uzak).</summary>
public sealed record DriverInfo
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("side")] public string Side { get; init; } = "local";
    [JsonPropertyName("status")] public string Status { get; init; } = DriverStatus.Missing;
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
    [JsonPropertyName("installUrl")] public string? InstallUrl { get; init; }
    /// <summary>Kurulum için Türkçe kısa yönerge (sürücü yoksa).</summary>
    [JsonPropertyName("installHint")] public string? InstallHint { get; init; }
}

/// <summary>
/// Host'un bildirdiği cihaz (Control {"type":"devices"} içindeki öğe). deviceId: "serial:COM3" | "usb:1-3".
/// </summary>
public sealed record HostDevice
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "serial";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("description")] public string? Description { get; init; }
    /// <summary>Seri: COM adı.</summary>
    [JsonPropertyName("port")] public string? Port { get; init; }
    [JsonPropertyName("busId")] public string? BusId { get; init; }
    [JsonPropertyName("vid")] public string? Vid { get; init; }
    [JsonPropertyName("pid")] public string? Pid { get; init; }
    /// <summary>Cihaz takılı/mevcut mu.</summary>
    [JsonPropertyName("present")] public bool Present { get; init; } = true;
    /// <summary>Host'ta başkası tarafından kullanımda mı (bu oturumun kendi bağlantısı hariç).</summary>
    [JsonPropertyName("inUse")] public bool InUse { get; init; }
    /// <summary>Bu oturum tarafından uzaktan kullanılıyor mu.</summary>
    [JsonPropertyName("attachedRemote")] public bool AttachedRemote { get; init; }
    /// <summary>USB-seri adaptörse (FTDI/CH340/CP210x…) karşılık gelen COM adı.</summary>
    [JsonPropertyName("serialPort")] public string? SerialPort { get; init; }

    public static string SerialId(string com) => "serial:" + com.ToUpperInvariant();
    public static string UsbId(string busId) => "usb:" + busId;
}

/// <summary>Host → controller cihaz listesi (Control {"type":"devices","data":...}).</summary>
public sealed record HostDeviceList
{
    [JsonPropertyName("devices")] public List<HostDevice> Devices { get; init; } = [];
    /// <summary>Uzak taraf sürücüleri ("usbip-host").</summary>
    [JsonPropertyName("drivers")] public List<DriverInfo> Drivers { get; init; } = [];
    [JsonPropertyName("serial")] public bool SerialAllowed { get; init; }
    [JsonPropertyName("usb")] public bool UsbAllowed { get; init; }
}

/// <summary>Arayüze verilen cihaz (UI-API §6.4 Device).</summary>
public sealed record Device
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "serial";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("port")] public string? Port { get; init; }
    [JsonPropertyName("busId")] public string? BusId { get; init; }
    [JsonPropertyName("vid")] public string? Vid { get; init; }
    [JsonPropertyName("pid")] public string? Pid { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = DeviceStates.Available;
    /// <summary>Bağlıyken: seri → "COM12" (sanal COM adı), usb → "USB port 1".</summary>
    [JsonPropertyName("localPort")] public string? LocalPort { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
}

/// <summary>
/// Oturumun cihaz durumu (UI-API §6.4 DeviceState): uzak cihazlar + yerel bağlama durumu + sürücüler
/// (vcom, usbip yerel; usbip-host uzak).
/// </summary>
public sealed record DeviceState
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = "";
    [JsonPropertyName("devices")] public IReadOnlyList<Device> Devices { get; init; } = [];
    [JsonPropertyName("drivers")] public IReadOnlyList<DriverInfo> Drivers { get; init; } = [];
}

/// <summary>Host ekranı göstergesi için: şu an uzaktan kullanılan cihaz.</summary>
public sealed record ActiveDevice(string DeviceId, string Kind, string Name);

/// <summary>Cihaz işlemi hatası. Code: permission-denied | unsupported-host | driver-missing | busy | not-found | not-shared | failed.</summary>
public sealed class DeviceException : IOException
{
    public string Code { get; }
    public string Text { get; }

    public DeviceException(string code, string text) : base($"[{code}] {text}")
    {
        Code = code;
        Text = text;
    }

    /// <summary>Mux üzerinden gelen "[code] metin" biçimli hata mesajını çözer.</summary>
    public static DeviceException FromWire(string message)
    {
        if (message.StartsWith('['))
        {
            int end = message.IndexOf("] ", StringComparison.Ordinal);
            if (end > 1) return new DeviceException(message[1..end], message[(end + 2)..]);
        }
        return new DeviceException("failed", message);
    }
}
