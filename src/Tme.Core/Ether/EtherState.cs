using System.Text.Json.Serialization;

namespace Tme.Core.Ether;

/// <summary>Köprü durumu (UI-API.md §6.3 EtherState).</summary>
public enum EtherBridgeState { Off, Starting, On, Stopping, Error }

/// <summary>
/// UI-API.md §6.3 EtherState. LocalBridge bunu <c>ether.getState</c>/<c>ether.update</c> ile arayüze iletir.
/// Durum ve sürücü durumları arayüzün beklediği küçük harfli dizgelere serileşir.
/// </summary>
public sealed record EtherState
{
    [JsonPropertyName("sessionId")] public required string SessionId { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "off";
    [JsonPropertyName("error")] public string? Error { get; init; }
    [JsonPropertyName("localAdapter")] public string LocalAdapter { get; init; } = "TME Uzak Ağ";
    [JsonPropertyName("remoteNicId")] public string? RemoteNicId { get; init; }
    [JsonPropertyName("nics")] public IReadOnlyList<NicDto> Nics { get; init; } = Array.Empty<NicDto>();
    [JsonPropertyName("drivers")] public IReadOnlyList<DriverDto> Drivers { get; init; } = Array.Empty<DriverDto>();
    [JsonPropertyName("stats")] public StatsDto Stats { get; init; } = new();

    public static string StateString(EtherBridgeState s) => s switch
    {
        EtherBridgeState.Off => "off",
        EtherBridgeState.Starting => "starting",
        EtherBridgeState.On => "on",
        EtherBridgeState.Stopping => "stopping",
        _ => "error",
    };

    public static string StatusString(DriverStatus s) => s switch
    {
        DriverStatus.Ok => "ok",
        DriverStatus.Missing => "missing",
        DriverStatus.Outdated => "outdated",
        DriverStatus.Installing => "installing",
        DriverStatus.Unsupported => "unsupported",
        _ => "error",
    };

    public sealed record NicDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("name")] public required string Name { get; init; }
        [JsonPropertyName("description")] public string Description { get; init; } = "";
        [JsonPropertyName("mac")] public string Mac { get; init; } = "";
        [JsonPropertyName("ipv4")] public IReadOnlyList<string> Ipv4 { get; init; } = Array.Empty<string>();
        [JsonPropertyName("speedMbps")] public int SpeedMbps { get; init; }
        [JsonPropertyName("up")] public bool Up { get; init; }
        [JsonPropertyName("bridgeable")] public bool Bridgeable { get; init; }
        [JsonPropertyName("reason")] public string? Reason { get; init; }

        public static NicDto From(NicInfo n) => new()
        {
            Id = n.Id, Name = n.Name, Description = n.Description, Mac = n.Mac,
            Ipv4 = n.Ipv4, SpeedMbps = n.SpeedMbps, Up = n.Up, Bridgeable = n.Bridgeable, Reason = n.Reason,
        };
    }

    public sealed record DriverDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("name")] public required string Name { get; init; }
        [JsonPropertyName("side")] public required string Side { get; init; }
        [JsonPropertyName("status")] public required string Status { get; init; }
        [JsonPropertyName("version")] public string? Version { get; init; }
        [JsonPropertyName("detail")] public string? Detail { get; init; }
        [JsonPropertyName("installUrl")] public string? InstallUrl { get; init; }

        public static DriverDto From(DriverInfo d) => new()
        {
            Id = d.Id, Name = d.Name, Side = d.Side, Status = StatusString(d.Status),
            Version = d.Version, Detail = d.Detail, InstallUrl = d.InstallUrl,
        };
    }

    public sealed record StatsDto
    {
        [JsonPropertyName("bytesUp")] public long BytesUp { get; init; }
        [JsonPropertyName("bytesDown")] public long BytesDown { get; init; }
        [JsonPropertyName("framesUp")] public long FramesUp { get; init; }
        [JsonPropertyName("framesDown")] public long FramesDown { get; init; }
        [JsonPropertyName("macsLearned")] public long MacsLearned { get; init; }

        public static StatsDto From(EtherStatsSnapshot s) => new()
        {
            BytesUp = s.BytesUp, BytesDown = s.BytesDown, FramesUp = s.FramesUp, FramesDown = s.FramesDown, MacsLearned = s.MacsLearned,
        };
    }
}
