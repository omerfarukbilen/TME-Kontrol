using System.Collections.Concurrent;
using Tme.Core.Cloudflare;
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

    /// <summary>Kalıcı Cloudflare tüneli token'ı (yalnız bellekte düz; ayarda DPAPI ile şifreli). null → hızlı tünel.</summary>
    public string? TunnelToken { get; set; }
    /// <summary>Kalıcı tünelin genel adresi (https://…); Cloudflare panelindeki yönlendirme ile eşleşmeli.</summary>
    public string? TunnelPublicUrl { get; set; }
    /// <summary>Kalıcı tünelde WS dinleyicinin sabit portu (panelde http://127.0.0.1:&lt;port&gt;). 0 → rastgele.</summary>
    public int TunnelLocalPort { get; set; } = DefaultTunnelLocalPort;

    public const int DefaultTunnelLocalPort = 47811;
}

/// <summary>Bağlantı bağlantısı (genel adres paylaşımı) durumu — UI-API.md ShareState.</summary>
public sealed record ShareState(
    string State,            // stopped | starting | running | missing | error
    string? PublicUrl,
    string? LastError,
    string? InstallHint,
    string? InstallUrl,
    bool Persistent,         // kalıcı tünel ayarlı (token kayıtlı)
    string? PersistentUrl,   // kalıcı tünelin genel adresi (token asla dönmez)
    int PersistentPort,      // kalıcı tünelde panelde tanımlanacak yerel port
    int? LocalPort);         // açıkken WS dinleyicinin yerel portu

/// <summary>Gelen bağlantı isteği (kullanıcı onayı için).</summary>
/// <param name="Via">"direct" | "relay" | "tunnel" (WebSocket + cloudflared genel adresi) | "invite" (ters bağlantı: bu taraf davete kendisi bağlandı).</param>
public sealed record IncomingRequest(string RequestId, string RemoteAddress, string Via);

/// <summary>
/// Her zaman açık host servisi: doğrudan + relay bağlantılarını dinler, kimlik doğrular,
/// kullanıcı onayı ister ve oturumları yönetir. İsteğe bağlı "bağlantı bağlantısı" (StartShareAsync):
/// yalnız 127.0.0.1'de bir WebSocket dinleyici + cloudflared ile genel https adresi; varsayılan kapalıdır,
/// açılışta asla kendiliğinden açılmaz. Bu yoldan gelen her bağlantı da parola + onaydan geçer.
/// </summary>
public sealed class HostService : IAsyncDisposable
{
    private readonly HostListener _listener = new();
    private readonly AuthThrottle _throttle = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(AuthDecision, Perms)>> _pending = new();
    private readonly ConcurrentDictionary<string, HostSession> _sessions = new();
    private RelayHostClient? _relay;
    private readonly CancellationTokenSource _cts = new();

    // ---- Bağlantı bağlantısı (WS + cloudflared) ----
    private readonly WsHostListener _wsListener = new();
    private readonly CloudflaredManager _cloudflared;
    private readonly object _shareGate = new();
    private int _shareGen;              // her Start/Stop'ta artar; eski başlatmanın sonucu yok sayılır
    private bool _shareActive;          // kullanıcı paylaşımı açtı (kapatana ya da cloudflared vazgeçene dek)
    private string? _shareError;        // dinleyici açılamadı vb. (cloudflared dışı hata)
    private volatile bool _disposed;

    public string HostId { get; } = HostIdentity.GetStableId();
    public string TempPassword { get; private set; } = HostIdentity.NewTempPassword();
    public HostSettings Settings { get; }
    public bool Listening => _listener.IsListening;
    public bool RelayConnected => _relay?.IsConnected ?? false;
    /// <summary>Kullanıcı onayı için azami bekleme; dolunca istek reddedilir.</summary>
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public event Action<IncomingRequest>? IncomingRequestRaised;
    /// <summary>Kullanıcı yanıtlamadan biten istek: (requestId, reason). reason: "timeout" (onay süresi doldu),
    /// "peer-cancelled" (controller vazgeçti / bağlantı koptu), "shutdown" (servis kapandı). UI onay penceresini kapatır.</summary>
    public event Action<string, string>? IncomingRequestCancelled;
    public event Action<HostSession>? SessionStarted;
    public event Action<string, string>? SessionClosed; // (sessionId, reason)
    public event Action? StateChanged;
    /// <summary>Paylaşım durumu değişti (UI'ya share.update).</summary>
    public event Action<ShareState>? ShareChanged;

    /// <param name="cloudflared">Test için sahte süreç başlatıcılı yönetici verilebilir; null → gerçek cloudflared.</param>
    public HostService(HostSettings? settings = null, CloudflaredManager? cloudflared = null)
    {
        Settings = settings ?? new HostSettings();
        _cloudflared = cloudflared ?? new CloudflaredManager();
        _cloudflared.StateChanged += OnCloudflaredState;
        _wsListener.ConnectionAccepted = (raw, remote) => HandleRaw(raw, remote, "tunnel");
    }

