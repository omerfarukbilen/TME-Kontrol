using System.Security.Cryptography;
using System.Text;
using Tme.Core.Cloudflare;
using Tme.Core.Net;

namespace Tme.Core.Sessions;

/// <summary>Davet durumu — UI-API.md InviteState.</summary>
/// <param name="State">idle | starting | waiting | connected | handshake | waiting-approval | active | closed | expired | cancelled | failed | missing</param>
public sealed record InviteState(
    string State,
    string? Url,               // https://…/r/<kod> (waiting ve sonrası)
    string? Code,
    DateTimeOffset? ExpiresAt, // kodun son geçerlilik anı (yalnız bağlanılmadan önce anlamlı)
    string? Error,
    string? SessionId,         // active: açılan controller oturumu
    string? RemoteAddress,     // bağlanan tarafın adresi (CF-Connecting-IP)
    bool HasPassword,          // parola girildi mi (değer asla dönmez)
    string? InstallHint,
    string? InstallUrl);

/// <summary>
/// Davet (ters bağlantı, kontrol EDEN taraf): yalnız 127.0.0.1'de bir WS rendezvous dinleyicisi + cloudflared hızlı tüneli
/// açar ve https://…/r/&lt;kod&gt; adresi üretir. Kontrol edilen taraf (TME Destek) bu adrese DIŞARI doğru bağlanır;
/// gelen akışta bu taraf yine Controller el sıkışmasını başlatır (parola + karşı tarafın onayı + izinler aynen).
/// Kod tek kullanımlıktır (ilk geçerli bağlantı tüketir), <see cref="Ttl"/> sonunda geçersizleşir; yanlış kodlu istek 404 alır,
/// çok fazla yanlış denemede davet iptal edilir. Oturum bitince (ya da iptal/başarısızlıkta) tünel ve dinleyici kapanır.
/// Aynı anda tek davet vardır.
/// </summary>
public sealed class InviteService : IAsyncDisposable
{
    private readonly ControllerManager _controllers;
    private readonly Func<CloudflaredManager> _cloudflaredFactory;
    private readonly Func<string, CancellationToken, Task<bool>> _dnsReady;
    private readonly object _gate = new();
    private Invite? _cur;
    private volatile bool _disposed;

    /// <summary>Kodun geçerlilik süresi (bağlanılmadan önce).</summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>Bu kadar yanlış kodlu istekten sonra davet iptal edilir (kaba kuvvet sınırı).</summary>
    public int MaxBadAttempts { get; set; } = 20;

    public event Action<InviteState>? Changed;

    /// <summary>Tünel adı genel DNS'te görünene dek en çok bu kadar beklenir (InviteDns).</summary>
    public static readonly TimeSpan DnsWait = TimeSpan.FromSeconds(25);

    /// <param name="cloudflaredFactory">Test için sahte süreçli yönetici; null → gerçek cloudflared.</param>
    /// <param name="dnsReady">Tünel adı çözülebilir mi bekleyicisi (test için anında true); null → DoH ile <see cref="InviteDns.WaitPublicAsync"/>.</param>
    public InviteService(ControllerManager controllers, Func<CloudflaredManager>? cloudflaredFactory = null,
        Func<string, CancellationToken, Task<bool>>? dnsReady = null)
    {
        _controllers = controllers;
        _cloudflaredFactory = cloudflaredFactory ?? (() => new CloudflaredManager());
        _dnsReady = dnsReady ?? ((host, ct) => InviteDns.WaitPublicAsync(host, DnsWait, ct));
        _controllers.SessionClosed += OnSessionClosed;
    }

    private sealed class Invite
    {
        public required WsHostListener Listener { get; init; }
        public required CloudflaredManager Cf { get; init; }
        public required string Code { get; init; }
        public readonly CancellationTokenSource Cts = new();
        public string State = "starting";
        public string? PublicUrl, Error, SessionId, Remote, Password;
        public DateTimeOffset? ExpiresAt;
        public Stream? Pending;    // kabul edilmiş, parola bekleyen akış
        public int Claimed;        // 0/1: kod tüketildi
        public int Bad;            // yanlış kodlu istek sayısı
        public bool Closed;
        public CloudflaredLocation? Missing;
    }

    /// <summary>Davet açıkken rendezvous dinleyicisinin yerel portu (testler/tanılama).</summary>
    public int? ListenerPort { get { lock (_gate) return _cur is { Closed: false } c && c.Listener.IsListening ? c.Listener.Port : null; } }

    public InviteState GetState()
    {
        lock (_gate) return Snapshot(_cur);
    }

