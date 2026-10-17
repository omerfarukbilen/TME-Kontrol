using System.Text.RegularExpressions;

namespace Tme.Core.Cloudflare;

/// <summary>Log/hata metinlerinde token'ı gizler.</summary>
public static class SecretMasker
{
    public const string Mask = "***";

    private static readonly Regex TokenArg =
        new(@"(--token[=\s]+)""?[^\s""]+""?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TokenEnv =
        new(@"(TUNNEL_TOKEN\s*=\s*)\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Apply(string? text, string? secret)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = text;
        if (!string.IsNullOrEmpty(secret)) s = s.Replace(secret, Mask, StringComparison.Ordinal);
        s = TokenArg.Replace(s, "$1" + Mask);
        s = TokenEnv.Replace(s, "$1" + Mask);
        return s;
    }
}
