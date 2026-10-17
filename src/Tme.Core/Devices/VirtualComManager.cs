using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Tme.Core.Devices;

/// <summary>com0com sanal COM çifti: A ucu uygulamaya görünen COMx, B ucu bizim açtığımız uç.</summary>
public sealed record VcomPair(int Index, string PortNameA, string PortNameB)
{
    /// <summary>Uygulamanın göreceği ad (ör. "COM12"); PortName atanmamışsa CNCAn.</summary>
    public string AppPort => PortNameA is "-" or "" ? $"CNCA{Index}" : PortNameA;
    /// <summary>Bizim açacağımız aygıt yolu.</summary>
    public string PeerDevicePath => @"\\.\" + (PortNameB is "-" or "" ? $"CNCB{Index}" : PortNameB);
}

/// <summary>
/// Yerel sanal COM sürücüsü (com0com, imzalı 2.2.2.0+) durum tespiti ve setupc.exe sarmalayıcısı.
/// Sürücü KURMAZ; yalnız kurulu sürücüde çift listeler/oluşturur (çift oluşturma yönetici izni ister).
/// </summary>
public sealed class VirtualComManager
{
    public const string DriverId = "vcom";
    public const string ServiceName = "com0com";
    public const string MinVersion = "2.2.2.0";
    public const string InstallUrl = "https://sourceforge.net/projects/com0com/files/com0com/2.2.2.0/";
    public const string InstallHint =
        "Yerel bilgisayara imzalı com0com 2.2.2.0 (x64, signed) kurun; kurulumdan sonra TME-Kontrol'ü yeniden başlatın.";

    private readonly ISystemProbe _probe;
    private readonly IProcessRunner _runner;
    private readonly Func<IReadOnlyCollection<string>> _existingPorts;
    private readonly ConcurrentDictionary<int, bool> _leased = new();

    public VirtualComManager(ISystemProbe? probe = null, IProcessRunner? runner = null,
        Func<IReadOnlyCollection<string>>? existingPorts = null)
    {
        _probe = probe ?? WindowsSystemProbe.Instance;
        _runner = runner ?? ProcessRunner.Instance;
        _existingPorts = existingPorts ?? (() => System.IO.Ports.SerialPort.GetPortNames());
    }

    /// <summary>setupc.exe yolu (yoksa null).</summary>
    public string? SetupcPath
    {
        get
        {
            foreach (var key in new[] { @"SOFTWARE\com0com", @"SOFTWARE\WOW6432Node\com0com" })
            {
                var dir = _probe.RegistryString(key, "Install_Dir");
                if (dir is not null)
                {
                    var p = Path.Combine(dir, "setupc.exe");
                    if (_probe.FileExists(p)) return p;
                }
            }
            return ProgramFiles.Candidates(@"com0com\setupc.exe").FirstOrDefault(_probe.FileExists);
        }
    }

    public DriverInfo GetDriverStatus()
    {
        const string name = "Sanal COM (com0com)";
        if (!_probe.ServiceExists(ServiceName))
            return new DriverInfo
            {
                Id = DriverId, Name = name, Side = "local", Status = DriverStatus.Missing,
                Detail = "Sanal COM sürücüsü kurulu değil.", InstallUrl = InstallUrl, InstallHint = InstallHint,
            };
        var sys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\com0com.sys");
        var ver = _probe.FileVersion(sys);
        if (SetupcPath is null)
            return new DriverInfo
            {
                Id = DriverId, Name = name, Side = "local", Status = DriverStatus.Error, Version = ver,
                Detail = "Sürücü var ama setupc.exe bulunamadı; com0com'u yeniden kurun.", InstallUrl = InstallUrl, InstallHint = InstallHint,
            };
        if (ver is not null && Version.TryParse(ver.Split(' ')[0], out var v) && v < Version.Parse(MinVersion))
            return new DriverInfo
            {
                Id = DriverId, Name = name, Side = "local", Status = DriverStatus.Outdated, Version = ver,
                Detail = $"com0com {ver} imzasız olabilir; {MinVersion} (imzalı) gerekir.", InstallUrl = InstallUrl, InstallHint = InstallHint,
            };
        return new DriverInfo { Id = DriverId, Name = name, Side = "local", Status = DriverStatus.Ok, Version = ver };
    }

