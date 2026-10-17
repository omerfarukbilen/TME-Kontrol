using System.Collections.Concurrent;
using System.Text.Json;
using Tme.Core.Devices;
using Tme.Core.Ether;
using Tme.Core.Net;
using Tme.Core.Screen;

namespace Tme.Core.Sessions;

/// <summary>Controller tarafı: bağlantı kurar ve birden çok ControllerSession'ı yönetir.</summary>
public sealed class ControllerManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Entry> _sessions = new();

    public string DisplayName { get; set; } = Environment.MachineName;
    public string RelayAddress { get; set; } = "";
    /// <summary>El sıkışma + karşı taraf onayı için azami süre; host onay beklemesinden (60 sn) uzun olmalı.</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(75);

    public event Action<object>? SessionState;   // UI'ya session.state
    public event Action<string, string>? SessionClosed; // sessionId, reason
    public event Action<JsonElement>? InventoryReceived; // host envanteri (control olayı)
    public event Action<EtherState>? EtherUpdated;       // UI'ya ether.update
    public event Action<DeviceState>? DevicesUpdated;    // UI'ya device.update

    public sealed class Entry
    {
        public required ControllerSession Session { get; init; }
        public string Target = "";
        public string RemoteName = "";
        public string? Os;
        public string State = "connecting";
        public string Via = "direct";
        public string? Error;
        public Perms Perms = Perms.ViewOnly;
        public List<MonitorInfo> Monitors = new();
        public int MonitorIndex;
        /// <summary>Host'un son "video" control mesajı (codec/kodlayıcı). Ekran soketi sonradan açılınca
        /// bu mesaj kaçmış olur; /view bağlanınca yeniden iletilir.</summary>
        public JsonElement? Video;
    }

    private sealed record Attempt(string Target, CancellationTokenSource Cts);
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new();

    /// <summary>Uzak ad/OS (welcome) geldi: bağlantı geçmişi bu adla güncellenir.</summary>
    public event Action<Entry>? RemoteIdentified;

    /// <summary>
    /// Süren bağlanma denemesini iptal eder (arayüzde "Vazgeç"). connectId verilmişse yalnız o deneme,
    /// yoksa hedefe giden tüm denemeler. İptal edilen deneme sayısını döner.
    /// </summary>
    public int CancelConnect(string? connectId, string? target)
    {
        int n = 0;
        foreach (var (id, a) in _attempts)
        {
            bool match = !string.IsNullOrEmpty(connectId) ? id == connectId
                : !string.IsNullOrEmpty(target) && string.Equals(a.Target, target, StringComparison.OrdinalIgnoreCase);
            if (!match) continue;
            try { a.Cts.Cancel(); n++; } catch (ObjectDisposedException) { }
        }
        return n;
    }

    public IEnumerable<Entry> Sessions => _sessions.Values;
    public Entry? Get(string id) => _sessions.TryGetValue(id, out var e) ? e : null;

    /// <summary>sessionId verilmişse o oturum; verilmemişse tek açık oturum (birden çoksa null).</summary>
    public Entry? Resolve(string? id)
    {
        if (!string.IsNullOrEmpty(id)) return Get(id);
        var all = _sessions.Values.ToList();
        return all.Count == 1 ? all[0] : null;
    }

    public const string CancelledMessage = "Bağlantı denemesi iptal edildi.";

    /// <param name="connectId">Arayüzün deneme kimliği; <see cref="CancelConnect"/> ile iptal için. null ise üretilir.</param>
    public async Task<string> ConnectAsync(string target, string password, string mode, CancellationToken ct, string? connectId = null)
    {
        if (string.IsNullOrEmpty(connectId)) connectId = Guid.NewGuid().ToString("N")[..12];
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = new Attempt(target, cancelCts);
        if (!_attempts.TryAdd(connectId, attempt)) throw new InvalidOperationException("Bu bağlantı denemesi zaten sürüyor.");
        try { return await ConnectCoreAsync(target, password, mode, ct, cancelCts.Token).ConfigureAwait(false); }
        finally { _attempts.TryRemove(new KeyValuePair<string, Attempt>(connectId, attempt)); }
    }

    /// <param name="ct">Uygulama kapanışı.</param>
    /// <param name="cancel">ct + kullanıcı iptali (Vazgeç).</param>
    private async Task<string> ConnectCoreAsync(string target, string password, string mode, CancellationToken ct, CancellationToken cancel)
    {
        string digits = new(target.Where(char.IsDigit).ToArray());
        bool useTunnel = mode == "tunnel" || IsTunnelTarget(target);
        bool useRelay = !useTunnel && (mode == "relay" || (mode == "auto" && digits.Length == 9 && !target.Contains('.')));
        bool UserCancelled() => cancel.IsCancellationRequested && !ct.IsCancellationRequested;

        // Geçici sessionId (el sıkışma ilerlemesi için)
        string tempId = Guid.NewGuid().ToString("N")[..12];
        string via = useTunnel ? "tunnel" : useRelay ? "relay" : "direct";
        if (useTunnel) EmitState(tempId, target, via, "connecting", null, null);

        Stream raw;
        try
        {
            if (useTunnel)
            {
                raw = await ConnectTunnelAsync(target, cancel).ConfigureAwait(false);
            }
            else if (useRelay)
            {
                if (string.IsNullOrWhiteSpace(RelayAddress)) throw new InvalidOperationException("Relay adresi ayarlı değil.");
                raw = await RelayConnector.ConnectAsync(RelayAddress, digits, cancel).ConfigureAwait(false);
            }
            else
            {
                raw = await DirectConnector.ConnectAsync(target, cancel).ConfigureAwait(false);
            }
        }
        catch (Exception) when (UserCancelled())
        {
            EmitState(tempId, target, via, "failed", CancelledMessage, null);
            throw new OperationCanceledException(CancelledMessage);
        }
        catch (Exception ex) when (useTunnel && !ct.IsCancellationRequested)
        {
            EmitState(tempId, target, via, "failed", ex.Message, null);
            throw;
        }

        return await HandshakeAndOpenAsync(raw, password, target, via, tempId, null, ct, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Ters bağlantı (davet): akışı karşı taraf (kontrol edilen) DIŞARI doğru çevirmiştir ama roller değişmez —
    /// bu taraf yine Controller el sıkışmasını başlatır; karşı taraf Host'tur (parola + onay + izin onda).
    /// </summary>
    /// <param name="progress">İsteğe bağlı: el sıkışma ilerlemesi (ör. onay bekleniyor).</param>
    public Task<string> AttachAsync(Stream raw, string password, string target, string via,
        CancellationToken ct, Action<HandshakeProgress>? progress = null)
    {
        string tempId = Guid.NewGuid().ToString("N")[..12];
        return HandshakeAndOpenAsync(raw, password, target, via, tempId, progress, ct, ct);
    }

    private async Task<string> HandshakeAndOpenAsync(Stream raw, string password, string target, string via, string tempId,
        Action<HandshakeProgress>? progress, CancellationToken ct, CancellationToken cancel)
    {
        bool UserCancelled() => cancel.IsCancellationRequested && !ct.IsCancellationRequested;
        EmitState(tempId, target, via, "handshake", null, null);

        SecureChannel channel;
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        handshakeCts.CancelAfter(HandshakeTimeout);
        try
        {
            channel = await SecureChannel.ConnectAsClientAsync(raw, password,
                p =>
                {
                    if (p == HandshakeProgress.WaitingApproval)
                        EmitState(tempId, target, via, "waiting-approval", null, null);
                    progress?.Invoke(p);
                }, handshakeCts.Token).ConfigureAwait(false);
        }
        catch (Exception) when (UserCancelled())
        {
            // Soketi kapat: host tarafı el sıkışmayı yarıda bırakılmış görür.
            await raw.DisposeAsync().ConfigureAwait(false);
            EmitState(tempId, target, via, "failed", CancelledMessage, null);
            throw new OperationCanceledException(CancelledMessage);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await raw.DisposeAsync().ConfigureAwait(false);
            const string msg = "Karşı taraf yanıt vermedi (zaman aşımı).";
            EmitState(tempId, target, via, "failed", msg, null);
            throw new TimeoutException(msg);
        }
        catch (Exception ex)
        {
            await raw.DisposeAsync().ConfigureAwait(false);
            EmitState(tempId, target, via, "failed", ex.Message, null);
            throw;
        }

        if (UserCancelled())
        {
            // Onay tam iptal anında geldi: oturumu açmadan kapat.
            await channel.DisposeAsync().ConfigureAwait(false);
            EmitState(tempId, target, via, "failed", CancelledMessage, null);
            throw new OperationCanceledException(CancelledMessage);
        }

        var session = new ControllerSession(channel, via);
        var entry = new Entry { Session = session, Target = target, Via = via, State = "connected" };
        _sessions[session.SessionId] = entry;

        session.ControlReceived += el => OnControl(entry, el);
        session.Peripherals.EtherUpdated += st => EtherUpdated?.Invoke(st);
        session.Peripherals.DevicesUpdated += st => DevicesUpdated?.Invoke(st);
        session.Closed += reason =>
        {
            entry.State = "closed";
            // DisconnectAsync önce kaldırıp kendi olayını yayar (ve oturumu kendisi kapatır); ikinci kez bildirme.
            if (_sessions.TryRemove(session.SessionId, out _))
            {
                // Karşı taraf kapattı / bağlantı koptu: oturumu yine de kapat ki çevre birimleri (sanal COM uçları,
                // USB, Ethernet köprüsü, tüneller) bırakılsın. Alım döngüsünü bekletmemek için arka planda.
                _ = Task.Run(async () => { try { await session.DisposeAsync().ConfigureAwait(false); } catch { } });
                SessionClosed?.Invoke(session.SessionId, reason);
            }
        };
        session.Start(DisplayName, ControllerSession.DefaultCodecs);

        // tempId kapandı; gerçek session.state yayınla
        EmitEntry(entry, session.SessionId);
        return session.SessionId;
    }

    // ---- Tünel (bağlantı bağlantısı) hedefleri ----

    /// <summary>Hedef bir genel bağlantı adresi mi: http(s)://, ws(s):// ya da *.trycloudflare.com.</summary>
    public static bool IsTunnelTarget(string target)
    {
        var t = (target ?? "").Trim();
        if (t.Length == 0) return false;
        foreach (var scheme in new[] { "http://", "https://", "ws://", "wss://" })
            if (t.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return true;
        string host = t.Split('/', 2)[0].Split(':')[0];
        return host.EndsWith(".trycloudflare.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Bağlantı adresini WebSocket adresine çevirir: https→wss, http→ws; şemasız ad → wss.</summary>
    public static string ToWebSocketUrl(string target)
    {
        var t = target.Trim();
        if (t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) t = "wss://" + t[8..];
        // nosemgrep: javascript.lang.security.detect-insecure-websocket.detect-insecure-websocket -- http:// yalnız yerel/test adresinde gelir (127.0.0.1 dinleyici); genel tünel adresleri https→wss
        else if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) t = "ws://" + t[7..];
        else if (!WsConnector.IsWsUrl(t)) t = "wss://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || uri.Host.Contains(' '))
            throw new FormatException("Bağlantı adresi geçersiz. Örnek: https://ornek-ad.trycloudflare.com");
        return uri.ToString();
    }

    public const string TunnelUnreachableMessage = "Bağlantı adresine ulaşılamadı. Adresi kontrol edin; tünel kapalı olabilir.";
    public const string TunnelClosedMessage = "Tünel kapalı olabilir: adres yanıt verdi ama karşı bilgisayara ulaşılamadı. Karşı taraftan bağlantı bağlantısını yeniden oluşturmasını isteyin.";

    private static async Task<Stream> ConnectTunnelAsync(string target, CancellationToken ct)
    {
        string url = ToWebSocketUrl(target);
        try { return await WsConnector.ConnectAsync(url, ct).ConfigureAwait(false); }
        catch (IOException ex) when (!ct.IsCancellationRequested)
        {
            // Cloudflare tünel yokken 530/502/404 döner (WebSocket yükseltmesi olmaz); DNS/ağ hatası ise hiç ulaşılamaz.
            string detail = (ex.InnerException?.Message ?? "") + " " + ex.Message;
            bool answered = System.Text.RegularExpressions.Regex.IsMatch(detail, @"'(4\d\d|5\d\d)'");
            throw new IOException(answered ? TunnelClosedMessage : TunnelUnreachableMessage, ex);
        }
    }

    private void OnControl(Entry entry, JsonElement el)
    {
        if (!el.TryGetProperty("type", out var t)) return;
        switch (t.GetString())
        {
            case "welcome":
                entry.RemoteName = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                entry.Os = el.TryGetProperty("os", out var o) ? o.GetString() : null;
                if (el.TryGetProperty("permissions", out var pe)) entry.Perms = pe.Deserialize<Perms>() ?? Perms.ViewOnly;
                if (el.TryGetProperty("monitors", out var m)) entry.Monitors = m.Deserialize<List<MonitorInfo>>() ?? new();
                if (el.TryGetProperty("monitorIndex", out var mi)) entry.MonitorIndex = mi.GetInt32();
                EmitEntry(entry, EntryId(entry));
                RemoteIdentified?.Invoke(entry);
                break;
            case "video":
                entry.Video = el.Clone();
                break;
            case "permissions":
                if (el.TryGetProperty("permissions", out var pp)) entry.Perms = pp.Deserialize<Perms>() ?? entry.Perms;
                EmitEntry(entry, EntryId(entry));
                break;
            case "monitors":
                if (el.TryGetProperty("monitors", out var m2)) entry.Monitors = m2.Deserialize<List<MonitorInfo>>() ?? new();
                EmitEntry(entry, EntryId(entry));
                break;
            case "inventory":
                if (el.TryGetProperty("data", out var inv)) InventoryReceived?.Invoke(inv.Clone());
                break;
        }
    }

    private string EntryId(Entry entry) => _sessions.FirstOrDefault(kv => kv.Value == entry).Key ?? "";

    private void EmitEntry(Entry e, string id) => SessionState?.Invoke(new
    {
        sessionId = id, target = e.Target, remoteName = e.RemoteName, os = e.Os,
        state = e.State, via = e.Via, error = e.Error, perms = e.Perms,
        monitors = e.Monitors, monitorIndex = e.MonitorIndex,
    });

    private void EmitState(string id, string target, string via, string state, string? error, string? _)
        => SessionState?.Invoke(new { sessionId = id, target, via, state, error });

    public async Task DisconnectAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var e))
        {
            await e.Session.DisposeAsync().ConfigureAwait(false);
            SessionClosed?.Invoke(sessionId, CloseReasons.Describe(null, null));
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Uygulama kapanışı sınırlı süre bekler: oturumlar sırayla değil birlikte kapanır (sanal COM uçları vb. bırakılır).
        var all = _sessions.Values.ToList();
        _sessions.Clear();
        await Task.WhenAll(all.Select(async e =>
        {
            try { await e.Session.DisposeAsync().ConfigureAwait(false); } catch { }
        })).ConfigureAwait(false);
    }
}
