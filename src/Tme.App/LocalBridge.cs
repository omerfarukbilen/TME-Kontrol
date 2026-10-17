using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tme.Core.Net;
using Tme.Core.Sessions;
using Tme.Core.Tunnels;

namespace Tme.App;

/// <summary>
/// Arayüz ↔ backend yerel köprüsü. 127.0.0.1 üzerinde statik dosya + WebSocket sunar. docs/UI-API.md.
/// </summary>
public sealed class LocalBridge : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpListener _http = new();
    private readonly string _wwwroot;
    private readonly ConcurrentDictionary<Guid, UiClient> _clients = new();

    /// <summary>Kontrol soketi + gönderim kilidi: WebSocket aynı anda tek SendAsync kabul eder
    /// (komut yanıtları ve yayınlar farklı görevlerden gelir).</summary>
    private sealed class UiClient(WebSocket ws)
    {
        public WebSocket Ws { get; } = ws;
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public async Task SendAsync(byte[] bytes)
        {
            await _sendLock.WaitAsync().ConfigureAwait(false);
            try { await Ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }
    }
    private readonly CancellationTokenSource _cts = new();

    private readonly AppConfig _config;
    private readonly HostService _host;
    private readonly ControllerManager _controllers;
    private readonly LanDiscovery _discovery = new();
    private readonly PeripheralCommands _peripherals;
    private readonly InviteService? _invite;
    private readonly DestekClient? _destek;

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public int Port { get; private set; }
    /// <summary>TME Destek modu: sade arayüz, yalnız davete dışarı bağlanma + onay; dinleyici/keşif/controller komutu yok.</summary>
    public bool DestekMode => _destek is not null;
    public string Url => $"http://127.0.0.1:{Port}/index.html?token={Token}" + (DestekMode ? "&mode=destek" : "");

    /// <summary>Destek modunda kabul edilen tek komutlar (kontrol edilen tarafın arayüzü).</summary>
    private static readonly HashSet<string> DestekCommands = new()
    {
        "app.info", "host.getState", "host.respond", "host.kick", "destek.connect", "destek.disconnect", "destek.getState",
    };

    /// <param name="invite">Kontrol eden taraf: davet (ters bağlantı) servisi.</param>
    /// <param name="destek">Verilirse TME Destek modu (bkz. <see cref="DestekMode"/>).</param>
    public LocalBridge(string wwwroot, AppConfig config, HostService host, ControllerManager controllers,
        InviteService? invite = null, DestekClient? destek = null)
    {
        _wwwroot = wwwroot;
        _config = config;
        _host = host;
        _controllers = controllers;
        _invite = invite;
        _destek = destek;
        _peripherals = new PeripheralCommands(id => _controllers.Resolve(id)?.Session.Peripherals);
    }

    public void Start()
    {
        Port = FindFreePort();
        _http.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _http.Start();
        _ = AcceptLoop();

        _host.IncomingRequestRaised += req => Broadcast(new { @event = "host.incoming", data = new { requestId = req.RequestId, remoteName = req.RemoteAddress, remoteAddress = req.RemoteAddress, via = req.Via, permissions = _host.Settings.DefaultPerms } });
        _host.IncomingRequestCancelled += (rid, reason) => Broadcast(new { @event = "host.incoming.cancelled", data = new { requestId = rid, reason } });
        _host.StateChanged += () => Broadcast(new { @event = "host.state", data = BuildHostState() });
        _host.SessionStarted += _ => Broadcast(new { @event = "host.state", data = BuildHostState() });
        _host.SessionClosed += (_, _) => Broadcast(new { @event = "host.state", data = BuildHostState() });
        _host.ShareChanged += st => Broadcast(new { @event = "share.update", data = st });

        _controllers.SessionState += s => Broadcast(new { @event = "session.state", data = s });
        _controllers.SessionClosed += (id, reason) => Broadcast(new { @event = "session.closed", data = new { sessionId = id, reason } });
        _controllers.InventoryReceived += data => Broadcast(new { @event = "inventory", data });
        _controllers.EtherUpdated += st => Broadcast(new { @event = "ether.update", data = st });
        _controllers.DevicesUpdated += st => Broadcast(new { @event = "device.update", data = st });
        _controllers.RemoteIdentified += e =>
        {
            lock (_config) { if (ConnectionHistory.SetName(_config.History, e.Target, e.RemoteName)) _config.Save(); }
        };

        if (_invite is not null) _invite.Changed += st => Broadcast(new { @event = "invite.update", data = st });
        if (_destek is not null)
        {
            // Destek: ağda görünmez, keşif dinlemez; yalnız kullanıcının başlattığı dış bağlantı.
            _destek.Changed += st => Broadcast(new { @event = "destek.update", data = st });
            return;
        }

        _discovery.AnnounceId = _host.HostId;
        _discovery.AnnounceName = _config.DisplayName;
        _discovery.AnnouncePort = _config.HostPort;
        _discovery.Announce = _config.HostEnabled && _config.AllowLanDiscovery;
        _discovery.PeersChanged += peers => Broadcast(new { @event = "discovery.update", data = peers });
        _discovery.Start();
    }

    private static int FindFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _http.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = HandleContext(ctx);
        }
    }

    private async Task HandleContext(HttpListenerContext ctx)
    {
        try
        {
            string path = ctx.Request.Url!.AbsolutePath;
            string token = ctx.Request.QueryString["token"] ?? "";
            if (ctx.Request.IsWebSocketRequest)
            {
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token), Encoding.ASCII.GetBytes(Token)))
                { ctx.Response.StatusCode = 403; ctx.Response.Close(); return; }
                var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                if (path == "/view") await HandleViewSocket(wsCtx.WebSocket, ctx.Request.QueryString["session"] ?? "").ConfigureAwait(false);
                else await HandleControlSocket(wsCtx.WebSocket).ConfigureAwait(false);
            }
            else
            {
                await ServeStatic(ctx, path).ConfigureAwait(false);
            }
        }
        catch { try { ctx.Response.Abort(); } catch { } }
    }

    // ---- Statik dosyalar ----
    private async Task ServeStatic(HttpListenerContext ctx, string path)
    {
        if (path is "/" or "") path = "/index.html";
        string full = Path.GetFullPath(Path.Combine(_wwwroot, path.TrimStart('/')));
        if (!full.StartsWith(Path.GetFullPath(_wwwroot)) || !File.Exists(full))
        {
            ctx.Response.StatusCode = 404; ctx.Response.Close(); return;
        }
        ctx.Response.ContentType = ContentType(full);
        var bytes = await File.ReadAllBytesAsync(full).ConfigureAwait(false);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    private static string ContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".json" => "application/json",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    // ---- Kontrol WebSocket'i ----
    private async Task HandleControlSocket(WebSocket ws)
    {
        var id = Guid.NewGuid();
        var client = new UiClient(ws);
        _clients[id] = client;
        try
        {
            await SendJson(client, new { @event = "host.state", data = BuildHostState() }).ConfigureAwait(false);
            if (_destek is not null) await SendJson(client, new { @event = "destek.update", data = _destek.State }).ConfigureAwait(false);
            else await SendJson(client, new { @event = "share.update", data = _host.GetShareState() }).ConfigureAwait(false);
            if (_invite is not null) await SendJson(client, new { @event = "invite.update", data = _invite.GetState() }).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            var sb = new StringBuilder();
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage) continue;
                var text = sb.ToString(); sb.Clear();
                // Beklenmez: client.connect onay beklerken aynı soketten gelen host.respond
                // (kendi kimliğine bağlanma) işlenebilmeli; yanıtlar id ile eşleşir.
                _ = DispatchCommand(client, text);
            }
        }
        catch { }
        finally { _clients.TryRemove(id, out _); try { ws.Dispose(); } catch { } }
    }

    private async Task DispatchCommand(UiClient client, string text)
    {
        JsonElement root;
        try { root = JsonSerializer.Deserialize<JsonElement>(text); } catch { return; }
        int reqId = root.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
        string cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "";
        var args = root.TryGetProperty("args", out var a) ? a : default;
        try
        {
            var result = await RunCommand(cmd, args).ConfigureAwait(false);
            await SendJson(client, new { id = reqId, ok = true, result }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { await SendJson(client, new { id = reqId, ok = false, error = ex.Message }).ConfigureAwait(false); }
            catch { } // soket kapanmış olabilir
        }
    }

    private async Task<object?> RunCommand(string cmd, JsonElement args)
    {
        if (_destek is not null && !DestekCommands.Contains(cmd))
            throw new InvalidOperationException($"Bu komut TME Destek'te kullanılamaz: {cmd}");
        switch (cmd)
        {
            case "invite.create":
            {
                var inv = _invite ?? throw new InvalidOperationException("Davet bu uygulamada kullanılamaz.");
                string? pwd = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("password", out var ip) && ip.ValueKind == JsonValueKind.String ? ip.GetString() : null;
                _controllers.DisplayName = _config.DisplayName;
                // cloudflared adresi saniyeler sürebilir: kısa bekle, sonrası invite.update ile gelir.
                var task = inv.CreateAsync(pwd, _cts.Token);
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (await Task.WhenAny(task, Task.Delay(ShareStartWait)).ConfigureAwait(false) == task) return await task.ConfigureAwait(false);
                return inv.GetState();
            }
            case "invite.setPassword":
                return await (_invite ?? throw new InvalidOperationException("Davet bu uygulamada kullanılamaz."))
                    .SetPasswordAsync(args.GetProperty("password").GetString() ?? "").ConfigureAwait(false);
            case "invite.cancel":
                return await (_invite ?? throw new InvalidOperationException("Davet bu uygulamada kullanılamaz.")).CancelAsync().ConfigureAwait(false);
            case "invite.getState":
                return (_invite ?? throw new InvalidOperationException("Davet bu uygulamada kullanılamaz.")).GetState();
            case "destek.connect":
            {
                var d = _destek ?? throw new InvalidOperationException("Yalnız TME Destek'te kullanılır.");
                try { return await d.ConnectAsync(args.GetProperty("url").GetString() ?? "", _cts.Token).ConfigureAwait(false); }
                catch (FormatException ex) { throw new InvalidOperationException(ex.Message); }
            }
            case "destek.disconnect":
                return (_destek ?? throw new InvalidOperationException("Yalnız TME Destek'te kullanılır.")).Disconnect();
            case "destek.getState":
                return (_destek ?? throw new InvalidOperationException("Yalnız TME Destek'te kullanılır.")).State;
            case "app.info":
                return new { version = "1.0", machineName = Environment.MachineName, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, mode = DestekMode ? "destek" : "kontrol" };
            case "host.getState":
                return BuildHostState();
            case "host.newPassword":
                _host.RegenerateTempPassword();
                return BuildHostState();
            case "host.setSettings":
                ApplyHostSettings(args);
                return BuildHostState();
            case "host.respond":
            {
                string rid = args.GetProperty("requestId").GetString()!;
                bool accept = args.GetProperty("accept").GetBoolean();
                var perms = args.TryGetProperty("permissions", out var pe) ? pe.Deserialize<Perms>()! : _host.Settings.DefaultPerms;
                bool took = _host.RespondToRequest(rid, accept, perms);
                if (!took) throw new InvalidOperationException("Bu bağlantı isteği artık geçerli değil (süresi doldu ya da vazgeçildi).");
                return new { };
            }
            case "host.kick":
                _host.Kick(args.GetProperty("sessionId").GetString()!);
                return new { };
            case "share.getState":
                return _host.GetShareState();
            case "share.start":
                return await StartShareAsync().ConfigureAwait(false);
            case "share.stop":
                return await _host.StopShareAsync().ConfigureAwait(false);
            case "share.setPersistent":
                return await SetPersistentTunnelAsync(args).ConfigureAwait(false);
            case "share.clearPersistent":
            {
                lock (_config)
                {
                    _config.SetTunnelToken(null);
                    _config.TunnelPublicUrl = null;
                    _config.Save();
                }
                _host.Settings.TunnelToken = null;
                _host.Settings.TunnelPublicUrl = null;
                return await RestartShareIfActiveAsync().ConfigureAwait(false);
            }
            case "client.connect":
            {
                string target = args.GetProperty("target").GetString()!;
                string password = args.GetProperty("password").GetString()!;
                string mode = args.TryGetProperty("mode", out var m) ? m.GetString() ?? "auto" : "auto";
                _controllers.RelayAddress = _config.RelayAddress;
                _controllers.DisplayName = _config.DisplayName;
                string? connectId = args.TryGetProperty("connectId", out var ci) && ci.ValueKind == JsonValueKind.String ? ci.GetString() : null;
                string sid = await _controllers.ConnectAsync(target, password, mode, _cts.Token, connectId).ConfigureAwait(false);
                var connected = _controllers.Get(sid);
                if (connected is not null)
                    lock (_config)
                    {
                        // Yalnız hedef/ad/zaman/yol; parola asla yazılmaz.
                        ConnectionHistory.Record(_config.History, target, connected.RemoteName, connected.Via, DateTimeOffset.Now);
                        _config.Save();
                    }
                return new { sessionId = sid };
            }
            case "client.cancel":
            {
                string? connectId = args.TryGetProperty("connectId", out var ci) && ci.ValueKind == JsonValueKind.String ? ci.GetString() : null;
                string? target = args.TryGetProperty("target", out var tg) && tg.ValueKind == JsonValueKind.String ? tg.GetString() : null;
                if (string.IsNullOrEmpty(connectId) && string.IsNullOrEmpty(target)) throw new InvalidOperationException("connectId ya da target gerekli.");
                return new { cancelled = _controllers.CancelConnect(connectId, target) };
            }
            case "history.list":
                lock (_config) return _config.History.Select(h => new { target = h.Target, name = h.Name, lastConnected = h.LastConnected, via = h.Via }).ToList();
            case "history.remove":
                lock (_config)
                {
                    if (ConnectionHistory.Remove(_config.History, args.GetProperty("target").GetString() ?? "")) _config.Save();
                    return new { };
                }
            case "client.disconnect":
                await _controllers.DisconnectAsync(args.GetProperty("sessionId").GetString()!).ConfigureAwait(false);
                return new { };
            case "client.selectMonitor":
                await Session(args).Session.SelectMonitor(args.GetProperty("index").GetInt32()).ConfigureAwait(false);
                return new { };
            case "client.quality":
                await Session(args).Session.SetQuality(args.GetProperty("jpeg").GetInt32(), args.GetProperty("maxFps").GetInt32(), args.GetProperty("scale").GetDouble(),
                    args.TryGetProperty("maxKbps", out var mk) && mk.ValueKind == JsonValueKind.Number ? mk.GetInt32() : null).ConfigureAwait(false);
                return new { };
            case "client.sendText":
                await Session(args).Session.SendText(args.GetProperty("text").GetString()!).ConfigureAwait(false);
                return new { };
            case "client.cad":
                await Session(args).Session.SendCad().ConfigureAwait(false);
                return new { };
            case "client.clipboard":
                await Session(args).Session.SendClipboard(args.GetProperty("text").GetString()!).ConfigureAwait(false);
                return new { };
            case "remote.inventory":
                await Session(args).Session.RequestInventory().ConfigureAwait(false);
                return new { }; // envanter control olayı olarak gelir
            case "tunnel.list":
                return Session(args).Session.Tunnels.List();
            case "tunnel.create":
            {
                var entry = Session(args);
                var spec = args.Deserialize<TunnelSpec>()!;
                var info = entry.Session.Tunnels.Create(spec);
                return info;
            }
            case "tunnel.remove":
            {
                var entry = Session(args);
                entry.Session.Tunnels.Remove(args.GetProperty("tunnelId").GetString()!);
                return new { };
            }
            case "discovery.list":
                return _discovery.Peers;
            case "settings.get":
                return new { relayAddress = _config.RelayAddress, theme = _config.Theme, displayName = _config.DisplayName };
            case "settings.set":
                if (args.TryGetProperty("relayAddress", out var ra)) _config.RelayAddress = ra.GetString() ?? "";
                if (args.TryGetProperty("theme", out var th)) _config.Theme = th.GetString() ?? "system";
                if (args.TryGetProperty("displayName", out var dn)) _config.DisplayName = dn.GetString() ?? Environment.MachineName;
                _config.Save();
                _host.Settings.RelayAddress = _config.RelayAddress;
                _host.ApplySettings();
                return new { relayAddress = _config.RelayAddress, theme = _config.Theme, displayName = _config.DisplayName };
            default:
                if (PeripheralCommands.Handles(cmd)) return await _peripherals.RunAsync(cmd, args, _cts.Token).ConfigureAwait(false);
                throw new InvalidOperationException($"Bilinmeyen komut: {cmd}");
        }
    }

    // ---- Bağlantı bağlantısı ----

    /// <summary>
    /// Paylaşımı başlatır; cloudflared adresi 45 sn'ye kadar sürebildiği için en çok kısa bir süre bekler,
    /// sonra o anki durumu döner (genelde "starting"); sonrası share.update olaylarıyla gelir.
    /// </summary>
    private async Task<ShareState> StartShareAsync()
    {
        var task = _host.StartShareAsync(_cts.Token);
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        if (await Task.WhenAny(task, Task.Delay(ShareStartWait)).ConfigureAwait(false) == task) return await task.ConfigureAwait(false);
        return _host.GetShareState();
    }

    /// <summary>share.start'ın yanıt vermeden önce en çok bekleyeceği süre.</summary>
    public TimeSpan ShareStartWait { get; set; } = TimeSpan.FromMilliseconds(1500);

    private async Task<ShareState> SetPersistentTunnelAsync(JsonElement args)
    {
        string token = args.TryGetProperty("token", out var tk) && tk.ValueKind == JsonValueKind.String ? tk.GetString()!.Trim() : "";
        string url = args.TryGetProperty("publicUrl", out var pu) && pu.ValueKind == JsonValueKind.String ? pu.GetString()!.Trim().TrimEnd('/') : "";
        int? port = args.TryGetProperty("localPort", out var lp) && lp.ValueKind == JsonValueKind.Number ? lp.GetInt32() : null;

        // Token boş gelirse kayıtlı olan korunur (yalnız adres değiştiriliyor).
        if (token.Length == 0) token = _host.Settings.TunnelToken ?? "";
        if (token.Length == 0) throw new InvalidOperationException("Tünel token'ı gerekli.");
        if (token.Any(char.IsWhiteSpace)) throw new InvalidOperationException("Tünel token'ı boşluk içeremez.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host))
            throw new InvalidOperationException("Genel adres https:// ile başlayan tam bir adres olmalı.");
        if (port is < 1 or > 65535) throw new InvalidOperationException("Yerel port 1–65535 arasında olmalı.");

        lock (_config)
        {
            _config.SetTunnelToken(token);
            _config.TunnelPublicUrl = url;
            if (port is { } p) _config.TunnelLocalPort = p;
            _config.Save();
        }
        _host.Settings.TunnelToken = token;
        _host.Settings.TunnelPublicUrl = url;
        if (port is { } p2) _host.Settings.TunnelLocalPort = p2;
        return await RestartShareIfActiveAsync().ConfigureAwait(false);
    }

    /// <summary>Tünel ayarı değiştiyse ve paylaşım açıksa yeni ayarla yeniden açar; kapalıysa kapalı kalır.</summary>
    private async Task<ShareState> RestartShareIfActiveAsync()
    {
        var st = _host.GetShareState();
        if (st.State is not ("running" or "starting")) return st;
        await _host.StopShareAsync().ConfigureAwait(false);
        return await StartShareAsync().ConfigureAwait(false);
    }

    private ControllerManager.Entry Session(JsonElement args)
    {
        string sid = args.GetProperty("sessionId").GetString()!;
        return _controllers.Get(sid) ?? throw new InvalidOperationException("Oturum bulunamadı.");
    }

    private void ApplyHostSettings(JsonElement args)
    {
        var s = _host.Settings;
        if (args.TryGetProperty("enabled", out var en)) s.Enabled = en.GetBoolean();
        if (args.TryGetProperty("port", out var po)) s.Port = po.GetInt32();
        if (args.TryGetProperty("requireConsent", out var rc)) s.RequireConsent = rc.GetBoolean();
        if (args.TryGetProperty("permanentPassword", out var pp)) s.PermanentPassword = pp.ValueKind == JsonValueKind.Null ? null : pp.GetString();
        if (args.TryGetProperty("allowLanDiscovery", out var ld)) s.AllowLanDiscovery = ld.GetBoolean();
        if (args.TryGetProperty("useRelay", out var ur)) s.UseRelay = ur.GetBoolean();
        if (args.TryGetProperty("defaultPerms", out var dp)) s.DefaultPerms = dp.Deserialize<Perms>() ?? s.DefaultPerms;
        _config.FromHostSettings(s);
        _config.Save();
        _discovery.Announce = s.Enabled && s.AllowLanDiscovery;
        _discovery.AnnounceName = _config.DisplayName;
        _host.ApplySettings();
    }

    private object BuildHostState()
    {
        var lan = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => a.Address.ToString()).Distinct().ToList();

        var s = _host.Settings;
        return new
        {
            id = _host.HostId,
            password = _host.TempPassword,
            listening = _host.Listening,
            port = s.Port,
            relayConnected = _host.RelayConnected,
            relayAddress = _config.RelayAddress,
            lanAddresses = lan,
            settings = new
            {
                enabled = s.Enabled, port = s.Port, requireConsent = s.RequireConsent,
                permanentPassword = string.IsNullOrEmpty(s.PermanentPassword) ? null : "••••",
                defaultPerms = s.DefaultPerms, allowLanDiscovery = s.AllowLanDiscovery, useRelay = s.UseRelay,
            },
            sessions = _host.Sessions.Select(x => new
            {
                sessionId = x.SessionId, remoteName = x.RemoteName, remoteAddress = x.RemoteAddress,
                since = x.Since, perms = x.Perms,
                // Host ekranı göstergesi: aktif köprü/cihaz (arayüz gizleyemez; oturum sürdükçe gösterilir).
                activeEther = x.ActiveEther, activeDevices = x.ActiveDevices,
            }),
        };
    }

    // ---- Görüntüleme WebSocket'i ----
    private async Task HandleViewSocket(WebSocket ws, string sessionId)
    {
        var entry = _controllers.Get(sessionId);
        if (entry is null) { try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "no session", default); } catch { } return; }
        var session = entry.Session;

        var sendLock = new SemaphoreSlim(1, 1);
        // İkili mesaj: tür baytı (0x20 VideoFrame / 0x22 VideoH264) + payload. Sıra korunur (tek kilit).
        async void OnFrameSafe(Tme.Core.Protocol.MsgType type, ReadOnlyMemory<byte> payload)
        {
            if (ws.State != WebSocketState.Open) return;
            await sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await ws.SendAsync(new[] { (byte)type }, WebSocketMessageType.Binary, false, _cts.Token).ConfigureAwait(false);
                await ws.SendAsync(payload, WebSocketMessageType.Binary, true, _cts.Token).ConfigureAwait(false);
            }
            catch { }
            finally { sendLock.Release(); }
        }
        // Görüntüyle ilgili control mesajları (codec bilgisi, istatistik, imleç) metin olarak aynı sokete.
        async void OnControlSafe(JsonElement el)
        {
            if (ws.State != WebSocketState.Open || !el.TryGetProperty("type", out var t)) return;
            if (t.GetString() is not ("video" or "vstats" or "cursor" or "cursorShape")) return;
            var bytes = Encoding.UTF8.GetBytes(el.GetRawText());
            await sendLock.WaitAsync().ConfigureAwait(false);
            try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false); }
            catch { }
            finally { sendLock.Release(); }
        }
        session.VideoReceived += OnFrameSafe;
        session.ControlReceived += OnControlSafe;
        // Host "video" (codec) bilgisini oturum başında, ekran soketi açılmadan yollar: son bilinen değeri ilet.
        if (entry.Video is { } lastVideo) OnControlSafe(lastVideo);
        try
        {
            var buffer = new byte[16 * 1024];
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Text) continue;
                await HandleViewInput(session, Encoding.UTF8.GetString(buffer, 0, result.Count)).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            session.VideoReceived -= OnFrameSafe;
            session.ControlReceived -= OnControlSafe;
            try { ws.Dispose(); } catch { }
        }
    }

    private async Task HandleViewInput(ControllerSession session, string text)
    {
        JsonElement m;
        try { m = JsonSerializer.Deserialize<JsonElement>(text); } catch { return; }
        if (!m.TryGetProperty("t", out var tEl)) return;
        switch (tEl.GetString())
        {
            case "ack": await session.SendAck((uint)m.GetProperty("f").GetInt64()).ConfigureAwait(false); break;
            case "mm": await session.SendMouseMove((ushort)m.GetProperty("x").GetInt32(), (ushort)m.GetProperty("y").GetInt32()).ConfigureAwait(false); break;
            case "mb": await session.SendMouseButton((byte)m.GetProperty("b").GetInt32(), m.GetProperty("d").GetInt32() != 0).ConfigureAwait(false); break;
            case "wh": await session.SendWheel((short)m.GetProperty("dx").GetInt32(), (short)m.GetProperty("dy").GetInt32()).ConfigureAwait(false); break;
            case "k": await session.SendKey(m.GetProperty("code").GetString()!, m.GetProperty("d").GetInt32() != 0).ConfigureAwait(false); break;
            case "rel": await session.ReleaseAll().ConfigureAwait(false); break;
            case "kf": await session.RequestKeyframe().ConfigureAwait(false); break;
            case "codec":
                if (m.TryGetProperty("c", out var cl) && cl.ValueKind == JsonValueKind.Array)
                    await session.SetCodecs(cl.EnumerateArray().Select(e => e.GetString() ?? "").Where(c => c.Length > 0).ToArray()).ConfigureAwait(false);
                break;
        }
    }

    // ---- Yayın ----
    private void Broadcast(object msg)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, Json);
        foreach (var c in _clients.Values)
        {
            if (c.Ws.State != WebSocketState.Open) continue;
            _ = c.SendAsync(bytes).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private static Task SendJson(UiClient client, object msg)
        => client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(msg, Json));

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _http.Stop(); } catch { }
        await _discovery.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
