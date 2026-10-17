using System.Net;
using System.Security.Cryptography;

namespace Tme.Core.Sessions;

/// <summary>
/// Davet adresi: https://&lt;tünel&gt;/r/&lt;kod&gt;. Kod tek kullanımlık ve sürelidir (InviteService).
/// Dış yol her zaman wss (TLS); ws:// yalnız 127.0.0.1/localhost (yerel deneme/test) için kabul edilir.
/// </summary>
public static class InviteLink
{
    /// <summary>Karıştırılması kolay harfler (0/o, 1/l/i) yok; 12 karakter ≈ 60 bit.</summary>
    public const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
    public const int CodeLength = 12;
    public const string PathPrefix = "/r/";

    public static string NewCode()
    {
        Span<char> c = stackalloc char[CodeLength];
        for (int i = 0; i < c.Length; i++) c[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(c);
    }

    public static bool IsValidCode(string? code)
        => code is { Length: CodeLength } && code.All(ch => Alphabet.Contains(ch));

    public static string Build(string publicUrl, string code) => publicUrl.TrimEnd('/') + PathPrefix + code;

    public const string InvalidMessage = "Bu bir davet adresi değil. Destek veren kişinin gönderdiği adresi olduğu gibi yapıştırın (…/r/ ile biten kodlu adres).";

    /// <summary>
    /// Yapıştırılan adresi WebSocket adresine çevirir. https→wss; http/ws yalnız loopback için (yerel deneme).
    /// Yol tam olarak /r/&lt;kod&gt; olmalı; sorgu/parça kabul edilmez.
    /// </summary>
    public static bool TryParse(string? input, out string wsUrl, out string host) => TryParse(input, out wsUrl, out host, out _);

    /// <param name="code">Adresteki davet kodu: ters bağlantıda el sıkışmanın gizli girdisi (HostService.AcceptOutboundAsync).</param>
    public static bool TryParse(string? input, out string wsUrl, out string host, out string code)
    {
        wsUrl = ""; host = ""; code = "";
        var t = (input ?? "").Trim();
        if (t.Length == 0 || t.Length > 512) return false;
        if (!t.Contains("://")) t = "https://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)) return false;

        bool loopback = uri.IsLoopback || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        string scheme;
        switch (uri.Scheme)
        {
            case "https": case "wss": scheme = "wss"; break;
            // nosemgrep: javascript.lang.security.detect-insecure-websocket.detect-insecure-websocket -- şifresiz ws yalnız 127.0.0.1 (aynı makine) için; dış adres wss zorunlu
            case "http": case "ws": scheme = loopback ? "ws" : ""; break;
            default: scheme = ""; break;
        }
        if (scheme.Length == 0) return false;

        string path = uri.AbsolutePath.TrimEnd('/');
        if (!path.StartsWith(PathPrefix, StringComparison.Ordinal)) return false;
        string c = path[PathPrefix.Length..];
        if (!IsValidCode(c)) return false;

        wsUrl = $"{scheme}://{uri.Authority}{PathPrefix}{c}";
        host = uri.Host;
        code = c;
        return true;
    }
}