    /// <summary>Paylaşım açıkken WS dinleyicinin portu (testler/tanılama).</summary>
    public int? ShareListenerPort => _wsListener.IsListening ? _wsListener.Port : null;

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
        // Gelen bağlantılar kapatıldıysa genel adres de kapanır.
        bool shareOn;
        lock (_shareGate) shareOn = _shareActive || _wsListener.IsListening;
        if (!Settings.Enabled && shareOn) _ = StopShareAsync();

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

    // ======================================================================
    // Bağlantı bağlantısı (genel adres)
    // ======================================================================

    public ShareState GetShareState()
    {
        string state;
        string? err;
        lock (_shareGate)
        {
            var cf = _cloudflared.State;
            err = _shareError ?? (cf is CloudflaredState.Error ? _cloudflared.LastError : null);
            state = _shareError != null ? "error" : cf switch
            {
                CloudflaredState.Starting => "starting",
                CloudflaredState.Running => "running",
                CloudflaredState.Missing => "missing",
                CloudflaredState.Error => "error",
                _ => _shareActive ? "starting" : "stopped",
            };
        }
        var loc = state == "missing" ? _cloudflared.Location : null;
        bool persistent = !string.IsNullOrEmpty(Settings.TunnelToken) && !string.IsNullOrEmpty(Settings.TunnelPublicUrl);
        return new ShareState(
            state,
            state == "running" ? _cloudflared.PublicUrl : null,
            err,
            state == "missing" ? loc?.InstallHint ?? CloudflaredLocator.InstallHint : null,
            state == "missing" ? loc?.InstallUrl ?? CloudflaredLocator.InstallUrl : null,
            persistent,
            persistent ? Settings.TunnelPublicUrl : null,
            Settings.TunnelLocalPort,
            _wsListener.IsListening ? _wsListener.Port : null);
    }