    private static InviteState Snapshot(Invite? i)
    {
        if (i is null) return new InviteState("idle", null, null, null, null, null, null, false, null, null);
        bool hasUrl = i.PublicUrl is not null && i.State is not ("starting" or "missing");
        bool live = !i.Closed;
        return new InviteState(i.State,
            hasUrl && live ? InviteLink.Build(i.PublicUrl!, i.Code) : null,
            hasUrl && live ? i.Code : null,
            live ? i.ExpiresAt : null,
            i.Error, i.SessionId, i.Remote, i.Password is not null,
            i.State == "missing" ? i.Missing?.InstallHint ?? CloudflaredLocator.InstallHint : null,
            i.State == "missing" ? i.Missing?.InstallUrl ?? CloudflaredLocator.InstallUrl : null);
    }

    /// <summary>
    /// Yeni davet: varsa öncekini kapatır, dinleyici + cloudflared açar, adres hazır olunca "waiting" döner.
    /// cloudflared yoksa "missing" (uygulama aracı kendisi indirmez).
    /// </summary>
    /// <param name="password">İsteğe bağlı: karşı tarafın söylediği parola şimdiden girilebilir; yoksa bağlandıktan sonra <see cref="SetPasswordAsync"/>.</param>
    public async Task<InviteState> CreateAsync(string? password = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Invite? old;
        lock (_gate) old = _cur;
        if (old is not null) await CloseAsync(old, "cancelled", null).ConfigureAwait(false);

        var inv = new Invite
        {
            Listener = new WsHostListener(),
            Cf = _cloudflaredFactory(),
            Code = InviteLink.NewCode(),
            Password = string.IsNullOrEmpty(password) ? null : password,
        };
        inv.Listener.AcceptPath = p => CheckPath(inv, p);
        inv.Listener.ConnectionAccepted = (s, remote) => OnConnected(inv, s, remote);
        inv.Cf.StateChanged += (_, s) => OnCloudflared(inv, s);
        lock (_gate) _cur = inv;

        try { inv.Listener.Start(0); }
        catch (Exception ex)
        {
            await CloseAsync(inv, "failed", "Yerel bağlantı dinleyicisi açılamadı: " + ex.Message).ConfigureAwait(false);
            return GetState();
        }
        Raise(inv);

        string? url;
        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct, inv.Cts.Token);
        try { url = await inv.Cf.StartAsync(inv.Listener.Port, startCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { url = null; }

        // Adres, ad genel DNS'te çözülene dek gösterilmez: karşı taraf çok erken denerse işletim sistemi
        // "ad yok" yanıtını dakikalarca önbellekte tutar. Zaman aşımında yine gösterilir (Destek DoH'a düşer).
        if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var pub))
        {
            try { await _dnsReady(pub.Host, startCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { }
        }

        lock (_gate)
        {
            if (inv.Closed) return Snapshot(inv);
            if (url is not null)
            {
                inv.PublicUrl = url;
                inv.ExpiresAt = DateTimeOffset.UtcNow + Ttl;
                inv.State = "waiting";
            }
        }
        if (url is null)
        {
            bool missing = inv.Cf.State == CloudflaredState.Missing;
            inv.Missing = inv.Cf.Location;
            await CloseAsync(inv, missing ? "missing" : "failed",
                missing ? null : inv.Cf.LastError ?? "Tünel adresi alınamadı.").ConfigureAwait(false);
            return GetState();
        }
        _ = ExpireLaterAsync(inv);
        Raise(inv);
        return GetState();
    }

    /// <summary>Karşı tarafın söylediği parolayı verir; bağlantı gelmişse el sıkışma hemen başlar.</summary>
    public Task<InviteState> SetPasswordAsync(string password)
    {
        if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("Parola gerekli.");
        Invite? inv;
        bool start;
        lock (_gate)
        {
            inv = _cur;
            if (inv is null || inv.Closed || inv.State is not ("waiting" or "connected"))
                throw new InvalidOperationException("Parola girilecek açık bir davet yok.");
            inv.Password = password;
            start = inv.State == "connected";
        }
        if (start) _ = HandshakeAsync(inv);
        else Raise(inv);
        return Task.FromResult(GetState());
    }

    /// <summary>Daveti iptal eder: tünel + dinleyici kapanır, kod geçersizleşir; açık oturum varsa o da kapanır.</summary>
    public async Task<InviteState> CancelAsync()
    {
        Invite? inv;
        lock (_gate) inv = _cur;
        if (inv is not null) await CloseAsync(inv, "cancelled", null).ConfigureAwait(false);
        return GetState();
    }

    // ---- iç akış ----

    private bool CheckPath(Invite inv, string path)
    {
        lock (_gate)
        {
            if (inv.Closed || inv.State != "waiting" || inv.Claimed != 0) return false;
            if (inv.ExpiresAt is { } exp && DateTimeOffset.UtcNow > exp) return false;
        }
        bool ok = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(path.TrimEnd('/')), Encoding.UTF8.GetBytes(InviteLink.PathPrefix + inv.Code));
        if (!ok && Interlocked.Increment(ref inv.Bad) >= MaxBadAttempts)
            _ = CloseAsync(inv, "failed", "Çok fazla hatalı deneme; davet güvenlik için iptal edildi.");
        return ok;
    }