    private static readonly Regex ListLine = new(@"^\s*CNC([AB])(\d+)\s+(.*)$", RegexOptions.Compiled);

    /// <summary>"setupc list" çıktısını çiftlere çevirir.</summary>
    public static List<VcomPair> ParseList(string output)
    {
        var a = new Dictionary<int, string>();
        var b = new Dictionary<int, string>();
        foreach (var raw in output.Split('\n'))
        {
            var m = ListLine.Match(raw.TrimEnd('\r'));
            if (!m.Success) continue;
            int idx = int.Parse(m.Groups[2].Value);
            string portName = "-";
            foreach (var kv in m.Groups[3].Value.Split(','))
            {
                var parts = kv.Trim().Split('=', 2);
                if (parts.Length == 2 && parts[0].Equals("PortName", StringComparison.OrdinalIgnoreCase)) portName = parts[1].Trim();
            }
            (m.Groups[1].Value == "A" ? a : b)[idx] = portName;
        }
        return a.Keys.Intersect(b.Keys).OrderBy(i => i).Select(i => new VcomPair(i, a[i], b[i])).ToList();
    }

    public async Task<List<VcomPair>> ListPairsAsync(CancellationToken ct = default)
    {
        var setupc = SetupcPath ?? throw new DeviceException("driver-missing", "Sanal COM sürücüsü (com0com) kurulu değil.");
        var (code, output) = await _runner.RunAsync(setupc, "list", Path.GetDirectoryName(setupc), ct).ConfigureAwait(false);
        if (code != 0) throw new DeviceException("failed", "setupc list başarısız: " + output.Trim());
        return ParseList(output);
    }

    /// <summary>
    /// Kullanılabilir bir çift kiralar: istenen ad (desiredPort) varsa o, yoksa boştaki ilk çift; hiç yoksa
    /// "setupc install PortName=COMx -" ile yeni çift oluşturur (yönetici gerekir).
    /// </summary>
    public async Task<VcomPair> LeasePairAsync(string? desiredPort, CancellationToken ct = default)
    {
        var pairs = await ListPairsAsync(ct).ConfigureAwait(false);
        VcomPair? pick = desiredPort is null
            ? pairs.FirstOrDefault(p => !_leased.ContainsKey(p.Index) && p.AppPort.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
            : pairs.FirstOrDefault(p => p.AppPort.Equals(desiredPort, StringComparison.OrdinalIgnoreCase));
        if (pick is not null)
        {
            if (!_leased.TryAdd(pick.Index, true))
                throw new DeviceException("busy", $"{pick.AppPort} başka bir cihaz için kullanılıyor.");
            return pick;
        }

        var name = desiredPort ?? PickFreeComName();
        if (_existingPorts().Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new DeviceException("busy", $"{name} bu bilgisayarda zaten var.");
        var setupc = SetupcPath!;
        var (code, output) = await _runner.RunAsync(setupc, $"install PortName={name} -", Path.GetDirectoryName(setupc), ct).ConfigureAwait(false);
        if (code != 0)
            throw new DeviceException("failed",
                $"Sanal COM çifti ({name}) oluşturulamadı; yönetici izni gerekebilir. setupc: {output.Trim()}");
        var created = ParseList(output).FirstOrDefault(p => p.AppPort.Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? (await ListPairsAsync(ct).ConfigureAwait(false)).FirstOrDefault(p => p.AppPort.Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? throw new DeviceException("failed", $"{name} oluşturuldu ama listede görünmüyor.");
        _leased[created.Index] = true;
        return created;
    }

    public void Release(VcomPair pair) => _leased.TryRemove(pair.Index, out _);

    /// <summary>COM10–COM29 arasında boş ad.</summary>
    public string PickFreeComName()
    {
        var used = new HashSet<string>(_existingPorts(), StringComparer.OrdinalIgnoreCase);
        for (int i = 10; i <= 29; i++)
            if (!used.Contains("COM" + i)) return "COM" + i;
        throw new DeviceException("busy", "COM10–COM29 arasında boş port adı yok.");
    }
}
