using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Tme.Core.Devices;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tests.Devices;

internal static class DeviceTestUtil
{
    public static async Task<(Mux Host, Mux Controller)> MuxPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var opts = new HostAuthOptions
        {
            HostId = "123456789", Salt = new byte[16], Iterations = 1000,
            GetCredentials = () => new[] { new HostCredential("pw", false) },
        };
        var clientTcp = new TcpClient();
        var connect = clientTcp.ConnectAsync(IPAddress.Loopback, port);
        var serverTcp = await listener.AcceptTcpClientAsync();
        await connect;
        listener.Stop();
        var hostCh = SecureChannel.AcceptAsServerAsync(new RemoteEndpointStream(serverTcp.GetStream(), "1"), opts, default);
        var ctrlCh = SecureChannel.ConnectAsClientAsync(clientTcp.GetStream(), "pw", null, default);
        await Task.WhenAll(hostCh, ctrlCh);
        var host = new Mux(hostCh.Result, true);
        var controller = new Mux(ctrlCh.Result, false);
        host.Start(); controller.Start();
        return (host, controller);
    }

    public static async Task WaitUntil(Func<bool> cond, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Koşul gerçekleşmedi.");
            await Task.Delay(10);
        }
    }
}

/// <summary>Sürücüsüz sahte seri uç: testte hem "cihaz" hem "yerel uygulama" rolünü oynar.</summary>
internal sealed class FakeSerialEndpoint : ISerialEndpoint
{
    private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>();
    private readonly object _lock = new();
    private readonly MemoryStream _received = new();
    private byte[]? _cur;
    private int _pos;

    public List<SerialConfig> AppliedConfigs { get; } = [];
    public List<SerialLines> AppliedLines { get; } = [];
    public bool Disposed { get; private set; }

    public event Action<SerialConfig>? ConfigChanged;
    public event Action<SerialLines>? LinesChanged;

    public void Emit(byte[] data) => _out.Writer.TryWrite(data);
    public void RaiseConfig(SerialConfig c) => ConfigChanged?.Invoke(c);
    public void RaiseLines(SerialLines l) => LinesChanged?.Invoke(l);

