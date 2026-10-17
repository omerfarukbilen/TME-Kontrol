using Tme.Core.Protocol;

namespace Tme.Core.Devices;

/// <summary>Cihaz katmanının StreamTarget türleri.</summary>
public static class DeviceStreamKinds
{
    /// <summary>Sanal COM köprüsü: port/baud/... alanları "serial" ile aynı; içerik <see cref="SerialFrame"/> çerçeveli.</summary>
    public const string SerialBridge = "serial-bridge";
    /// <summary>USB/IP: busId alanı; içerik ham USB/IP (OP_REQ_IMPORT + URB).</summary>
    public const string UsbIp = "usbip";
}

/// <summary>
/// Controller tarafı: uzak COM portuna "serial-bridge" stream'i açar ve yerel uca (sanal COM çiftinin bizdeki ucu)
/// bağlar. Yerel uygulamanın baud/parite/stop ve RTS/DTR değişiklikleri bant içi çerçevelerle karşıya gider.
/// </summary>
public sealed class SerialBridgeClient : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly ISerialEndpoint _local;
    private Task _run = Task.CompletedTask;

    public string RemotePort { get; }
    /// <summary>Köprü bitince tamamlanır (karşı taraf kapattı, uç kapandı ya da Dispose).</summary>
    public Task Completion => _run;
    /// <summary>Karşı taraftan gelen hata (ör. desteklenmeyen baud).</summary>
    public event Action<string>? RemoteError;

    private SerialBridgeClient(string remotePort, ISerialEndpoint local)
    {
        RemotePort = remotePort;
        _local = local;
    }

    /// <summary>Uzak porta bağlanır. Host reddederse <see cref="DeviceException"/> (Code: permission-denied, busy…).</summary>
    public static async Task<SerialBridgeClient> ConnectAsync(IStreamMux mux, string remotePort, ISerialEndpoint local,
        SerialConfig? initial = null, CancellationToken ct = default)
    {
        initial ??= new SerialConfig();
        var target = new StreamTarget
        {
            Kind = DeviceStreamKinds.SerialBridge, PortRaw = System.Text.Json.JsonSerializer.SerializeToElement(remotePort),
            Baud = initial.Baud, DataBits = initial.DataBits, Parity = initial.Parity, StopBits = initial.StopBits,
            Handshake = initial.Handshake,
        };
        Stream link;
        try { link = await mux.OpenStreamAsync(target, ct).ConfigureAwait(false); }
        catch (StreamOpenException ex)
        {
            SerialTrace.Current?.Event("ctrl " + remotePort, "uzak port açılamadı: " + ex.Message);
            throw DeviceException.FromWire(ex.Message);
        }

        var c = new SerialBridgeClient(remotePort, local);
        c._run = Task.Run(async () =>
        {
            try { await SerialBridge.RunAsync(link, local, initial, m => c.RemoteError?.Invoke(m), c._cts.Token, "ctrl " + remotePort).ConfigureAwait(false); }
            catch (Exception ex) { SerialTrace.Current?.Error("ctrl " + remotePort, "köprü", ex); }
            finally { try { await link.DisposeAsync().ConfigureAwait(false); } catch { } }
        });
        return c;
    }

    private int _disposed;

    /// <summary>Kapanışta köprünün kendiliğinden bitmesi için azami bekleme; dolarsa yerel uç yine de kapatılır.</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        // Köprü bir G/Ç'de takılı kalsa bile yerel uç (sanal COM tutamacı) kapanmalı: aksi hâlde uç bir sonraki
        // açılışta "Erişim engellendi" verir. Uç kapanınca takılı okuma/yazma da biter.
        try { await _run.WaitAsync(StopWait).ConfigureAwait(false); } catch { }
        try { await _local.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await _run.WaitAsync(StopWait).ConfigureAwait(false); } catch { }
    }
}
