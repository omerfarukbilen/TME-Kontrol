using System.Text.Json;
using System.Text.Json.Serialization;
using Tme.Core.Devices;
using Tme.Core.Ether;
using Tme.Core.Protocol;
using Tme.Core.Tunnels;

namespace Tme.Core.Sessions;

/// <summary>Host ekranı göstergesi için: şu an köprülenen uzak NIC.</summary>
public sealed record ActiveEtherBridge(
    [property: JsonPropertyName("nicId")] string NicId,
    [property: JsonPropertyName("name")] string Name);

/// <summary>
/// Control <c>{"type":"etherInventory","data":...}</c> verisi (host → controller): köprülenebilir NIC'ler ve uzak
/// sürücü (Npcap) durumu. <c>allowed=false</c> ise oturumun Ethernet izni yoktur; liste boş gelir.
/// </summary>
public sealed record EtherInventoryData
{
    [JsonPropertyName("allowed")] public bool Allowed { get; init; }
    [JsonPropertyName("nics")] public IReadOnlyList<EtherState.NicDto> Nics { get; init; } = Array.Empty<EtherState.NicDto>();
    [JsonPropertyName("drivers")] public IReadOnlyList<EtherState.DriverDto> Drivers { get; init; } = Array.Empty<EtherState.DriverDto>();
}

/// <summary>
/// Host oturumunun çevre birimi katmanı: tünel/seri/ether/USB stream kabulü, cihaz hizmeti ve NIC envanteri.
/// Tüm izin denetimleri oturumun onaylanmış (sabit) <see cref="Perms"/>'inden gelir. Aktif köprü/cihaz değişince
/// <see cref="ActiveChanged"/> yayınlanır (host ekranındaki gösterge).
/// </summary>
public sealed class HostPeripherals : IAsyncDisposable
{
    private readonly IStreamMux _mux;
    private readonly IControlChannel _ctl;
    private readonly Perms _perms;
    private readonly INicProvider? _nics;
    private readonly object _lock = new();
    private readonly List<ActiveEtherBridge> _activeEther = new();
    private int _disposed;

    public HostStreamFactory Factory { get; }
    public DeviceHostService Devices { get; }

    /// <summary>Aktif ether köprüsü ya da uzaktan kullanılan cihaz kümesi değişti.</summary>
    public event Action? ActiveChanged;

    public HostPeripherals(IStreamMux mux, IControlChannel control, Perms perms, INicProvider? nicProvider,
        DeviceHostService? devices = null)
    {
        _mux = mux;
        _ctl = control;
        _perms = perms;
        _nics = nicProvider;
        Devices = devices ?? new DeviceHostService(control, () => _perms.Serial, () => _perms.Usb);
        Devices.ActiveChanged += _ => ActiveChanged?.Invoke();
        Factory = new HostStreamFactory
        {
            AllowTunnel = () => _perms.Tunnel,
            AllowSerial = () => _perms.Serial,
            AllowEther = () => _perms.Ether,
            AllowUsb = () => _perms.Usb,
            NicProvider = _nics,
            DeviceHandler = Devices.CreateStreamAsync,
        };
    }

    /// <summary>Herhangi bir stream türüne izin varsa kabul işleyicisini takar (yoksa tüm stream'ler reddedilir).</summary>
    public void Start()
    {
        _ctl.ControlReceived += OnControl;
        if (_perms.Tunnel || _perms.Serial || _perms.Ether || _perms.Usb) _mux.StreamAcceptHandler = AcceptAsync;
        Devices.Start();
    }

    public IReadOnlyList<ActiveEtherBridge> ActiveEther { get { lock (_lock) return _activeEther.ToList(); } }
    public IReadOnlyList<ActiveDevice> ActiveDevices => Devices.Active;

    /// <summary>Mux.StreamAcceptHandler: fabrikaya devreder; ether köprülerini gösterge için izler.</summary>
    public async Task<Stream> AcceptAsync(StreamTarget target, CancellationToken ct)
    {
        var stream = await Factory.CreateAsync(target, ct).ConfigureAwait(false);
        if (target.Kind != "ether") return stream;

        string nicId = target.NicId ?? "";
        string name = nicId;
        try { name = _nics?.List().FirstOrDefault(n => n.Id == nicId)?.Name ?? nicId; } catch { }
        var entry = new ActiveEtherBridge(nicId, name);
        lock (_lock) _activeEther.Add(entry);
        ActiveChanged?.Invoke();
        return new DisposeNotifyStream(stream, () =>
        {
            bool removed;
            lock (_lock) removed = _activeEther.Remove(entry);
            if (removed) ActiveChanged?.Invoke();
        });
    }

    private void OnControl(JsonElement msg)
    {
        if (msg.TryGetProperty("type", out var t) && t.GetString() == "etherInventory")
            _ = Task.Run(SendEtherInventoryAsync);
    }

    /// <summary>İzinliyse NIC listesi + Npcap durumu; değilse <c>allowed=false</c> ve boş liste.</summary>
    public EtherInventoryData BuildEtherInventory()
    {
        if (!_perms.Ether) return new EtherInventoryData { Allowed = false };
        if (_nics is null)
            return new EtherInventoryData
            {
                Allowed = true,
                Drivers = [EtherState.DriverDto.From(new Ether.DriverInfo
                {
                    Id = "npcap", Name = "Npcap", Side = "remote", Status = Ether.DriverStatus.Unsupported,
                    Detail = "Uzak tarafta Ethernet köprüsü desteklenmiyor.",
                })],
            };
        IReadOnlyList<NicInfo> list;
        try { list = _nics.List(); } catch { list = Array.Empty<NicInfo>(); }
        Ether.DriverInfo drv;
        try { drv = _nics.DriverState(); }
        catch (Exception ex)
        {
            drv = new Ether.DriverInfo { Id = "npcap", Name = "Npcap", Side = "remote", Status = Ether.DriverStatus.Error, Detail = ex.Message };
        }
        return new EtherInventoryData
        {
            Allowed = true,
            Nics = list.Select(EtherState.NicDto.From).ToArray(),
            Drivers = [EtherState.DriverDto.From(drv)],
        };
    }

    private async Task SendEtherInventoryAsync()
    {
        try { await _ctl.SendControlAsync(new { type = "etherInventory", data = BuildEtherInventory() }).ConfigureAwait(false); }
        catch { }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _ctl.ControlReceived -= OnControl;
        _mux.StreamAcceptHandler = null;
        Devices.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Kapatılınca bir kez geri çağırım yapan saydam sarmalayıcı (StreamPump sonunda kapatır).</summary>
    private sealed class DisposeNotifyStream(Stream inner, Action onClosed) : Stream
    {
        private int _closed;
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] b, int o, int c) => inner.Read(b, o, c);
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => inner.ReadAsync(b, ct);
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => inner.ReadAsync(b, o, c, ct);
        public override void Write(byte[] b, int o, int c) => inner.Write(b, o, c);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => inner.WriteAsync(b, ct);
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) => inner.WriteAsync(b, o, c, ct);
        public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();

        private void Closed() { if (Interlocked.Exchange(ref _closed, 1) == 0) onClosed(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { try { inner.Dispose(); } finally { Closed(); } }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            try { await inner.DisposeAsync().ConfigureAwait(false); } finally { Closed(); }
            GC.SuppressFinalize(this);
        }
    }
}
