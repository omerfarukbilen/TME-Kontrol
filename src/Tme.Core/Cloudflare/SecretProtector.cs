using System.Security.Cryptography;

namespace Tme.Core.Cloudflare;

/// <summary>
/// Ayarda saklanacak sırlar (ör. Cloudflare tünel token'ı) için Windows DPAPI yardımcısı.
/// CurrentUser kapsamı: yalnız aynı Windows kullanıcısı aynı makinede çözebilir.
/// </summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = System.Text.Encoding.UTF8.GetBytes("TME-Kontrol/secret/v1");

    /// <summary>Düz metni şifreler, Base64 döner.</summary>
    public static string Protect(string plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        var data = System.Text.Encoding.UTF8.GetBytes(plain);
        var enc = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(enc);
    }

    /// <summary>Protect çıktısını çözer. Bozuk ya da başka kullanıcıya ait veride CryptographicException/FormatException fırlar.</summary>
    public static string Unprotect(string protectedBase64)
    {
        ArgumentNullException.ThrowIfNull(protectedBase64);
        var enc = Convert.FromBase64String(protectedBase64);
        var data = ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser);
        return System.Text.Encoding.UTF8.GetString(data);
    }
}