    public byte[] Received { get { lock (_lock) return _received.ToArray(); } }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (_cur is null || _pos >= _cur.Length)
        {
            if (!await _out.Reader.WaitToReadAsync(ct)) return 0;
            if (_out.Reader.TryRead(out _cur)) _pos = 0;
        }
        int n = Math.Min(buffer.Length, _cur.Length - _pos);
        _cur.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        lock (_lock) _received.Write(data.Span);
        return ValueTask.CompletedTask;
    }

    public void ApplyConfig(SerialConfig config) { lock (_lock) AppliedConfigs.Add(config); }
    public void ApplyLines(SerialLines lines) { lock (_lock) AppliedLines.Add(lines); }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        _out.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeProbe : ISystemProbe
{
    public HashSet<string> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Registry { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ServiceExists(string name) => Services.Contains(name);
    public string? RegistryString(string k, string v) => Registry.TryGetValue(k + "|" + v, out var s) ? s : null;
    public bool FileExists(string path) => Files.Contains(path);
    public string? FileVersion(string path) => null;
    public bool IsElevated { get; set; }
}

internal sealed class FakeRunner : IProcessRunner
{
    public List<string> Calls { get; } = [];
    public Func<string, (int, string)> Handler { get; set; } = _ => (0, "");
    public Task<(int ExitCode, string Output)> RunAsync(string exe, string args, string? workDir, CancellationToken ct)
    {
        lock (Calls) Calls.Add(args);
        return Task.FromResult(Handler(args));
    }
}

internal sealed class FakeControlChannel : IControlChannel
{
    public List<JsonElement> Sent { get; } = [];
    public event Action<JsonElement>? ControlReceived;
    public ValueTask SendControlAsync(object message, CancellationToken ct = default)
    {
        var el = JsonSerializer.SerializeToElement(message, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        lock (Sent) Sent.Add(el);
        return ValueTask.CompletedTask;
    }
    public void Receive(object message) => ControlReceived?.Invoke(JsonSerializer.SerializeToElement(message));
}

internal sealed class FakeDeviceSource : IDeviceSource
{
    public List<HostDevice> Devices { get; set; } = [];
    public IReadOnlyList<HostDevice> Enumerate() => Devices.ToList();
}

/// <summary>Bellek içi sahte USB/IP sunucusu: IMPORT'u yanıtlar, IN için sabit veri, OUT için uzunluk döndürür.</summary>
internal sealed class FakeUsbIpBackend : IUsbIpServerBackend
{
    public static readonly byte[] InData = "IN-DATA-FROM-DEVICE"u8.ToArray();
    public List<byte[]> OutReceived { get; } = [];
    public int Connects;

    public DriverInfo GetStatus() => new() { Id = "usbip-host", Side = "remote", Status = DriverStatus.Ok, Name = "fake" };
    public Task<IReadOnlyList<HostDevice>?> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<HostDevice>?>(null);

    public Task<Stream> ConnectAsync(string busId, CancellationToken ct)
    {
        Interlocked.Increment(ref Connects);
        var (a, b) = DuplexPipe.CreatePair();
        _ = Task.Run(() => Serve(b, busId));
        return Task.FromResult(a);
    }

    private async Task Serve(Stream s, string busId)
    {
        try
        {
            var h = await UsbIpCodec.ReadOpHeaderAsync(s, default);
            if (h?.Code != UsbIp.OpReqImport) return;
            var bus = await UsbIpCodec.ReadImportBodyAsync(s, default);
            await s.WriteAsync(UsbIpCodec.RepImport(0, new UsbIpDevice { BusId = bus, Path = "/fake/" + bus, IdVendor = 0x0403, IdProduct = 0x6001, Speed = 2 }));
            var reader = new UsbIpUrbReader(s);
            while (await reader.ReadAsync(default) is { } urb)
            {
                if (urb.Command == UsbIp.CmdSubmit)
                {
                    var ret = urb.Direction == UsbIp.DirIn
                        ? new UsbIpUrb { Command = UsbIp.RetSubmit, SeqNum = urb.SeqNum, ActualLength = InData.Length, Data = InData }
                        : new UsbIpUrb { Command = UsbIp.RetSubmit, SeqNum = urb.SeqNum, ActualLength = urb.Data.Length };
                    if (urb.Direction == UsbIp.DirOut) lock (OutReceived) OutReceived.Add(urb.Data);
                    await s.WriteAsync(UsbIpCodec.EncodeUrb(ret));
                }
                else if (urb.Command == UsbIp.CmdUnlink)
                    await s.WriteAsync(UsbIpCodec.EncodeUrb(new UsbIpUrb { Command = UsbIp.RetUnlink, SeqNum = urb.SeqNum, Status = -104 }));
            }
        }
        catch { }
        finally { s.Dispose(); }
    }
}

/// <summary>
/// Sahte VHCI: AttachAsync'te usbip-win2'nin yapacağını yapar — verilen TCP uç noktasına bağlanır, OP_REQ_IMPORT gönderir,
/// bir IN ve bir OUT URB'si yollar, yanıtları kaydeder.
/// </summary>
internal sealed class FakeVhci : IVhciDriver
{
    public string Status { get; set; } = DriverStatus.Ok;
    public string? ImportBusIdOverride { get; set; }
    public int AttachCalls;
    public uint ImportStatus = 99;
    public UsbIpDevice? ImportedDevice;
    public UsbIpUrb? InReply, OutReply, UnlinkReply;
    public int Detached;
    private TcpClient? _tcp;

    public DriverInfo GetStatus() => new() { Id = "usbip", Side = "local", Status = Status, Name = "fake vhci" };

    public async Task<int> AttachAsync(string host, int tcpPort, string busId, CancellationToken ct)
    {
        Interlocked.Increment(ref AttachCalls);
        _tcp = new TcpClient();
        await _tcp.ConnectAsync(host, tcpPort, ct);
        var s = _tcp.GetStream();
        await s.WriteAsync(UsbIpCodec.ReqImport(ImportBusIdOverride ?? busId), ct);
        var h = await UsbIpCodec.ReadOpHeaderAsync(s, ct) ?? throw new IOException("eof");
        ImportStatus = h.Status;
        ImportedDevice = await UsbIpCodec.ReadRepImportBodyAsync(s, h.Status, ct);
        if (h.Status != 0) throw new DeviceException("failed", "import reddedildi");

        var reader = new UsbIpUrbReader(s);
        var cmdIn = new UsbIpUrb { Command = UsbIp.CmdSubmit, SeqNum = 1, DevId = 0x10002, Direction = UsbIp.DirIn, Ep = 1, TransferBufferLength = 64 };
        var cmdOut = new UsbIpUrb { Command = UsbIp.CmdSubmit, SeqNum = 2, DevId = 0x10002, Direction = UsbIp.DirOut, Ep = 2, TransferBufferLength = 5, Data = "HELLO"u8.ToArray() };
        var unlink = new UsbIpUrb { Command = UsbIp.CmdUnlink, SeqNum = 3, DevId = 0x10002, UnlinkSeqNum = 1 };
        reader.TrackOutgoing(cmdIn); reader.TrackOutgoing(cmdOut);
        await s.WriteAsync(UsbIpCodec.EncodeUrb(cmdIn), ct);
        InReply = await reader.ReadAsync(ct);
        await s.WriteAsync(UsbIpCodec.EncodeUrb(cmdOut), ct);
        OutReply = await reader.ReadAsync(ct);
        await s.WriteAsync(UsbIpCodec.EncodeUrb(unlink), ct);
        UnlinkReply = await reader.ReadAsync(ct);
        return 1;
    }

    public Task DetachAsync(int vhciPort, CancellationToken ct)
    {
        Interlocked.Increment(ref Detached);
        _tcp?.Dispose();
        return Task.CompletedTask;
    }
}
