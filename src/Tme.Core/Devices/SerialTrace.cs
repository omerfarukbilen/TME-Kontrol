using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace Tme.Core.Devices;

/// <summary>
/// Seri köprü tanılama iz kaydı. Varsayılan KAPALI: <see cref="Current"/> null iken çağrı yerleri
/// <c>SerialTrace.Current?.X(...)</c> biçiminde olduğundan argümanlar bile hesaplanmaz (sıfır maliyet).
/// Açıkken her satır: başlangıçtan beri ms · iş parçacığı · etiket (ör. "host COM5") · olay. Yalnız seri bayt/ayar/hat
/// bilgisi yazılır; kullanıcı, makine adı ya da dosya yolu yazılmaz. Yazma arka planda (I/O yolunu bekletmez).
/// </summary>
public sealed class SerialTrace : IDisposable
{
    public const string EnvVar = "TME_SERIAL_TRACE";
    public const string OnFileName = "serial-trace.on", LogFileName = "serial-trace.log";
    /// <summary>Veri olaylarında hex olarak yazılan en çok bayt.</summary>
    public const int HexPreview = 64;

    private static SerialTrace? _current;
    /// <summary>Etkin iz; kapalıyken null.</summary>
    public static SerialTrace? Current => Volatile.Read(ref _current);

    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly Channel<string> _q = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly StreamWriter _w;
    private readonly Task _writer;

    private SerialTrace(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _w = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            new UTF8Encoding(false));
        _w.WriteLine($"=== seri iz başladı {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} (zaman: ms, başlangıçtan) ===");
        _w.Flush();
        _writer = Task.Run(WriteLoop);
    }

    /// <summary>İzi verilen dosyaya (sona ekleyerek) başlatır; önceki iz varsa kapatılır.</summary>
    public static SerialTrace Start(string path)
    {
        var t = new SerialTrace(path);
        Interlocked.Exchange(ref _current, t)?.Dispose();
        return t;
    }

    /// <summary>İzi kapatır (kuyruktaki satırlar yazılır).</summary>
    public static void Stop() => Interlocked.Exchange(ref _current, null)?.Dispose();

    /// <summary>
    /// İz dosyası yolu. Her iki tarafta <see cref="EnvVar"/> (dosya yolu); host (TME Destek) tarafında ayrıca
    /// <c>%LOCALAPPDATA%\TME-Kontrol\serial-trace.on</c> varsa <c>…\serial-trace.log</c>. Kapalıysa null.
    /// </summary>
    public static string? ResolvePath(bool allowOnFile, Func<string, string?> getEnv, string localAppData)
    {
        var env = getEnv(EnvVar);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim().Trim('"');
        if (!allowOnFile) return null;
        var dir = Path.Combine(localAppData, "TME-Kontrol");
        return File.Exists(Path.Combine(dir, OnFileName)) ? Path.Combine(dir, LogFileName) : null;
    }

    /// <summary>Uygulama açılışında çağrılır. İz açılamazsa uygulama etkilenmez (null).</summary>
    public static SerialTrace? StartFromEnvironment(bool allowOnFile)
    {
        try
        {
            var path = ResolvePath(allowOnFile, Environment.GetEnvironmentVariable,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            return path is null ? null : Start(path);
        }
        catch { return null; }
    }

    public void Event(string tag, string text)
    {
        double ms = _sw.Elapsed.TotalMilliseconds;
        _q.Writer.TryWrite($"{ms,12:F3} t{Environment.CurrentManagedThreadId,-3} {tag} {text}");
    }

    /// <summary>Veri olayı: yön, toplam bayt, ilk <see cref="HexPreview"/> bayt hex.</summary>
    public void Data(string tag, string direction, ReadOnlySpan<byte> data) =>
        Event(tag, $"{direction} n={data.Length} {Hex(data)}");

    public void Error(string tag, string where, Exception ex) =>
        Event(tag, $"HATA {where}: {ex.GetType().Name}: {ex.Message}");

    public static string Hex(ReadOnlySpan<byte> data)
    {
        int n = Math.Min(data.Length, HexPreview);
        var sb = new StringBuilder(n * 3 + 4);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }
        if (data.Length > n) sb.Append(" …");
        return sb.ToString();
    }

    private async Task WriteLoop()
    {
        try
        {
            while (await _q.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_q.Reader.TryRead(out var line)) _w.WriteLine(line);
                _w.Flush();
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (!_q.Writer.TryComplete()) return;
        try { _writer.Wait(TimeSpan.FromSeconds(2)); } catch { }
        try { _w.Dispose(); } catch { }
    }
}
