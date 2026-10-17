using System.Text.Json.Serialization;

namespace Tme.Core.Sessions;

/// <summary>
/// Oturum izinleri (UI-API.md §6.1 Perms). JSON: view, input, tunnel, serial, ether, usb — eksik alan false sayılır.
/// <c>ether</c> (katman 2 köprü) ve <c>usb</c> (USB/IP) yalnız karşı tarafın açık rızasıyla açılır; varsayılan kapalı.
/// </summary>
public sealed record Perms(
    [property: JsonPropertyName("view")] bool View,
    [property: JsonPropertyName("input")] bool Input,
    [property: JsonPropertyName("tunnel")] bool Tunnel,
    [property: JsonPropertyName("serial")] bool Serial,
    [property: JsonPropertyName("ether")] bool Ether = false,
    [property: JsonPropertyName("usb")] bool Usb = false)
{
    /// <summary>Her şey açık (yalnız açık seçimle kullanılır).</summary>
    public static Perms All => new(true, true, true, true, true, true);
    /// <summary>Host varsayılanı: ekran/girdi/tünel/seri açık; Ethernet köprüsü ve USB kapalı.</summary>
    public static Perms Default => new(true, true, true, true, false, false);
    public static Perms ViewOnly => new(true, false, false, false);
}
