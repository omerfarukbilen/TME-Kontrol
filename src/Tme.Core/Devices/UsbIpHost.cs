using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Tme.Core.Protocol;

namespace Tme.Core.Devices;

/// <summary>Host tarafı USB/IP sunucu arka ucu (cihazı gerçekten dışa aktaran sürücü).</summary>
public interface IUsbIpServerBackend
{
    /// <summary>"usbip-host" sürücü durumu (side: remote — controller açısından).</summary>
    DriverInfo GetStatus();
    /// <summary>Arka ucun bildiği USB cihazları (busid kesin); desteklenmiyorsa null.</summary>
    Task<IReadOnlyList<HostDevice>?> ListAsync(CancellationToken ct);
    /// <summary>busId için USB/IP sunucusuna ham bağlantı açar (OP_REQ_IMPORT henüz gönderilmemiş).</summary>
    Task<Stream> ConnectAsync(string busId, CancellationToken ct);
}

/// <summary>
/// Host tarafı: controller'ın açtığı "usbip" stream'ini USB/IP sunucusuna bağlar. İzin (usb) yoksa ya da sunucu sürücüsü
/// yoksa reddeder ("[unsupported-host] …"). Güvenlik: ilk mesaj yalnız, izin verilen busId için OP_REQ_IMPORT olabilir;
/// controller stream açtığı cihazdan başka bir cihazı içe aktaramaz.
/// </summary>
public sealed class UsbIpHost
{
    public const string UnsupportedText =
        "Uzak bilgisayarda USB/IP sunucu sürücüsü (usbipd-win) yok. Windows için ücretsiz ve imzalı tek seçenek " +
        "usbipd-win'dir; kurulmadan USB cihazı aktarılamaz. USB-seri adaptörler (FTDI/CH340/CP210x) seri katmanı " +
        "üzerinden COM portu olarak bağlanabilir.";

    private readonly Func<bool> _allow;
    private readonly IUsbIpServerBackend _backend;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();

    public UsbIpHost(Func<bool> allowUsb, IUsbIpServerBackend? backend = null)
    {
        _allow = allowUsb;
        _backend = backend ?? new UsbipdWinBackend();
    }

    public IUsbIpServerBackend Backend => _backend;
    public event Action<string, bool>? ActiveChanged;
    public IReadOnlyCollection<string> ActiveBusIds => _active.Keys.ToList();
    public bool IsActive(string busId) => _active.ContainsKey(busId);

    public Task<Stream> AcceptAsync(StreamTarget target, CancellationToken ct)
    {
        if (!_allow()) throw new DeviceException("permission-denied", "USB aktarımı için karşı tarafın izni yok.");
        var status = _backend.GetStatus();
        if (status.Status != DriverStatus.Ok) throw new DeviceException("unsupported-host", status.Detail ?? UnsupportedText);
        var busId = target.BusId;
        if (string.IsNullOrWhiteSpace(busId)) throw new DeviceException("not-found", "busId yok.");

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_active.TryAdd(busId, cts))
        {
            cts.Dispose();
            throw new DeviceException("busy", $"USB {busId} zaten uzaktan kullanılıyor.");
        }
        var (muxSide, bridgeSide) = DuplexPipe.CreatePair();
        ActiveChanged?.Invoke(busId, true);
        _ = Task.Run(async () =>
        {
            try { await RunAsync(bridgeSide, busId, cts.Token).ConfigureAwait(false); }
            catch { }
            finally
            {
                bridgeSide.Dispose();
                _active.TryRemove(busId, out _);
                cts.Dispose();
                ActiveChanged?.Invoke(busId, false);
            }
        });
        return Task.FromResult(muxSide);
    }

    private async Task RunAsync(Stream link, string busId, CancellationToken ct)
    {
        // 1) İlk mesaj: OP_REQ_IMPORT(busId) — 10 sn içinde
        using var first = CancellationTokenSource.CreateLinkedTokenSource(ct);
        first.CancelAfter(TimeSpan.FromSeconds(10));
        var hdr = await UsbIpCodec.ReadOpHeaderAsync(link, first.Token).ConfigureAwait(false);
        if (hdr is null) return;
        if (hdr.Value.Code != UsbIp.OpReqImport)
        {
            await link.WriteAsync(UsbIpCodec.OpHeader((ushort)(hdr.Value.Code & 0x7FFF), 1), ct).ConfigureAwait(false);
            return;
        }
        var requested = await UsbIpCodec.ReadImportBodyAsync(link, first.Token).ConfigureAwait(false);
        if (requested != busId)
        {
            await link.WriteAsync(UsbIpCodec.RepImport(1, null), ct).ConfigureAwait(false);
            return;
        }

        // 2) Arka uca bağlan ve isteği ilet; sonra ham pompa.
        Stream server;
        try { server = await _backend.ConnectAsync(busId, ct).ConfigureAwait(false); }
        catch
        {
            await link.WriteAsync(UsbIpCodec.RepImport(1, null), ct).ConfigureAwait(false);
            throw;
        }
        await server.WriteAsync(UsbIpCodec.ReqImport(busId), ct).ConfigureAwait(false);
        await StreamPump.PumpAsync(link, server, ct: ct).ConfigureAwait(false);
    }

    public void CloseAll()
    {
        foreach (var c in _active.Values) { try { c.Cancel(); } catch { } }
    }
}

/// <summary>Sunucu sürücüsü olmayan host: liste yok, bağlama "unsupported-host".</summary>
public sealed class UnsupportedUsbIpBackend : IUsbIpServerBackend
{
    public DriverInfo GetStatus() => new()
    {
        Id = "usbip-host", Name = "USB/IP sunucu (usbipd-win)", Side = "remote", Status = DriverStatus.Unsupported,
        Detail = UsbIpHost.UnsupportedText,
    };
    public Task<IReadOnlyList<HostDevice>?> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<HostDevice>?>(null);
    public Task<Stream> ConnectAsync(string busId, CancellationToken ct) => throw new DeviceException("unsupported-host", UsbIpHost.UnsupportedText);
}