    private async Task OnConnected(Invite inv, Stream raw, string remote)
    {
        bool startNow;
        lock (_gate)
        {
            // Tek kullanımlık: yol süzgecini aynı anda geçen ikinci bağlantı burada düşer.
            if (inv.Closed || Interlocked.Exchange(ref inv.Claimed, 1) != 0) { _ = raw.DisposeAsync(); return; }
            inv.Remote = remote;
            inv.Pending = raw;
            inv.State = "connected";
            startNow = inv.Password is not null;
        }
        Raise(inv);
        if (startNow) await HandshakeAsync(inv).ConfigureAwait(false);
    }

    private async Task HandshakeAsync(Invite inv)
    {
        Stream? raw;
        string? pwd;
        lock (_gate)
        {
            raw = inv.Pending; pwd = inv.Password;
            if (inv.Closed || raw is null || pwd is null) return;
            inv.Pending = null;
            inv.State = "handshake";
        }
        Raise(inv);
        try
        {
            string sid = await _controllers.AttachAsync(raw, pwd, InviteLink.Build(inv.PublicUrl!, inv.Code), "invite", inv.Cts.Token,
                p =>
                {
                    if (p != HandshakeProgress.WaitingApproval) return;
                    lock (_gate) { if (!inv.Closed) inv.State = "waiting-approval"; }
                    Raise(inv);
                }).ConfigureAwait(false);
            bool gone;
            lock (_gate)
            {
                inv.Password = null; // bellekte gereğinden uzun tutma
                inv.SessionId = sid;
                gone = inv.Closed;
                if (!gone) { inv.State = "active"; inv.ExpiresAt = null; }
            }
            if (gone) { await _controllers.DisconnectAsync(sid).ConfigureAwait(false); return; }
            if (_controllers.Get(sid) is null) { await CloseAsync(inv, "closed", null).ConfigureAwait(false); return; } // arada kapandı
            Raise(inv);
        }
        catch (Exception ex)
        {
            lock (_gate) inv.Password = null;
            await CloseAsync(inv, "failed", ex is OperationCanceledException ? "Bağlantı iptal edildi." : ex.Message).ConfigureAwait(false);
        }
    }

    private void OnSessionClosed(string sessionId, string reason)
    {
        Invite? inv;
        lock (_gate) inv = _cur is { Closed: false } c && c.SessionId == sessionId ? c : null;
        if (inv is not null) _ = CloseAsync(inv, "closed", null);
    }

    private void OnCloudflared(Invite inv, CloudflaredState s)
    {
        bool raise = false;
        lock (_gate)
        {
            if (inv.Closed) return;
            // Hızlı tünel yeniden başlarsa adres değişir: henüz bağlanılmadıysa yeni adresi göster.
            if (s == CloudflaredState.Running && inv.State == "waiting" && inv.Cf.PublicUrl is { } u && u != inv.PublicUrl)
            { inv.PublicUrl = u; raise = true; }
        }
        if (s == CloudflaredState.Error && inv.PublicUrl is not null)
            _ = CloseAsync(inv, "failed", "Tünel kapandı: " + (inv.Cf.LastError ?? "cloudflared durdu."));
        else if (raise) Raise(inv);
    }

    private async Task ExpireLaterAsync(Invite inv)
    {
        try { await Task.Delay(Ttl, inv.Cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        bool expire;
        lock (_gate) expire = !inv.Closed && inv.State is "waiting" or "connected";
        if (expire) await CloseAsync(inv, "expired", "Davetin süresi doldu. Yeni bir davet oluşturun.").ConfigureAwait(false);
    }

    private async Task CloseAsync(Invite inv, string finalState, string? error)
    {
        Stream? pending;
        string? sid;
        lock (_gate)
        {
            if (inv.Closed) return;
            inv.Closed = true;
            inv.State = finalState;
            inv.Error = error;
            pending = inv.Pending; inv.Pending = null;
            inv.Password = null;
            sid = finalState == "closed" ? null : inv.SessionId;
        }
        try { inv.Cts.Cancel(); } catch { }
        if (pending is not null) { try { await pending.DisposeAsync().ConfigureAwait(false); } catch { } }
        if (sid is not null) { try { await _controllers.DisconnectAsync(sid).ConfigureAwait(false); } catch { } }
        try { await inv.Cf.StopAsync().ConfigureAwait(false); } catch { }
        inv.Cf.Dispose();
        try { await inv.Listener.StopAsync().ConfigureAwait(false); } catch { }
        Raise(inv);
    }

    private void Raise(Invite inv)
    {
        if (_disposed) return;
        InviteState st;
        lock (_gate) { if (!ReferenceEquals(_cur, inv)) return; st = Snapshot(inv); }
        try { Changed?.Invoke(st); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Invite? inv;
        lock (_gate) inv = _cur;
        if (inv is not null) await CloseAsync(inv, "cancelled", null).ConfigureAwait(false);
        _disposed = true;
        _controllers.SessionClosed -= OnSessionClosed;
    }
}
