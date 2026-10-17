using System.Collections.Concurrent;
using Tme.Core.Protocol;

namespace Tme.Core.Devices;

/// <summary>
/// Host tarafı: controller'ın açtığı "serial-bridge" stream'ini gerçek COM portuna bağlar.
/// İzin (serial) yoksa hiçbir port açılmaz. Etkin portlar host göstergesi için <see cref="ActiveChanged"/> ile bildirilir.
/// </summary>
public sealed class SerialBridgeHost
{
    private readonly Func<bool> _allow;
    private readonly Func<string, SerialConfig, ISerialEndpoint> _open;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="allowSerial">Karşı tarafın verdiği seri izni (her açılışta sorulur).</param>
    /// <param name="openPort">Gerçek portu açar (varsayılan <see cref="SystemSerialPortEndpoint"/>); testte sahte uç.</param>
    public SerialBridgeHost(Func<bool> allowSerial, Func<string, SerialConfig, ISerialEndpoint>? openPort = null)
    {
        _allow = allowSerial;
        _open = openPort ?? ((port, cfg) => new SystemSerialPortEndpoint(port, cfg));
    }

    /// <summary>(port, etkin mi) — host ekranındaki "uzaktan kullanılıyor" göstergesi için.</summary>
    public event Action<string, bool>? ActiveChanged;
    public IReadOnlyCollection<string> ActivePorts => _active.Keys.ToList();
    public bool IsActive(string port) => _active.ContainsKey(port);

    /// <summary>HostStreamFactory'den çağrılır; Mux'a verilecek stream ucunu döndürür.</summary>
    public Task<Stream> AcceptAsync(StreamTarget target, CancellationToken ct)
    {
        if (!_allow()) throw new DeviceException("permission-denied", "Seri port için karşı tarafın izni yok.");
        var port = target.SerialPort;
        if (string.IsNullOrWhiteSpace(port)) throw new DeviceException("not-found", "Seri port adı yok.");

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_active.TryAdd(port, cts))
        {
            cts.Dispose();
            throw new DeviceException("busy", $"{port} zaten uzaktan kullanılıyor.");
        }

        var cfg = new SerialConfig
        {
            Baud = target.Baud, DataBits = target.DataBits, Parity = target.Parity, StopBits = target.StopBits,
            Handshake = target.Handshake,
        };
        ISerialEndpoint ep;
        try { ep = _open(port, cfg); }
        catch (Exception ex)
        {
            SerialTrace.Current?.Error("host " + port, "port açma", ex);
            _active.TryRemove(port, out _);
            cts.Dispose();
            if (ex is DeviceException) throw;
            if (ex is UnauthorizedAccessException)
                throw new DeviceException("busy", $"{port} başka bir uygulama tarafından kullanılıyor.");
            throw new DeviceException("failed", $"{port} açılamadı: {ex.Message}");
        }

        var (muxSide, bridgeSide) = DuplexPipe.CreatePair();
        ActiveChanged?.Invoke(port, true);
        _ = Task.Run(async () =>
        {
            try { await SerialBridge.RunAsync(bridgeSide, ep, null, null, cts.Token, "host " + port).ConfigureAwait(false); }
            catch (Exception ex) { SerialTrace.Current?.Error("host " + port, "köprü", ex); }
            finally
            {
                try { await ep.DisposeAsync().ConfigureAwait(false); } catch { }
                bridgeSide.Dispose();
                _active.TryRemove(port, out _);
                cts.Dispose();
                ActiveChanged?.Invoke(port, false);
            }
        });
        return Task.FromResult(muxSide);
    }

    /// <summary>Tüm köprüleri kapatır (oturum bitince).</summary>
    public void CloseAll()
    {
        foreach (var c in _active.Values) { try { c.Cancel(); } catch { } }
    }
}
