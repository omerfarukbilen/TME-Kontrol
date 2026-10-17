using Tme.Core.Protocol;

namespace Tme.Core.Ether;

/// <summary>
/// Controller tarafı Ethernet köprüsü. Yerel TAP sanal adaptörünü (çerçeve kanalı) açar, Mux üzerinde
/// <c>kind:"ether"</c> stream'i açar ve ikisi arasında <see cref="EtherBridgeStream"/> ile çerçeve pompalar.
/// Durum geçişlerinde ve köprü açıkken saniyede bir <see cref="StateChanged"/> ile <see cref="EtherState"/> yayınlar
/// (LocalBridge bunu <c>ether.update</c> olayına çevirir).
/// </summary>
public sealed class EtherBridgeClient : IAsyncDisposable
{
    private readonly IStreamMux _mux;
    private readonly string _sessionId;
    private readonly Func<CancellationToken, Task<IFrameChannel>> _tapFactory;
    private readonly bool _emitPeriodicStats;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private EtherBridgeState _state = EtherBridgeState.Off;
    private string? _error;
    private string _localAdapter;
    private string? _remoteNicId;
    private IReadOnlyList<NicInfo> _nics = Array.Empty<NicInfo>();
    private IReadOnlyList<DriverInfo> _drivers = Array.Empty<DriverInfo>();

    private EtherBridgeStream? _bridge;
    private Stream? _muxStream;
    private CancellationTokenSource? _runCts;
    private Task? _statsTask;
    private int _disposed;

    public event Action<EtherState>? StateChanged;

    public EtherBridgeClient(
        IStreamMux mux,
        string sessionId,
        Func<CancellationToken, Task<IFrameChannel>> tapFactory,
        string localAdapter = "TME Uzak Ağ",
        bool emitPeriodicStats = true)
    {
        _mux = mux ?? throw new ArgumentNullException(nameof(mux));
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _tapFactory = tapFactory ?? throw new ArgumentNullException(nameof(tapFactory));
        _localAdapter = localAdapter;
        _emitPeriodicStats = emitPeriodicStats;
    }

    /// <summary>LocalBridge, uzak NIC listesini (host envanterinden) ve sürücü durumlarını buraya besler.</summary>
    public void SetInventory(IReadOnlyList<NicInfo> nics, IReadOnlyList<DriverInfo> drivers)
    {
        _nics = nics ?? Array.Empty<NicInfo>();
        _drivers = drivers ?? Array.Empty<DriverInfo>();
    }

    public EtherState Current => BuildState();

    /// <summary>Köprüyü açar. Hata/izin yoksa durum <c>error</c> döner (çökmez).</summary>
    public async Task<EtherState> StartAsync(string remoteNicId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(remoteNicId)) throw new ArgumentException("Uzak NIC kimliği boş.", nameof(remoteNicId));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state is EtherBridgeState.On or EtherBridgeState.Starting) return BuildState();

            _error = null;
            _remoteNicId = remoteNicId;
            SetState(EtherBridgeState.Starting);

            IFrameChannel tap;
            try { tap = await _tapFactory(ct).ConfigureAwait(false); }
            catch (Exception ex) { return Fail($"Yerel sanal adaptör açılamadı: {ex.Message}"); }

            Stream muxStream;
            try { muxStream = await _mux.OpenStreamAsync(StreamTarget.Ether(remoteNicId), ct).ConfigureAwait(false); }
            catch (StreamOpenException ex) { await SafeDispose(tap).ConfigureAwait(false); return Fail($"Uzak taraf köprüyü reddetti: {ex.Message}"); }
            catch (Exception ex) { await SafeDispose(tap).ConfigureAwait(false); return Fail($"Köprü akışı açılamadı: {ex.Message}"); }

            _runCts = new CancellationTokenSource();
            _bridge = new EtherBridgeStream(tap, _stats, ct: _runCts.Token);
            _muxStream = muxStream;
            _ = PumpAsync(_bridge, muxStream, _runCts.Token);

            SetState(EtherBridgeState.On);
            if (_emitPeriodicStats) _statsTask = Task.Run(() => StatsLoopAsync(_runCts.Token));
            return BuildState();
        }
        finally { _gate.Release(); }
    }

    private readonly EtherStats _stats = new();

    private async Task PumpAsync(Stream bridge, Stream muxStream, CancellationToken ct)
    {
        Exception? err = null;
        try { await StreamPump.PumpAsync(bridge, muxStream, ct: ct).ConfigureAwait(false); }
        catch (Exception ex) { err = ex; }

        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_state is EtherBridgeState.Stopping or EtherBridgeState.Off) return; // StopAsync yönetiyor
            if (ct.IsCancellationRequested) { SetState(EtherBridgeState.Off); return; }
            _error = err?.Message;
            SetState(err is null ? EtherBridgeState.Off : EtherBridgeState.Error);
        }
        finally { _gate.Release(); }
    }

    public async Task<EtherState> StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state is EtherBridgeState.Off) return BuildState();
            SetState(EtherBridgeState.Stopping);
            _runCts?.Cancel();
            var bridge = _bridge; _bridge = null; _muxStream = null;
            if (bridge is not null) await SafeDispose(bridge).ConfigureAwait(false);
            _runCts?.Dispose(); _runCts = null;
            _error = null;
            SetState(EtherBridgeState.Off);
            return BuildState();
        }
        finally { _gate.Release(); }
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                if (_state == EtherBridgeState.On) StateChanged?.Invoke(BuildState());
            }
        }
        catch (OperationCanceledException) { }
    }

    private EtherState Fail(string message)
    {
        _error = message;
        SetState(EtherBridgeState.Error);
        return BuildState();
    }

    private void SetState(EtherBridgeState s)
    {
        _state = s;
        StateChanged?.Invoke(BuildState());
    }

    private EtherState BuildState() => new()
    {
        SessionId = _sessionId,
        State = EtherState.StateString(_state),
        Error = _error,
        LocalAdapter = _localAdapter,
        RemoteNicId = _remoteNicId,
        Nics = _nics.Select(EtherState.NicDto.From).ToArray(),
        Drivers = _drivers.Select(EtherState.DriverDto.From).ToArray(),
        Stats = EtherState.StatsDto.From(_stats.Snapshot()),
    };

    private static async Task SafeDispose(IAsyncDisposable d) { try { await d.DisposeAsync().ConfigureAwait(false); } catch { } }
    private static async Task SafeDispose(Stream s) { try { await s.DisposeAsync().ConfigureAwait(false); } catch { } }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        _gate.Dispose();
    }
}