    /// <summary>
    /// Genel adresi açar: yerel WS dinleyici (yalnız 127.0.0.1) + cloudflared. Kalıcı tünel ayarlıysa onu,
    /// değilse hızlı tüneli (trycloudflare.com) kullanır. cloudflared yoksa durum "missing" olur ve dinleyici kapanır;
    /// uygulama aracı kendisi indirmez.
    /// </summary>
    public async Task<ShareState> StartShareAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Settings.Enabled) throw new InvalidOperationException("Önce \"Bağlantılara açık\" seçeneğini açın.");
        int gen;
        lock (_shareGate)
        {
            if (_shareActive && _cloudflared.State is CloudflaredState.Starting or CloudflaredState.Running)
                return GetShareState();
            gen = ++_shareGen;
            _shareActive = true;
            _shareError = null;
        }

        string? token = Settings.TunnelToken, publicUrl = Settings.TunnelPublicUrl;
        bool persistent = !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(publicUrl);
        try
        {
            // Kalıcı tünelde yönlendirme panelde sabit porta tanımlıdır; hızlı tünelde boş port seçilir.
            await _wsListener.StopAsync().ConfigureAwait(false);
            _wsListener.Start(persistent ? Settings.TunnelLocalPort : 0);
        }
        catch (Exception ex)
        {
            lock (_shareGate) { if (gen == _shareGen) { _shareError = "Yerel bağlantı dinleyicisi açılamadı: " + ex.Message; _shareActive = false; } }
            RaiseShare();
            return GetShareState();
        }
        lock (_shareGate) if (gen != _shareGen) { _ = _wsListener.StopAsync(); return GetShareState(); } // arada kapatıldı
        RaiseShare();

        try
        {
            if (persistent) await _cloudflared.StartWithTokenAsync(token!, publicUrl!, ct).ConfigureAwait(false);
            else await _cloudflared.StartAsync(_wsListener.Port, ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            lock (_shareGate) { if (gen == _shareGen) _shareError = ex.Message; }
        }

        bool current;
        lock (_shareGate) current = gen == _shareGen;
        if (current && (_shareError != null || _cloudflared.State is not (CloudflaredState.Running or CloudflaredState.Starting)))
        {
            // missing / error / zaman aşımı: adres yokken yerel port boşuna açık kalmasın.
            lock (_shareGate) { if (gen == _shareGen) _shareActive = false; }
            await _wsListener.StopAsync().ConfigureAwait(false);
        }
        RaiseShare();
        return GetShareState();
    }

    /// <summary>cloudflared'ı ve WS dinleyiciyi kapatır. Tünel üzerinden açılmış oturumlar da kopar.</summary>
    public async Task<ShareState> StopShareAsync()
    {
        lock (_shareGate)
        {
            _shareGen++;
            _shareActive = false;
            _shareError = null;
        }
        await _cloudflared.StopAsync().ConfigureAwait(false);
        await _wsListener.StopAsync().ConfigureAwait(false);
        RaiseShare();
        return GetShareState();
    }

    private void OnCloudflaredState(object? sender, CloudflaredState s)
    {
        // cloudflared kendi başına vazgeçtiyse (yeniden denemeler tükendi / bulunamadı) dinleyiciyi de kapat.
        if (s is CloudflaredState.Error or CloudflaredState.Missing)
        {
            int gen;
            lock (_shareGate) { gen = _shareGen; _shareActive = false; }
            _ = Task.Run(async () =>
            {
                bool still;
                lock (_shareGate) still = gen == _shareGen && !_shareActive;
                if (still) await _wsListener.StopAsync().ConfigureAwait(false);
                RaiseShare();
            });
        }
        RaiseShare();
    }

    private void RaiseShare()
    {
        if (_disposed) return;
        try { ShareChanged?.Invoke(GetShareState()); } catch { }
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
        try { await RunHostAsync(raw, remote, via, forceConsent: false, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { }
    }

    /// <summary>
    /// Ters bağlantı (TME Destek): akışı bu bilgisayar kendisi DIŞARI doğru açtı (davet adresine), ama rol yine Host'tur:
    /// karşı taraf Controller el sıkışmasını başlatır, burada kullanıcı onayı + izin seçimi aynen işler.
    /// El sıkışmanın gizli girdisi davet kodudur (<paramref name="inviteCode"/>; iki taraf da bilir): ayrı PIN sorulmaz,
    /// geçici/kalıcı parola bu yolda kabul edilmez. Onay ayardan bağımsız HER ZAMAN sorulur.
    /// Başarılıysa açılan oturumu döner; ret/kod uyuşmazlığı/iptal durumunda istisna atar (akış kapatılmış olur).
    /// </summary>
    public Task<HostSession> AcceptOutboundAsync(Stream raw, string remote, string inviteCode, CancellationToken ct)
    {
        if (!InviteLink.IsValidCode(inviteCode)) throw new ArgumentException("Geçersiz davet kodu.", nameof(inviteCode));
        return RunHostAsync(raw, remote, "invite", forceConsent: true, ct, inviteCode);
    }

    private async Task<HostSession> RunHostAsync(Stream raw, string remote, string via, bool forceConsent, CancellationToken extra,
        string? inviteCode = null)
    {
        Perms chosen = Settings.DefaultPerms;
        var opts = new HostAuthOptions
        {
            HostId = HostId,
            Salt = Crypto.RandomBytes(Wire.SaltSize),
            Iterations = Wire.DefaultPbkdf2Iterations,
            Throttle = _throttle,
            GetCredentials = inviteCode is not null ? () => new[] { new HostCredential(inviteCode, false) } : Credentials,
            Authorize = async (ctx, ct) =>
            {
                if (!forceConsent && (ctx.UsedPermanentPassword || !Settings.RequireConsent))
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
                    // ct: servis kapanışı + karşı tarafın soketi kapandı (SecureChannel onay sırasında izler).
                    string reason = !ct.IsCancellationRequested ? "timeout"
                        : _cts.IsCancellationRequested ? "shutdown" : "peer-cancelled";
                    // Önce kaldır: geç gelen host.respond "artık geçerli değil" hatası alsın.
                    _pending.TryRemove(reqId, out _);
                    if (tcs.TrySetCanceled()) IncomingRequestCancelled?.Invoke(reqId, reason);
                    return AuthDecision.Reject;
                }
                finally { _pending.TryRemove(reqId, out _); }
            },
        };

        SecureChannel channel;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, extra);
        try { channel = await SecureChannel.AcceptAsServerAsync(raw, opts, linked.Token).ConfigureAwait(false); }
        catch (Exception)
        {
            // El sıkışma başarısız (parola/ret/kilit/karşı taraf vazgeçti): ham akışı kapat.
            try { await raw.DisposeAsync().ConfigureAwait(false); } catch { }
            throw;
        }

        {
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
            return session;
        }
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
        _disposed = true;
        _cloudflared.StateChanged -= OnCloudflaredState;
        try { await _cloudflared.StopAsync().ConfigureAwait(false); } catch { }
        _cloudflared.Dispose();
        await _wsListener.DisposeAsync().ConfigureAwait(false);
        await _listener.DisposeAsync().ConfigureAwait(false);
        if (_relay is not null) await _relay.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(_sessions.Values.Select(s => s.CloseAsync(CloseReasons.Shutdown).AsTask())).ConfigureAwait(false);
        _cts.Dispose();
    }
}
