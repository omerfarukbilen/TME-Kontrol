using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Tme.Core.Protocol;

namespace Tme.Core.Devices;

/// <summary>Yerel USB/IP sanal host denetleyicisi (VHCI) sürücüsü.</summary>
public interface IVhciDriver
{
    /// <summary>"usbip" sürücü durumu (side: local).</summary>
    DriverInfo GetStatus();
    /// <summary>VHCI'yi host:port'taki USB/IP sunucusundaki busId'ye bağlar; VHCI port numarasını döndürür.</summary>
    Task<int> AttachAsync(string host, int tcpPort, string busId, CancellationToken ct);
    Task DetachAsync(int vhciPort, CancellationToken ct);
}

public sealed record UsbIpAttachment(string BusId, int VhciPort, int LocalTcpPort);

/// <summary>
/// Controller tarafı: 127.0.0.1'de geçici bir USB/IP uç noktası açar, VHCI sürücüsünü ona bağlatır; her TCP bağlantısı
/// host'a "usbip" mux stream'i olarak taşınır. Host reddederse (izin yok / unsupported-host) VHCI'ye hiç dokunulmaz.
/// </summary>
public sealed class UsbIpClient : IAsyncDisposable
{
    private readonly IStreamMux _mux;
    private readonly IVhciDriver _vhci;
    private readonly ConcurrentDictionary<string, Running> _running = new();

    public UsbIpClient(IStreamMux mux, IVhciDriver? vhci = null)
    {
        _mux = mux;
        _vhci = vhci ?? new UsbipWin2Vhci();
    }

    public IVhciDriver Vhci => _vhci;

    private sealed class Running(TcpListener listener, CancellationTokenSource cts)
    {
        public TcpListener Listener { get; } = listener;
        public CancellationTokenSource Cts { get; } = cts;
        public int VhciPort { get; set; }
    }

    private static StreamTarget Target(string busId) => new() { Kind = DeviceStreamKinds.UsbIp, BusId = busId };

