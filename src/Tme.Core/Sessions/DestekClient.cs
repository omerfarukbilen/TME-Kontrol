using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Sessions;

/// <summary>TME Destek durumu — UI-API.md DestekState.</summary>
/// <param name="State">idle | connecting | connected (el sıkışma sürüyor) | waiting-approval | active | closed | failed</param>
public sealed record DestekState(string State, string? Address, string? Error, string? SessionId);

/// <summary>
/// Kontrol EDİLEN taraf (TME Destek): kullanıcının yapıştırdığı davet adresine DIŞARI doğru wss bağlantısı kurar
/// (bu bilgisayarda port açılmaz, cloudflared gerekmez). Akış kurulunca rol yine Host'tur: <see cref="HostService.AcceptOutboundAsync"/>
/// HER ZAMAN onay + izin seçimi uygular. PIN/parola yoktur: el sıkışmanın gizli girdisi adresteki davet kodudur
/// (kodu bilmeyen taraf, ör. çalınmış kodsuz/yanlış kodlu adres, ne bağlanabilir ne el sıkışmayı geçebilir). Bağlantıyı yalnız kullanıcı başlatır (<see cref="ConnectAsync"/>);
/// otomatik/gizli yeniden bağlanma yoktur.
/// </summary>
public sealed class DestekClient : IAsyncDisposable
{
    private readonly HostService _host;
    private readonly Func<string, CancellationToken, Task<Stream>> _dial;
    private readonly object _gate = new();
    private DestekState _state = new("idle", null, null, null);
    private CancellationTokenSource? _cts;
    private int _gen;

    public event Action<DestekState>? Changed;

    private static readonly Lazy<HttpMessageInvoker> DialHandler = new(InviteDns.CreateHandler);

    /// <param name="dial">Test için sahte taşıma; null → <see cref="WsConnector.ConnectAsync"/>.</param>
    public DestekClient(HostService host, Func<string, CancellationToken, Task<Stream>>? dial = null)
    {
        _host = host;
        // Yeni tünel adı için OS'un NXDOMAIN önbelleğine takılmamak: gerekirse DoH ile çöz (InviteDns).
        _dial = dial ?? ((url, ct) => WsConnector.ConnectAsync(url, ct, invoker: DialHandler.Value));
        _host.IncomingRequestRaised += OnIncoming;
        _host.SessionClosed += OnSessionClosed;
    }

    public DestekState State { get { lock (_gate) return _state; } }

    public const string InvalidCodeMessage = "Davet geçersiz: kod yanlış, daha önce kullanılmış ya da süresi dolmuş. Destek veren kişiden yeni bir davet isteyin.";
    public const string UnreachableMessage = "Davet adresine ulaşılamadı. İnternet bağlantınızı ve adresi kontrol edin.";
    public const string TunnelClosedMessage = "Davet adresi kapalı. Destek veren kişiden yeni bir davet isteyin.";

