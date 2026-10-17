namespace Tme.Core.Cloudflare;

/// <summary>cloudflared.exe arama sonucu. Bulunamazsa kurulum ipucu ve resmi indirme adresi döner.</summary>
public sealed record CloudflaredLocation(bool Found, string? Path, string? InstallHint, string InstallUrl)
{
    /// <summary>"found" ya da "missing" — UI için.</summary>
    public string Status => Found ? "found" : "missing";
}

/// <summary>
/// cloudflared.exe'yi şu sırayla arar: uygulama klasörü, %LOCALAPPDATA%\TME-Kontrol\cloudflared.exe, PATH.
/// Hiçbir zaman kendi başına indirme/kurma yapmaz.
/// </summary>
public sealed class CloudflaredLocator
{
    public const string ExeName = "cloudflared.exe";
    public const string InstallUrl = "https://github.com/cloudflare/cloudflared/releases/latest";

    public const string InstallHint =
        "cloudflared bulunamadı. Cloudflare'in resmi indirme sayfasından Windows için " +
        "\"cloudflared-windows-amd64.exe\" dosyasını indirip adını \"cloudflared.exe\" yapın ve " +
        "uygulama klasörüne ya da %LOCALAPPDATA%\\TME-Kontrol\\ klasörüne koyun " +
        "(veya PATH'teki bir klasöre kurun). Uygulama bu aracı kendisi indirmez.";

    private readonly Func<IEnumerable<string>> _candidates;
    private readonly Func<string, bool> _fileExists;

    /// <summary>Varsayılan arama yolları.</summary>
    public CloudflaredLocator() : this(DefaultCandidates, File.Exists) { }

    /// <summary>Test/özel kullanım: aday tam yollar ve dosya kontrolü dışarıdan verilir.</summary>
    public CloudflaredLocator(Func<IEnumerable<string>> candidates, Func<string, bool>? fileExists = null)
    {
        _candidates = candidates ?? throw new ArgumentNullException(nameof(candidates));
        _fileExists = fileExists ?? File.Exists;
    }

    public CloudflaredLocation Locate()
    {
        foreach (var path in _candidates())
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            bool exists;
            try { exists = _fileExists(path); } catch { exists = false; }
            if (exists) return new CloudflaredLocation(true, path, null, InstallUrl);
        }
        return new CloudflaredLocation(false, null, InstallHint, InstallUrl);
    }

    public static IEnumerable<string> DefaultCandidates()
    {
        yield return System.IO.Path.Combine(AppContext.BaseDirectory, ExeName);

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
            yield return System.IO.Path.Combine(local, "TME-Kontrol", ExeName);

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(System.IO.Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string? full = null;
            try { full = System.IO.Path.Combine(dir.Trim('"'), ExeName); } catch (ArgumentException) { }
            if (full != null) yield return full;
        }
    }
}