    public async Task<UsbIpAttachment> AttachAsync(string busId, CancellationToken ct = default)
    {
        if (_vhci.GetStatus().Status != DriverStatus.Ok)
            throw new DeviceException("driver-missing", "Yerel USB/IP VHCI sürücüsü (usbip-win2) kurulu değil.");

        // Önce host'a sor: izin ve sunucu sürücüsü yoksa burada reddedilir.
        Stream first;
        try { first = await _mux.OpenStreamAsync(Target(busId), ct).ConfigureAwait(false); }
        catch (StreamOpenException ex) { throw DeviceException.FromWire(ex.Message); }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var rt = new Running(listener, new CancellationTokenSource());
        if (!_running.TryAdd(busId, rt))
        {
            listener.Stop();
            await first.DisposeAsync().ConfigureAwait(false);
            throw new DeviceException("busy", $"USB {busId} zaten bağlı.");
        }
        _ = AcceptLoop(busId, rt, first);

        try
        {
            rt.VhciPort = await _vhci.AttachAsync("127.0.0.1", port, busId, ct).ConfigureAwait(false);
            return new UsbIpAttachment(busId, rt.VhciPort, port);
        }
        catch
        {
            await StopAsync(busId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task AcceptLoop(string busId, Running rt, Stream? preopened)
    {
        try
        {
            while (!rt.Cts.IsCancellationRequested)
            {
                var tcp = await rt.Listener.AcceptTcpClientAsync(rt.Cts.Token).ConfigureAwait(false);
                tcp.NoDelay = true;
                Stream link;
                if (preopened is not null) { link = preopened; preopened = null; }
                else
                {
                    try { link = await _mux.OpenStreamAsync(Target(busId), rt.Cts.Token).ConfigureAwait(false); }
                    catch { tcp.Dispose(); continue; }
                }
                _ = StreamPump.PumpAsync(tcp.GetStream(), link, ct: rt.Cts.Token).ContinueWith(_ => tcp.Dispose(), TaskScheduler.Default);
            }
        }
        catch { }
        finally
        {
            if (preopened is not null) await preopened.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task DetachAsync(string busId, CancellationToken ct = default)
    {
        if (_running.TryGetValue(busId, out var rt) && rt.VhciPort > 0)
        {
            try { await _vhci.DetachAsync(rt.VhciPort, ct).ConfigureAwait(false); } catch { }
        }
        await StopAsync(busId).ConfigureAwait(false);
    }

    private Task StopAsync(string busId)
    {
        if (_running.TryRemove(busId, out var rt))
        {
            rt.Cts.Cancel();
            try { rt.Listener.Stop(); } catch { }
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _running.Keys.ToList()) await DetachAsync(id).ConfigureAwait(false);
    }
}

/// <summary>
/// usbip-win2 (vadimgrn/usbip-win2, imzalı) istemci sürücüsü sarmalayıcısı: usbip.exe attach/detach.
/// Tespit: usbip2_ude / usbip2_vhci servisi + Program Files\USBip\usbip.exe.
/// </summary>
public sealed class UsbipWin2Vhci : IVhciDriver
{
    public const string InstallUrl = "https://github.com/vadimgrn/usbip-win2/releases";
    private static readonly string[] Services = ["usbip2_ude", "usbip2_vhci"];
    private readonly ISystemProbe _probe;
    private readonly IProcessRunner _runner;

    public UsbipWin2Vhci(ISystemProbe? probe = null, IProcessRunner? runner = null)
    {
        _probe = probe ?? WindowsSystemProbe.Instance;
        _runner = runner ?? ProcessRunner.Instance;
    }

    public string? ExePath => ProgramFiles.Candidates(@"USBip\usbip.exe").FirstOrDefault(_probe.FileExists);

    public DriverInfo GetStatus()
    {
        const string name = "USB/IP VHCI (usbip-win2)";
        bool svc = Services.Any(_probe.ServiceExists);
        var exe = ExePath;
        if (!svc)
            return new DriverInfo
            {
                Id = "usbip", Name = name, Side = "local", Status = DriverStatus.Missing,
                Detail = "USB/IP istemci sürücüsü kurulu değil.", InstallUrl = InstallUrl,
                InstallHint = "Yerel bilgisayara usbip-win2 (imzalı kurulum) kurun.",
            };
        if (exe is null)
            return new DriverInfo
            {
                Id = "usbip", Name = name, Side = "local", Status = DriverStatus.Error,
                Detail = "Sürücü var ama usbip.exe bulunamadı.", InstallUrl = InstallUrl,
            };
        return new DriverInfo { Id = "usbip", Name = name, Side = "local", Status = DriverStatus.Ok, Version = _probe.FileVersion(exe) };
    }

    private static readonly Regex PortRe = new(@"port\s*[#:]?\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static int? ParseAttachPort(string output)
    {
        var m = PortRe.Match(output);
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    public async Task<int> AttachAsync(string host, int tcpPort, string busId, CancellationToken ct)
    {
        var exe = ExePath ?? throw new DeviceException("driver-missing", "usbip.exe bulunamadı.");
        var (code, output) = await _runner.RunAsync(exe, $"attach -r {host} -t {tcpPort} -b {busId}", null, ct).ConfigureAwait(false);
        if (code != 0) throw new DeviceException("failed", "usbip attach başarısız: " + output.Trim());
        return ParseAttachPort(output) ?? throw new DeviceException("failed", "usbip attach çıktısında port yok: " + output.Trim());
    }

    public async Task DetachAsync(int vhciPort, CancellationToken ct)
    {
        var exe = ExePath ?? throw new DeviceException("driver-missing", "usbip.exe bulunamadı.");
        await _runner.RunAsync(exe, $"detach -p {vhciPort}", null, ct).ConfigureAwait(false);
    }
}
