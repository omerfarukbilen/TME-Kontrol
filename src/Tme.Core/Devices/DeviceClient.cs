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

    /// <summary>
    /// Bir cihaz bağlantısı. Kaynaklar (kiralanan çift, açılan sanal COM ucu, köprü) bağlanma SÜRERKEN de buraya kaydedilir;
    /// böylece "Bırak"/oturum kapanışı yarım kalmış bağlamayı iptal edip ucu hemen kapatabilir. Her kaynak
    /// <see cref="ReleaseAsync"/> ile alanı kilit altında boşaltılarak tam bir kez bırakılır (geç kalan bir bırakma
    /// aynı çifti yeniden kiralamış yeni bağlantının kirasını düşüremez).
    /// </summary>
    private sealed class Attachment
    {
        public string State = DeviceStates.Attaching;
        public string? LocalPort;
        public string? Error;
        public VcomPair? Pair;
        public ISerialEndpoint? Endpoint;
        public SerialBridgeClient? Serial;
        public string? BusId;
        public bool Released;
        public readonly CancellationTokenSource Cts = new();
    }

    private int _disposed;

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

    private bool IsCurrent(string deviceId, Attachment a) => _att.TryGetValue(deviceId, out var cur) && ReferenceEquals(cur, a);

    /// <summary>Kaynağı bağlantıya kaydeder; bağlantı bu arada bırakıldıysa (Bırak/kapanış) false döner, kaynak çağıranda kalır.</summary>
    private bool Own(Attachment a, Action set)
    {
        lock (_lock)
        {
            if (a.Released) return false;
            set();
            return true;
        }
    }

    private static DeviceException Aborted() => new("cancelled", "Bağlama iptal edildi.");

    /// <summary>
    /// device.attach. Hemen "attaching" ile Updated yayınlar, tamamlanınca "attached" döndürür.
    /// Hata: <see cref="DeviceException"/> (permission-denied, unsupported-host, driver-missing, busy, …); durum "error" olur.
    /// Bağlanırken <see cref="DetachAsync"/> ya da Dispose gelirse bağlama iptal edilir ("cancelled"), açılmış uç kapanır.
    /// </summary>
    public async Task<Device> AttachAsync(string deviceId, string? localPort = null, CancellationToken ct = default)
    {
        HostDevice d;
        var att = new Attachment();
        lock (_lock)
        {
            if (_disposed != 0) throw new DeviceException("failed", "Oturum kapandı.");
            d = _remote.Devices.FirstOrDefault(x => x.DeviceId == deviceId)
                ?? throw new DeviceException("not-found", "Cihaz uzak listede yok.");
            if (_att.TryGetValue(deviceId, out var ex) && ex.State is DeviceStates.Attaching or DeviceStates.Attached or DeviceStates.Detaching)
                throw new DeviceException("busy", "Cihaz zaten bağlı ya da bağlanıyor.");
            _att[deviceId] = att;
        }
        Raise();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, att.Cts.Token);
        try
        {
            if (d.Kind == "serial") await AttachSerialAsync(d, localPort, att, linked.Token).ConfigureAwait(false);
            else await AttachUsbAsync(d, att, linked.Token).ConfigureAwait(false);
            return GetDevice(deviceId)!;
        }
        catch (Exception ex)
        {
            bool aborted;
            lock (_lock) aborted = att.Released || att.Cts.IsCancellationRequested || !IsCurrent(deviceId, att);
            await ReleaseAsync(att).ConfigureAwait(false);
            if (aborted) throw Aborted();
            var de = ex as DeviceException ?? new DeviceException("failed", ex.Message);
            lock (_lock)
            {
                if (IsCurrent(deviceId, att))
                {
                    att.State = de.Code == "unsupported-host" ? DeviceStates.Unsupported : DeviceStates.Error;
                    att.Error = de.Text;
                }
            }
            Raise();
            throw de;
        }
    }

    private async Task AttachSerialAsync(HostDevice d, string? localPort, Attachment att, CancellationToken ct)
    {
        if (_vcomDriver.Status != DriverStatus.Ok)
            throw new DeviceException("driver-missing", "Yerel sanal COM sürücüsü (com0com) kurulu değil. " + VirtualComManager.InstallHint);
        var pair = await _vcom.LeasePairAsync(localPort, ct).ConfigureAwait(false);
        if (!Own(att, () => att.Pair = pair)) { _vcom.Release(pair); throw Aborted(); }

        var ep = _openLocal(pair);
        if (!Own(att, () => att.Endpoint = ep)) { await ep.DisposeAsync().ConfigureAwait(false); throw Aborted(); }

        // Uzak açılış iptal edilmez: iptal edilirse karşı tarafta geç açılan akış sahipsiz kalır ve port oturum boyunca
        // "uzaktan kullanılıyor" görünür. Bırak gelmişse uç zaten kapatıldı; yanıt gelince köprü kapatılır (karşıya StreamClose).
        var client = await SerialBridgeClient.ConnectAsync(_mux, d.Port!, ep, null, CancellationToken.None).ConfigureAwait(false);
        if (!Own(att, () => att.Serial = client)) { await client.DisposeAsync().ConfigureAwait(false); throw Aborted(); }
        lock (_lock)
        {
            if (att.Cts.IsCancellationRequested || !IsCurrent(d.DeviceId, att)) throw Aborted();
            att.State = DeviceStates.Attached; att.LocalPort = pair.AppPort; att.Error = null;
        }
        Raise();
        _ = client.Completion.ContinueWith(_ => OnSerialEnded(d.DeviceId, att, client), TaskScheduler.Default);
    }

    /// <summary>Köprü kendiliğinden bitti (karşı taraf kapattı, bağlantı koptu): uç + çift bırakılır, durum "error".</summary>
    private void OnSerialEnded(string deviceId, Attachment att, SerialBridgeClient client)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(att.Serial, client)) return; // Bırak/kapanış zaten bırakıyor
            if (IsCurrent(deviceId, att) && att.State != DeviceStates.Detaching)
            {
                att.State = DeviceStates.Error; att.Error = "Bağlantı kesildi."; att.LocalPort = null;
            }
        }
        _ = ReleaseThenRaiseAsync(att);
    }

    private async Task ReleaseThenRaiseAsync(Attachment att)
    {
        await ReleaseAsync(att).ConfigureAwait(false);
        Raise();
    }

    /// <summary>
    /// Bağlantının tüm kaynaklarını tam bir kez bırakır: bekleyen bağlamayı iptal eder, köprüyü ve sanal COM ucunu kapatır
    /// (uç köprüden bağımsız da kapatılır: köprü takılsa bile tutamaç sızmaz), USB'yi ayırır, sonra çiftin kirasını bırakır.
    /// </summary>
    private async Task ReleaseAsync(Attachment a)
    {
        SerialBridgeClient? serial;
        ISerialEndpoint? ep;
        VcomPair? pair;
        string? bus;
        lock (_lock)
        {
            a.Released = true;
            serial = a.Serial; ep = a.Endpoint; pair = a.Pair; bus = a.BusId;
            a.Serial = null; a.Endpoint = null; a.Pair = null; a.BusId = null;
        }
        try { a.Cts.Cancel(); } catch (ObjectDisposedException) { }
        if (serial is not null) { try { await serial.DisposeAsync().ConfigureAwait(false); } catch { } }
        if (ep is not null) { try { await ep.DisposeAsync().ConfigureAwait(false); } catch { } }
        if (bus is not null) { try { await _usb.DetachAsync(bus, CancellationToken.None).ConfigureAwait(false); } catch { } }
        if (pair is not null) _vcom.Release(pair);
    }

    private async Task AttachUsbAsync(HostDevice d, Attachment att, CancellationToken ct)
    {
        string? hostStatus;
        lock (_lock) hostStatus = _remote.Drivers.FirstOrDefault(x => x.Id == "usbip-host")?.Status;
        if (hostStatus != DriverStatus.Ok)
            throw new DeviceException("unsupported-host", UsbIpHost.UnsupportedText
                + (d.SerialPort is null ? "" : $" Bu cihaz için seri bağlantıyı ({d.SerialPort}) kullanın."));
        var at = await _usb.AttachAsync(d.BusId!, ct).ConfigureAwait(false);
        if (!Own(att, () => att.BusId = at.BusId))
        {
            try { await _usb.DetachAsync(at.BusId, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw Aborted();
        }
        lock (_lock)
        {
            if (att.Cts.IsCancellationRequested || !IsCurrent(d.DeviceId, att)) throw Aborted();
            att.State = DeviceStates.Attached; att.LocalPort = $"USB port {at.VhciPort}"; att.Error = null;
        }
        Raise();
    }

    /// <summary>device.detach. Bağlanma sürüyorsa onu da iptal eder; dönüşte sanal COM ucu kapanmış ve çift serbesttir.</summary>
    public async Task<Device?> DetachAsync(string deviceId, CancellationToken ct = default)
    {
        Attachment? a;
        lock (_lock)
        {
            if (!_att.TryGetValue(deviceId, out a)) return GetDevice(deviceId);
            a.State = DeviceStates.Detaching;
        }
        Raise();
        await ReleaseAsync(a).ConfigureAwait(false);
        lock (_lock) { if (IsCurrent(deviceId, a)) _att.Remove(deviceId); }
        Raise();
        return GetDevice(deviceId);
    }

    /// <summary>Oturum kapanışı: tüm bağlantılar (bağlanmakta olanlar dahil) bırakılır, sanal COM uçları kapanır.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ctl.ControlReceived -= OnControl;
        List<Attachment> all;
        lock (_lock) all = _att.Values.ToList();
        await Task.WhenAll(all.Select(ReleaseAsync)).ConfigureAwait(false);
        lock (_lock) _att.Clear();
        await _usb.DisposeAsync().ConfigureAwait(false);
    }
}
