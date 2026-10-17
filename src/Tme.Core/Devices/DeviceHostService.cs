using System.Text.Json;
using Tme.Core.Protocol;

namespace Tme.Core.Devices;

/// <summary>
/// Host tarafı oturum başına cihaz hizmeti. Kontrol kanalında {"type":"deviceList"} isteğini yanıtlar, envanter
/// değişince {"type":"devices","data":HostDeviceList} gönderir; "serial-bridge"/"usbip" stream'lerini izinle kabul eder.
/// Yalnız izin verilen türdeki cihazlar listelenir; izin yoksa liste boştur ve bağlama reddedilir.
/// </summary>
public sealed class DeviceHostService : IDisposable
{
    private readonly IControlChannel _ctl;
    private readonly DeviceInventory _inventory;
    private readonly bool _ownsInventory;
    private readonly Func<bool> _allowSerial, _allowUsb;

    public SerialBridgeHost Serial { get; }
    public UsbIpHost Usb { get; }

    /// <summary>Uzaktan kullanılan cihazlar değişti (host ekranı göstergesi).</summary>
    public event Action<IReadOnlyList<ActiveDevice>>? ActiveChanged;

    public DeviceHostService(IControlChannel control, Func<bool> allowSerial, Func<bool> allowUsb,
        DeviceInventory? inventory = null, SerialBridgeHost? serial = null, UsbIpHost? usb = null)
    {
        _ctl = control;
        _allowSerial = allowSerial;
        _allowUsb = allowUsb;
        _ownsInventory = inventory is null;
        _inventory = inventory ?? new DeviceInventory();
        Serial = serial ?? new SerialBridgeHost(allowSerial);
        Usb = usb ?? new UsbIpHost(allowUsb);
        Serial.ActiveChanged += (_, _) => OnActiveChanged();
        Usb.ActiveChanged += (_, _) => OnActiveChanged();
        _inventory.Changed += OnInventoryChanged;
        _ctl.ControlReceived += OnControl;
    }

    public void Start()
    {
        if (_allowSerial() || _allowUsb()) _inventory.Start();
    }

    /// <summary>HostStreamFactory.DeviceHandler olarak takılır.</summary>
    public Task<Stream> CreateStreamAsync(StreamTarget target, CancellationToken ct) => target.Kind switch
    {
        DeviceStreamKinds.SerialBridge => Serial.AcceptAsync(target, ct),
        DeviceStreamKinds.UsbIp => Usb.AcceptAsync(target, ct),
        _ => throw new NotSupportedException($"Bilinmeyen cihaz akışı: {target.Kind}"),
    };

    public IReadOnlyList<ActiveDevice> Active =>
        Serial.ActivePorts.Select(p => new ActiveDevice(HostDevice.SerialId(p), "serial", p))
            .Concat(Usb.ActiveBusIds.Select(b => new ActiveDevice(HostDevice.UsbId(b), "usb", "USB " + b)))
            .ToList();

    private void OnActiveChanged()
    {
        ActiveChanged?.Invoke(Active);
        _ = PushAsync();
    }

    private void OnInventoryChanged(IReadOnlyList<HostDevice> list) => _ = PushAsync();

    private void OnControl(JsonElement msg)
    {
        if (msg.TryGetProperty("type", out var t) && t.GetString() == "deviceList")
        {
            _inventory.Refresh();
            _ = PushAsync();
        }
    }

    /// <summary>Güncel listeyi oluşturur (izinlere göre süzülmüş).</summary>
    public async Task<HostDeviceList> BuildListAsync(CancellationToken ct = default)
    {
        bool s = _allowSerial(), u = _allowUsb();
        var devices = new List<HostDevice>();
        var inv = _inventory.Current;
        if (s)
            devices.AddRange(inv.Where(d => d.Kind == "serial").Select(d => d with
            {
                AttachedRemote = Serial.IsActive(d.Port ?? ""),
                InUse = d.InUse && !Serial.IsActive(d.Port ?? ""), // yalnız başka kullanıcılar
            }));
        var drivers = new List<DriverInfo>();
        if (u)
        {
            drivers.Add(Usb.Backend.GetStatus());
            IReadOnlyList<HostDevice>? fromBackend = null;
            try { fromBackend = await Usb.Backend.ListAsync(ct).ConfigureAwait(false); } catch { }
            var usbList = fromBackend ?? inv.Where(d => d.Kind == "usb").ToList();
            devices.AddRange(usbList.Select(d => d with
            {
                // usbipd listesinde COM eşlemesi yoksa envanterden VID:PID ile tamamla
                SerialPort = d.SerialPort ?? inv.FirstOrDefault(x => x.Kind == "serial" && x.Vid == d.Vid && x.Pid == d.Pid && d.Vid != null)?.Port,
                AttachedRemote = Usb.IsActive(d.BusId ?? ""),
                InUse = d.InUse && !Usb.IsActive(d.BusId ?? ""),
            }));
        }
        return new HostDeviceList { Devices = devices, Drivers = drivers, SerialAllowed = s, UsbAllowed = u };
    }

    public async Task PushAsync()
    {
        try
        {
            var data = await BuildListAsync().ConfigureAwait(false);
            await _ctl.SendControlAsync(new { type = "devices", data }).ConfigureAwait(false);
        }
        catch { }
    }

    public void Dispose()
    {
        _ctl.ControlReceived -= OnControl;
        _inventory.Changed -= OnInventoryChanged;
        Serial.CloseAll();
        Usb.CloseAll();
        if (_ownsInventory) _inventory.Dispose();
    }
}
