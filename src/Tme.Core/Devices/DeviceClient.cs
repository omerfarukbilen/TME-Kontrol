using System.Text.Json;
using Tme.Core.Protocol;

namespace Tme.Core.Devices;

/// <summary>
/// Controller tarafı oturum başına cihaz yöneticisi (LocalBridge'in device.* komutları buraya gelir).
/// Uzak listeyi kontrol kanalından alır, seri cihazları sanal COM köprüsüyle, USB'yi USB/IP ile bağlar ve
/// <see cref="Updated"/> ile UI'ya tam <see cref="DeviceState"/> verir.
/// </summary>
public sealed class DeviceClient : IAsyncDisposable
{
    private readonly IStreamMux _mux;
    private readonly IControlChannel _ctl;
    private readonly VirtualComManager _vcom;
    private readonly UsbIpClient _usb;
    private readonly Func<VcomPair, ISerialEndpoint> _openLocal;
    private readonly object _lock = new();
    private HostDeviceList _remote = new();
    private readonly Dictionary<string, Attachment> _att = new();
    private DriverInfo _vcomDriver, _usbDriver;

    public string SessionId { get; }
    public event Action<DeviceState>? Updated;

    private sealed class Attachment
    {
        public string State = DeviceStates.Attaching;
        public string? LocalPort;
        public string? Error;
        public VcomPair? Pair;
        public SerialBridgeClient? Serial;
        public string? BusId;
    }

    public DeviceClient(string sessionId, IStreamMux mux, IControlChannel control, VirtualComManager? vcom = null,
        IVhciDriver? vhci = null, Func<VcomPair, ISerialEndpoint>? openLocalEndpoint = null)
    {
        SessionId = sessionId;
        _mux = mux;
        _ctl = control;
        _vcom = vcom ?? new VirtualComManager();
        _usb = new UsbIpClient(mux, vhci);
        _openLocal = openLocalEndpoint ?? (p => new Com0comEndpoint(p.PeerDevicePath));
        _vcomDriver = _vcom.GetDriverStatus();
        _usbDriver = _usb.Vhci.GetStatus();
        _ctl.ControlReceived += OnControl;
    }

    /// <summary>device.list: host'tan güncel listeyi ister ve mevcut durumu döndürür (yanıt gelince Updated).</summary>
    public async Task<DeviceState> ListAsync(CancellationToken ct = default)
    {
        RefreshDrivers();
        await _ctl.SendControlAsync(new { type = "deviceList" }, ct).ConfigureAwait(false);
        return GetState();
    }

    /// <summary>Yerel sürücü durumlarını yeniden tespit eder (kurulumdan sonra).</summary>
    public void RefreshDrivers()
    {
        _vcomDriver = _vcom.GetDriverStatus();
        _usbDriver = _usb.Vhci.GetStatus();
    }

    private void OnControl(JsonElement msg)
    {
        if (!msg.TryGetProperty("type", out var t) || t.GetString() != "devices" || !msg.TryGetProperty("data", out var data)) return;
        try
        {
            var list = data.Deserialize<HostDeviceList>() ?? new HostDeviceList();
            lock (_lock) _remote = list;
            Raise();
        }
        catch { }
    }

    public DeviceState GetState()
    {
        lock (_lock)
        {
            var remoteHostDriver = _remote.Drivers.FirstOrDefault(d => d.Id == "usbip-host");
            var devices = _remote.Devices.Select(d => ToDevice(d, remoteHostDriver)).ToList();
            // Uzak listeden düşmüş ama hâlâ bağlı görünenler
            foreach (var (id, a) in _att)
                if (devices.All(d => d.DeviceId != id))
                    devices.Add(new Device { DeviceId = id, Kind = id.StartsWith("usb:") ? "usb" : "serial", Name = id, State = a.State, LocalPort = a.LocalPort, Error = a.Error });
            var drivers = new List<DriverInfo> { _vcomDriver, _usbDriver };
            drivers.Add(remoteHostDriver ?? new DriverInfo
            {
                Id = "usbip-host", Name = "USB/IP sunucu (usbipd-win)", Side = "remote",
                Status = _remote.UsbAllowed ? DriverStatus.Unsupported : DriverStatus.Missing,
                Detail = _remote.UsbAllowed ? UsbIpHost.UnsupportedText : "USB izni verilmedi.",
            });
            return new DeviceState { SessionId = SessionId, Devices = devices, Drivers = drivers };
        }
    }

    private Device ToDevice(HostDevice d, DriverInfo? hostDriver)
    {
        var dev = new Device
        {
            DeviceId = d.DeviceId, Kind = d.Kind, Name = d.Name, Description = d.Description, Port = d.Port,
            BusId = d.BusId, Vid = d.Vid, Pid = d.Pid,
        };
        if (_att.TryGetValue(d.DeviceId, out var a))
            return dev with { State = a.State, LocalPort = a.LocalPort, Error = a.Error };
        if (d.Kind == "usb" && hostDriver?.Status != DriverStatus.Ok)
            return dev with
            {
                State = DeviceStates.Unsupported,
                Error = d.SerialPort is null
                    ? "Uzak bilgisayarda USB/IP sunucu sürücüsü yok; bu cihaz aktarılamaz."
                    : $"Uzak bilgisayarda USB/IP sunucu sürücüsü yok. Bu USB-seri adaptör {d.SerialPort} olarak seri bağlanabilir.",
            };
        if (d.InUse)
            return dev with { State = DeviceStates.Busy, Error = "Uzak bilgisayarda kullanımda." };
        return dev;
    }

    public Device? GetDevice(string deviceId) => GetState().Devices.FirstOrDefault(d => d.DeviceId == deviceId);