    /// <summary>
    /// Davet adresine bağlanır. Akış kurulunca "connected" döner; el sıkışma hemen başlar ve onay penceresi gelir,
    /// sonrası <see cref="Changed"/> ile bildirilir. Geçersiz adres → FormatException.
    /// </summary>
    public async Task<DestekState> ConnectAsync(string link, CancellationToken ct = default)
    {
        if (!InviteLink.TryParse(link, out var wsUrl, out var host, out var code)) throw new FormatException(InviteLink.InvalidMessage);
        CancellationTokenSource cts;
        int gen;
        lock (_gate)
        {
            if (_state.State is "connecting" or "connected" or "waiting-approval" or "active")
                throw new InvalidOperationException("Zaten bir bağlantı var. Önce \"Bağlantıyı kes\".");
            _cts?.Dispose();
            _cts = cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            gen = ++_gen;
        }
        Set(gen, new DestekState("connecting", host, null, null));

        Stream raw;
        try { raw = await _dial(wsUrl, cts.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            string msg = cts.IsCancellationRequested ? "Bağlantı iptal edildi." : DescribeDialError(ex);
            Set(gen, new DestekState(cts.IsCancellationRequested ? "closed" : "failed", host, msg, null));
            return State;
        }
        if (!Set(gen, new DestekState("connected", host, null, null)))
        {
            await raw.DisposeAsync().ConfigureAwait(false); // arada kesildi
            return State;
        }
        _ = RunAsync(gen, raw, host, code, cts.Token);
        return State;
    }

    private async Task RunAsync(int gen, Stream raw, string host, string code, CancellationToken ct)
    {
        try
        {
            var session = await _host.AcceptOutboundAsync(raw, host, code, ct).ConfigureAwait(false);
            if (!Set(gen, new DestekState("active", host, null, session.SessionId)))
                _host.Kick(session.SessionId); // arada kesildi
        }
        catch (Exception ex)
        {
            string msg = ct.IsCancellationRequested ? "Bağlantı kesildi."
                : ex is AuthenticationFailedException af ? DescribeAuth(af.Reason)
                : "Bağlantı kurulamadı: karşı taraf bağlantıyı kapattı.";
            Set(gen, new DestekState(ct.IsCancellationRequested ? "closed" : "failed", host, msg, null));
        }
    }

    private static string DescribeAuth(AuthFailReason r) => r switch
    {
        AuthFailReason.BadPassword => "Davet kodu doğrulanamadı. Destek veren kişiden yeni bir davet isteyin.",
        AuthFailReason.Rejected => "Bağlantıyı reddettiniz.",
        AuthFailReason.Locked => "Çok fazla hatalı deneme; bir süre sonra tekrar deneyin.",
        _ => "Bağlantı kurulamadı.",
    };

    private static string DescribeDialError(Exception ex)
    {
        if (ex is FormatException) return InviteLink.InvalidMessage;
        string detail = (ex.InnerException?.Message ?? "") + " " + ex.Message;
        if (System.Text.RegularExpressions.Regex.IsMatch(detail, @"'(404|410|403)'")) return InvalidCodeMessage;
        if (System.Text.RegularExpressions.Regex.IsMatch(detail, @"'(4\d\d|5\d\d)'")) return TunnelClosedMessage;
        return UnreachableMessage;
    }

    private void OnIncoming(IncomingRequest r)
    {
        lock (_gate)
        {
            if (_state.State != "connected") return;
            _state = _state with { State = "waiting-approval" };
        }
        Raise();
    }

    private void OnSessionClosed(string sessionId, string reason)
    {
        lock (_gate)
        {
            if (_state.State != "active" || _state.SessionId != sessionId) return;
            _state = new DestekState("closed", _state.Address, null, null);
            _cts?.Cancel();
        }
        Raise();
    }

    /// <summary>Bağlantıyı keser (her aşamada): bekleyen el sıkışma/onay iptal, açık oturum sonlandırılır.</summary>
    public DestekState Disconnect()
    {
        string? sid;
        bool changed;
        lock (_gate)
        {
            sid = _state.State == "active" ? _state.SessionId : null;
            changed = _state.State is "connecting" or "connected" or "waiting-approval" or "active";
            _cts?.Cancel();
            _gen++;
            if (changed) _state = new DestekState("closed", _state.Address, null, null);
        }
        if (sid is not null) _host.Kick(sid);
        if (changed) Raise();
        return State;
    }

    private bool Set(int gen, DestekState st)
    {
        lock (_gate)
        {
            if (gen != _gen) return false;
            _state = st;
        }
        Raise();
        return true;
    }

    private void Raise()
    {
        DestekState st;
        lock (_gate) st = _state;
        try { Changed?.Invoke(st); } catch { }
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        _host.IncomingRequestRaised -= OnIncoming;
        _host.SessionClosed -= OnSessionClosed;
        lock (_gate) { _cts?.Dispose(); _cts = null; }
        return ValueTask.CompletedTask;
    }
}