/// <summary>
/// usbipd-win (dorssel/usbipd-win, MIT, imzalı) arka ucu: "usbipd" servisi 127.0.0.1:3240'ta dinler. Cihaz önce
/// "usbipd bind --busid X" ile paylaşılmalıdır (yönetici). Uygulama yönetici olarak çalışıyorsa bind'i kendisi yapar.
/// </summary>
public sealed class UsbipdWinBackend : IUsbIpServerBackend
{
    public const string ServiceName = "usbipd";
    public const string InstallUrl = "https://github.com/dorssel/usbipd-win/releases";

    private readonly ISystemProbe _probe;
    private readonly IProcessRunner _runner;
    private readonly int _port;

    public UsbipdWinBackend(ISystemProbe? probe = null, IProcessRunner? runner = null, int port = UsbIp.DefaultTcpPort)
    {
        _probe = probe ?? WindowsSystemProbe.Instance;
        _runner = runner ?? ProcessRunner.Instance;
        _port = port;
    }

    public string? ExePath => ProgramFiles.Candidates(@"usbipd-win\usbipd.exe").FirstOrDefault(_probe.FileExists);

    public DriverInfo GetStatus()
    {
        const string name = "USB/IP sunucu (usbipd-win)";
        if (!_probe.ServiceExists(ServiceName) || ExePath is null)
            return new UnsupportedUsbIpBackend().GetStatus() with { InstallUrl = InstallUrl,
                InstallHint = "Uzak bilgisayara usbipd-win (MSI) kurulmalı; bu uygulama kurulum yapmaz." };
        return new DriverInfo { Id = "usbip-host", Name = name, Side = "remote", Status = DriverStatus.Ok, Version = _probe.FileVersion(ExePath) };
    }

    private static readonly Regex ListLine = new(
        @"^(?<bus>\d+-[\d.]+)\s+(?<vid>[0-9a-fA-F]{4}):(?<pid>[0-9a-fA-F]{4})\s+(?<name>.+?)\s{2,}(?<state>Not shared|Shared(?: \(forced\))?|Attached)\s*$",
        RegexOptions.Compiled);

    /// <summary>"usbipd list" çıktısını ayrıştırır (yalnız "Connected" bölümü).</summary>
    public static List<(string BusId, string Vid, string Pid, string Name, string State)> ParseList(string output)
    {
        var list = new List<(string, string, string, string, string)>();
        bool connected = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Connected", StringComparison.OrdinalIgnoreCase)) { connected = true; continue; }
            if (line.StartsWith("Persisted", StringComparison.OrdinalIgnoreCase)) { connected = false; continue; }
            if (!connected) continue;
            var m = ListLine.Match(line);
            if (m.Success)
                list.Add((m.Groups["bus"].Value, m.Groups["vid"].Value.ToUpperInvariant(), m.Groups["pid"].Value.ToUpperInvariant(),
                    m.Groups["name"].Value.Trim(), m.Groups["state"].Value));
        }
        return list;
    }

    public async Task<IReadOnlyList<HostDevice>?> ListAsync(CancellationToken ct)
    {
        var exe = ExePath;
        if (exe is null) return null;
        var (code, output) = await _runner.RunAsync(exe, "list", null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        return ParseList(output).Select(d => new HostDevice
        {
            DeviceId = HostDevice.UsbId(d.BusId), Kind = "usb", Name = d.Name, BusId = d.BusId, Vid = d.Vid, Pid = d.Pid,
            Description = $"busid {d.BusId} · {d.Vid}:{d.Pid}", InUse = d.State == "Attached",
        }).ToList();
    }

    public async Task<Stream> ConnectAsync(string busId, CancellationToken ct)
    {
        var exe = ExePath ?? throw new DeviceException("unsupported-host", UsbIpHost.UnsupportedText);
        var (_, output) = await _runner.RunAsync(exe, "list", null, ct).ConfigureAwait(false);
        var dev = ParseList(output).FirstOrDefault(d => d.BusId == busId);
        if (dev.BusId is null) throw new DeviceException("not-found", $"USB {busId} uzak bilgisayarda bulunamadı.");
        if (dev.State == "Attached") throw new DeviceException("busy", $"USB {busId} başka bir istemciye bağlı.");
        if (dev.State == "Not shared")
        {
            if (!_probe.IsElevated)
                throw new DeviceException("not-shared",
                    $"USB {busId} paylaşılmamış. Uzak bilgisayarda yönetici olarak 'usbipd bind --busid {busId}' çalıştırılmalı.");
            var (code, bindOut) = await _runner.RunAsync(exe, $"bind --busid {busId}", null, ct).ConfigureAwait(false);
            if (code != 0) throw new DeviceException("not-shared", $"usbipd bind başarısız: {bindOut.Trim()}");
        }
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, _port, ct).ConfigureAwait(false);
            return new TcpStream(tcp);
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            throw new DeviceException("failed", $"usbipd hizmetine bağlanılamadı: {ex.Message}");
        }
    }

    private sealed class TcpStream(TcpClient c) : Stream
    {
        private readonly NetworkStream _ns = c.GetStream();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => _ns.ReadAsync(b, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => _ns.WriteAsync(b, ct);
        public override int Read(byte[] b, int o, int n) => _ns.Read(b, o, n);
        public override void Write(byte[] b, int o, int n) => _ns.Write(b, o, n);
        public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        protected override void Dispose(bool d) { if (d) c.Dispose(); base.Dispose(d); }
    }
}
