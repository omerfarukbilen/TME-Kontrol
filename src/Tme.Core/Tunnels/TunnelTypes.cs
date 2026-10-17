using System.Text.Json.Serialization;

namespace Tme.Core.Tunnels;

/// <summary>Tünel tanımı (UI-API.md TunnelSpec). kind: tcp|udp|socks|serial.</summary>
public sealed record TunnelSpec
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "tcp";
    [JsonPropertyName("localPort")] public int LocalPort { get; init; }
    [JsonPropertyName("bindAll")] public bool BindAll { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }

    // tcp/udp
    [JsonPropertyName("remoteHost")] public string? RemoteHost { get; init; }
    [JsonPropertyName("remotePort")] public int RemotePort { get; init; }

    // serial
    [JsonPropertyName("serialPort")] public string? SerialPort { get; init; }
    [JsonPropertyName("baud")] public int Baud { get; init; } = 9600;
    [JsonPropertyName("dataBits")] public int DataBits { get; init; } = 8;
    [JsonPropertyName("parity")] public string Parity { get; init; } = "None";
    [JsonPropertyName("stopBits")] public string StopBits { get; init; } = "One";
    [JsonPropertyName("handshake")] public string Handshake { get; init; } = "None";
}

/// <summary>Çalışan tünelin durumu (UI-API.md Tunnel).</summary>
public sealed class TunnelInfo
{
    [JsonPropertyName("tunnelId")] public string TunnelId { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("localPort")] public int LocalPort { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("remoteHost")] public string? RemoteHost { get; set; }
    [JsonPropertyName("remotePort")] public int RemotePort { get; set; }
    [JsonPropertyName("serialPort")] public string? SerialPort { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "listening";
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("connections")] public int Connections { get; set; }
    [JsonPropertyName("bytesUp")] public long BytesUp { get; set; }
    [JsonPropertyName("bytesDown")] public long BytesDown { get; set; }
}
