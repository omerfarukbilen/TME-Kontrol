using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tme.Core.Protocol;

/// <summary>StreamOpen mesajındaki hedef. kind: "tcp" | "udp" | "serial".</summary>
public sealed record StreamTarget
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "tcp";
    [JsonPropertyName("host")] public string? Host { get; init; }
    [JsonPropertyName("port")] public JsonElement? PortRaw { get; init; }

    // ether (katman 2 köprüsü): köprülenecek uzak NIC kimliği
    [JsonPropertyName("nicId")] public string? NicId { get; init; }

    // usbip (USB/IP aktarımı): uzak cihazın busid'i, ör. "1-3"
    [JsonPropertyName("busId")] public string? BusId { get; init; }

    // serial
    [JsonPropertyName("baud")] public int Baud { get; init; } = 9600;
    [JsonPropertyName("dataBits")] public int DataBits { get; init; } = 8;
    [JsonPropertyName("parity")] public string Parity { get; init; } = "None";
    [JsonPropertyName("stopBits")] public string StopBits { get; init; } = "One";
    [JsonPropertyName("handshake")] public string Handshake { get; init; } = "None";

    /// <summary>tcp/udp için sayısal port.</summary>
    [JsonIgnore] public int Port => PortRaw is { ValueKind: JsonValueKind.Number } p ? p.GetInt32() : 0;
    /// <summary>serial için port adı (ör. "COM4").</summary>
    [JsonIgnore] public string? SerialPort => PortRaw is { ValueKind: JsonValueKind.String } p ? p.GetString() : null;

    public static StreamTarget Tcp(string host, int port) => new() { Kind = "tcp", Host = host, PortRaw = JsonSerializer.SerializeToElement(port) };
    public static StreamTarget Udp(string host, int port) => new() { Kind = "udp", Host = host, PortRaw = JsonSerializer.SerializeToElement(port) };
    public static StreamTarget Serial(string com, int baud, int dataBits = 8, string parity = "None", string stopBits = "One", string handshake = "None")
        => new() { Kind = "serial", PortRaw = JsonSerializer.SerializeToElement(com), Baud = baud, DataBits = dataBits, Parity = parity, StopBits = stopBits, Handshake = handshake };
    /// <summary>Ethernet katman 2 köprüsü: köprülenecek uzak NIC kimliği.</summary>
    public static StreamTarget Ether(string nicId) => new() { Kind = "ether", NicId = nicId };

    /// <summary>USB/IP aktarımı: uzak cihazın busid'i.</summary>
    public static StreamTarget UsbIp(string busId) => new() { Kind = "usbip", BusId = busId };

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this);
    public static StreamTarget FromJson(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize<StreamTarget>(utf8) ?? throw new InvalidDataException("StreamTarget boş");
    public override string ToString() => Kind switch
    {
        "serial" => $"serial:{SerialPort}@{Baud}",
        "ether" => $"ether:{NicId}",
        _ => $"{Kind}:{Host}:{Port}",
    };
}

/// <summary>Uzak taraf stream açmayı reddettiğinde.</summary>
public sealed class StreamOpenException(string message) : IOException(message);
