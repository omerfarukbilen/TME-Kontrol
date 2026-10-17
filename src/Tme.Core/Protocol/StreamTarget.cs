using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tme.Core.Protocol;

/// <summary>StreamOpen mesajındaki hedef. kind: "tcp" | "udp" | "serial".</summary>
public sealed record StreamTarget
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "tcp";
    [JsonPropertyName("host")] public string? Host { get; init; }
    [JsonPropertyName("port")] public JsonElement? PortRaw { get; init; }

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

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this);
    public static StreamTarget FromJson(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize<StreamTarget>(utf8) ?? throw new InvalidDataException("StreamTarget boş");
    public override string ToString() => Kind == "serial" ? $"serial:{SerialPort}@{Baud}" : $"{Kind}:{Host}:{Port}";
}

/// <summary>Uzak taraf stream açmayı reddettiğinde.</summary>
public sealed class StreamOpenException(string message) : IOException(message);
