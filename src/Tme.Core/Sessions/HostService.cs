using System.Collections.Concurrent;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Sessions;

/// <summary>Host ayarları (UI-API.md HostSettings). permanentPassword null ise gözetimsiz erişim kapalı.</summary>
public sealed class HostSettings
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = Wire.DefaultHostPort;
    public bool RequireConsent { get; set; } = true;
    public string? PermanentPassword { get; set; }
    public Perms DefaultPerms { get; set; } = Perms.Default;
    public bool AllowLanDiscovery { get; set; } = true;
    public bool UseRelay { get; set; } = true;
    public string RelayAddress { get; set; } = "";
}

/// <summary>Gelen bağlantı isteği (kullanıcı onayı için).</summary>
public sealed record IncomingRequest(string RequestId, string RemoteAddress, string Via);

/// <summary>
/// Her zaman açık host servisi: doğrudan + relay bağlantılarını dinler, kimlik doğrular,
/// kullanıcı onayı ister ve oturumları yönetir.
/// </summary>
public sealed class HostService : IAsyncDisposable
{
    private readonly HostListener _listener = new();
    private readonly AuthThrottle _throttle = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(AuthDecision, Perms)>> _pending = new();
    private readonly ConcurrentDictionary<string, HostSession> _sessions = new();
    private RelayHostClient? _relay;
    private readonly CancellationTokenSource _cts = new();

    public string HostId { get; } = HostIdentity.GetStableId();
    public string TempPassword { get; private set; } = HostIdentity.NewTempPassword();
    public HostSettings Settings { get; }
    public bool Listening => _listener.IsListening;
    public bool RelayConnected => _relay?.IsConnected ?? false;
    /// <summary>Kullanıcı onayı için azami bekleme; dolunca istek reddedilir.</summary>
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public event Action<IncomingRequest>? IncomingRequestRaised;
    /// <summary>Kullanıcı yanıtlamadan biten istek (onay süresi doldu / servis kapandı): requestId. UI onay penceresini kapatır.</summary>
    public event Action<string>? IncomingRequestCancelled;
    public event Action<HostSession>? SessionStarted;
    public event Action<string, string>? SessionClosed; // (sessionId, reason)
    public event Action? StateChanged;

    public HostService(HostSettings? settings = null) => Settings = settings ?? new HostSettings();

    public IReadOnlyList<HostSession> Sessions => _sessions.Values.ToList();

    public void Start()
    {
        _listener.ConnectionAccepted = (raw, remote) => HandleRaw(raw, remote, "direct");
        ApplySettings();
    }

    public void ApplySettings()
    {
        // Dinleyici
        if (Settings.Enabled && !_listener.IsListening)
        {
            try { _listener.Start(Settings.Port); } catch { }
        }
        else if (!Settings.Enabled && _listener.IsListening)
        {
            _ = _listener.StopAsync();
        }

        // Relay
        if (Settings.Enabled && Settings.UseRelay && !string.IsNullOrWhiteSpace(Settings.RelayAddress))
        {
            if (_relay is null)
            {
                _relay = new RelayHostClient(Settings.RelayAddress, HostId)
                {
                    IncomingConnection = (raw, _) => HandleRaw(raw, "relay", "relay"),
                };
                _relay.ConnectionChanged += _ => StateChanged?.Invoke();
                _relay.Start();
            }
        }
        else if (_relay is not null)
        {
            var r = _relay; _relay = null;
            _ = r.DisposeAsync();
        }
        StateChanged?.Invoke();
    }

    public string RegenerateTempPassword()
    {
        TempPassword = HostIdentity.NewTempPassword();
        StateChanged?.Invoke();
        return TempPassword;
    }

    private IReadOnlyList<HostCredential> Credentials()
    {
        var list = new List<HostCredential> { new(TempPassword, false) };
        if (!string.IsNullOrEmpty(Settings.PermanentPassword))
            list.Add(new HostCredential(Settings.PermanentPassword!, true));
        return list;
    }

    private async Task HandleRaw(Stream raw, string remote, string via)
    {
        Perms chosen = Settings.DefaultPerms;
        var opts = new HostAuthOptions
        {
            HostId = HostId,
            Salt = Crypto.RandomBytes(Wire.SaltSize),
            Iterations = Wire.DefaultPbkdf2Iterations,
            Throttle = _throttle,
            GetCredentials = Credentials,
            Authorize = async (ctx, ct) =>
            {
                if (ctx.UsedPermanentPassword || !Settings.RequireConsent)
                {
                    chosen = Settings.DefaultPerms;
                    return AuthDecision.Accept;
                }
                var reqId = Guid.NewGuid().ToString("N")[..12];
                var tcs = new TaskCompletionSource<(AuthDecision, Perms)>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending[reqId] = tcs;
                IncomingRequestRaised?.Invoke(new IncomingRequest(reqId, ctx.RemoteEndPoint, via));
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(ApprovalTimeout);
                    var (dec, perms) = await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    chosen = perms;
                    return dec;
                }
                catch (OperationCanceledException)
                {
                    // Önce kaldır: geç gelen host.respond "artık geçerli değil" hatası alsın.
                    _pending.TryRemove(reqId, out _);
                    if (tcs.TrySetCanceled()) IncomingRequestCancelled?.Invoke(reqId);
                    return AuthDecision.Reject;
                }
                finally { _pending.TryRemove(reqId, out _); }
            },
        };

        try
        {
            var channel = await SecureChannel.AcceptAsServerAsync(raw, opts, _cts.Token).ConfigureAwait(false);
            var session = new HostSession(channel, chosen, remote);
            session.Closed += (s, reason) =>
            {
                _sessions.TryRemove(s.SessionId, out _);
                SessionClosed?.Invoke(s.SessionId, reason);
                _ = s.DisposeAsync();
                StateChanged?.Invoke();
            };
            // Aktif köprü/cihaz değişimi host.state ile göstergeye gider (gizlenemez).
            session.PeripheralsChanged += _ => StateChanged?.Invoke();
            _sessions[session.SessionId] = session;
            session.Start();
            SessionStarted?.Invoke(session);
            StateChanged?.Invoke();
        }
        catch (AuthenticationFailedException) { }
        catch (Exception) { }
    }

    /// <summary>UI onay yanıtı.</summary>
    public bool RespondToRequest(string requestId, bool accept, Perms perms)
    {
        if (_pending.TryGetValue(requestId, out var tcs))
            return tcs.TrySetResult((accept ? AuthDecision.Accept : AuthDecision.Reject, perms));
        return false;
    }

    public void Kick(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var s))
        {
            _ = s.CloseAsync(CloseReasons.Kicked);
            SessionClosed?.Invoke(sessionId, "sonlandırıldı");
            StateChanged?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _listener.DisposeAsync().ConfigureAwait(false);
        if (_relay is not null) await _relay.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(_sessions.Values.Select(s => s.CloseAsync(CloseReasons.Shutdown).AsTask())).ConfigureAwait(false);
        _cts.Dispose();
    }
}