    private void Raise() => Updated?.Invoke(GetState());

    private void SetAttachment(string id, Action<Attachment> f)
    {
        lock (_lock)
        {
            if (!_att.TryGetValue(id, out var a)) _att[id] = a = new Attachment();
            f(a);
        }
        Raise();
    }

    /// <summary>
    /// device.attach. Hemen "attaching" ile Updated yayınlar, tamamlanınca "attached" döndürür.
    /// Hata: <see cref="DeviceException"/> (permission-denied, unsupported-host, driver-missing, busy, …); durum "error" olur.
    /// </summary>
    public async Task<Device> AttachAsync(string deviceId, string? localPort = null, CancellationToken ct = default)
    {
        HostDevice d;
        lock (_lock)
        {
            d = _remote.Devices.FirstOrDefault(x => x.DeviceId == deviceId)
                ?? throw new DeviceException("not-found", "Cihaz uzak listede yok.");
            if (_att.TryGetValue(deviceId, out var ex) && ex.State is DeviceStates.Attaching or DeviceStates.Attached)
                throw new DeviceException("busy", "Cihaz zaten bağlı ya da bağlanıyor.");
            _att[deviceId] = new Attachment();
        }
        Raise();
        try
        {
            if (d.Kind == "serial") await AttachSerialAsync(d, localPort, ct).ConfigureAwait(false);
            else await AttachUsbAsync(d, ct).ConfigureAwait(false);
            return GetDevice(deviceId)!;
        }
        catch (Exception ex)
        {
            var de = ex as DeviceException ?? new DeviceException("failed", ex.Message);
            SetAttachment(deviceId, a => { a.State = de.Code == "unsupported-host" ? DeviceStates.Unsupported : DeviceStates.Error; a.Error = de.Text; });
            throw de;
        }
    }

    private async Task AttachSerialAsync(HostDevice d, string? localPort, CancellationToken ct)
    {
        if (_vcomDriver.Status != DriverStatus.Ok)
            throw new DeviceException("driver-missing", "Yerel sanal COM sürücüsü (com0com) kurulu değil. " + VirtualComManager.InstallHint);
        var pair = await _vcom.LeasePairAsync(localPort, ct).ConfigureAwait(false);
        ISerialEndpoint? ep = null;
        try
        {
            ep = _openLocal(pair);
            var client = await SerialBridgeClient.ConnectAsync(_mux, d.Port!, ep, null, ct).ConfigureAwait(false);
            SetAttachment(d.DeviceId, a =>
            {
                a.State = DeviceStates.Attached; a.LocalPort = pair.AppPort; a.Pair = pair; a.Serial = client; a.Error = null;
            });
            _ = client.Completion.ContinueWith(_ => OnSerialEnded(d.DeviceId, client), TaskScheduler.Default);
        }
        catch
        {
            if (ep is not null) await ep.DisposeAsync().ConfigureAwait(false);
            _vcom.Release(pair);
            throw;
        }
    }

    private void OnSerialEnded(string deviceId, SerialBridgeClient client)
    {
        VcomPair? pair = null;
        bool changed = false;
        lock (_lock)
        {
            if (_att.TryGetValue(deviceId, out var a) && ReferenceEquals(a.Serial, client))
            {
                pair = a.Pair;
                if (a.State == DeviceStates.Detaching) _att.Remove(deviceId);
                else { a.State = DeviceStates.Error; a.Error = "Bağlantı kesildi."; a.Serial = null; a.Pair = null; a.LocalPort = null; }
                changed = true;
            }
        }
        if (pair is not null) _vcom.Release(pair);
        _ = client.DisposeAsync();
        if (changed) Raise();
    }

    private async Task AttachUsbAsync(HostDevice d, CancellationToken ct)
    {
        string? hostStatus;
        lock (_lock) hostStatus = _remote.Drivers.FirstOrDefault(x => x.Id == "usbip-host")?.Status;
        if (hostStatus != DriverStatus.Ok)
            throw new DeviceException("unsupported-host", UsbIpHost.UnsupportedText
                + (d.SerialPort is null ? "" : $" Bu cihaz için seri bağlantıyı ({d.SerialPort}) kullanın."));
        var at = await _usb.AttachAsync(d.BusId!, ct).ConfigureAwait(false);
        SetAttachment(d.DeviceId, a => { a.State = DeviceStates.Attached; a.LocalPort = $"USB port {at.VhciPort}"; a.BusId = at.BusId; a.Error = null; });
    }

    /// <summary>device.detach.</summary>
    public async Task<Device?> DetachAsync(string deviceId, CancellationToken ct = default)
    {
        Attachment? a;
        lock (_lock)
        {
            if (!_att.TryGetValue(deviceId, out a)) return GetDevice(deviceId);
            a.State = DeviceStates.Detaching;
        }
        Raise();
        if (a.Serial is { } s)
        {
            await s.DisposeAsync().ConfigureAwait(false); // Completion → OnSerialEnded kaydı siler
        }
        if (a.BusId is { } bus) await _usb.DetachAsync(bus, ct).ConfigureAwait(false);
        lock (_lock)
        {
            _att.Remove(deviceId);
            if (a.Pair is { } p) _vcom.Release(p);
        }
        Raise();
        return GetDevice(deviceId);
    }

    public async ValueTask DisposeAsync()
    {
        _ctl.ControlReceived -= OnControl;
        foreach (var id in _att.Keys.ToList()) { try { await DetachAsync(id).ConfigureAwait(false); } catch { } }
        await _usb.DisposeAsync().ConfigureAwait(false);
    }
}
