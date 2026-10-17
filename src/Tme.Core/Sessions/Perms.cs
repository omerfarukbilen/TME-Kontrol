using System.Text.Json.Serialization;

namespace Tme.Core.Sessions;

/// <summary>Oturum izinleri (UI-API.md Perms).</summary>
public sealed record Perms(
    [property: JsonPropertyName("view")] bool View,
    [property: JsonPropertyName("input")] bool Input,
    [property: JsonPropertyName("tunnel")] bool Tunnel,
    [property: JsonPropertyName("serial")] bool Serial)
{
    public static Perms All => new(true, true, true, true);
    public static Perms ViewOnly => new(true, false, false, false);
}
