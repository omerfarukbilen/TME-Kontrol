using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Tme.App;
using Tme.Core.Sessions;

namespace Tme.Core.Tests.Sessions;

/// <summary>
/// Onay akışı uygulamanın gerçek yolundan: arayüz tek WebSocket'ten hem client.connect gönderir
/// hem de (kendi kendine bağlanırken) aynı soketten host.respond ile onay verir.
/// </summary>
[Collection("Ekran")] // kabul edilen oturum ekran yakalamayı başlatır
public class ConsentFlowTests
{
    [Fact]
    public async Task Accept_On_Same_Socket_Completes_Connect_And_Reconnect_Works()
    {
        await using var rig = await Rig.StartAsync();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            int connectId = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
            var incoming = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
            int respondId = await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = true, permissions = Perms.Default });

            Assert.True((await rig.Ui.WaitReplyAsync(respondId, TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean());
            var reply = await rig.Ui.WaitReplyAsync(connectId, TimeSpan.FromSeconds(10));
            Assert.True(reply.GetProperty("ok").GetBoolean(), reply.ToString());
            string sid = reply.GetProperty("result").GetProperty("sessionId").GetString()!;
            await WaitUntil(() => rig.Host.Sessions.Count == 1);

            // Oturum kapanınca host tarafı temizlenir, ardından tekrar bağlanılabilir.
            int dc = await rig.Ui.SendAsync("client.disconnect", new { sessionId = sid });
            Assert.True((await rig.Ui.WaitReplyAsync(dc, TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean());
            await WaitUntil(() => rig.Host.Sessions.Count == 0);
        }
    }

    [Fact]
    public async Task Reject_On_Same_Socket_Fails_Connect()
    {
        await using var rig = await Rig.StartAsync();

        int connectId = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
        await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = false });

        var reply = await rig.Ui.WaitReplyAsync(connectId, TimeSpan.FromSeconds(10));
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Contains("reddedildi", reply.GetProperty("error").GetString());
        Assert.Empty(rig.Host.Sessions);
    }

    [Fact]
    public async Task Approval_Timeout_Then_Reconnect_Succeeds()
    {
        await using var rig = await Rig.StartAsync(approvalTimeout: TimeSpan.FromSeconds(1));

        // 1) Kimse yanıt vermez: host onay beklemesi dolar, connect hatayla döner.
        int first = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
        var stale = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
        var r1 = await rig.Ui.WaitReplyAsync(first, TimeSpan.FromSeconds(10));
        Assert.False(r1.GetProperty("ok").GetBoolean());

        // Süresi dolmuş isteğe geç yanıt etkisizdir ve arayüze hata olarak döner.
        int late = await rig.Ui.SendAsync("host.respond", new { requestId = stale.GetProperty("requestId").GetString(), accept = true, permissions = Perms.Default });
        Assert.False((await rig.Ui.WaitReplyAsync(late, TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean());
        Assert.Empty(rig.Host.Sessions);

        // 2) Tekrar: yeni onay penceresi gelir, kabul edilir, oturum açılır.
        int second = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
        await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = true, permissions = Perms.Default });
        var r2 = await rig.Ui.WaitReplyAsync(second, TimeSpan.FromSeconds(10));
        Assert.True(r2.GetProperty("ok").GetBoolean(), r2.ToString());
        await WaitUntil(() => rig.Host.Sessions.Count == 1);
    }

    [Fact]
    public async Task Unanswered_Handshake_Times_Out_On_Controller()
    {
        await using var rig = await Rig.StartAsync(approvalTimeout: TimeSpan.FromSeconds(30));
        rig.Controllers.HandshakeTimeout = TimeSpan.FromSeconds(1);

        int id = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
        await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
        var reply = await rig.Ui.WaitReplyAsync(id, TimeSpan.FromSeconds(10));
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Contains("zaman aşımı", reply.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Approval_Timeout_Broadcasts_Incoming_Cancelled()
    {
        await using var rig = await Rig.StartAsync(approvalTimeout: TimeSpan.FromSeconds(1));

        await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
        var cancelled = await rig.Ui.WaitEventAsync("host.incoming.cancelled", TimeSpan.FromSeconds(10));
        Assert.Equal(incoming.GetProperty("requestId").GetString(), cancelled.GetProperty("requestId").GetString());
        Assert.Equal("timeout", cancelled.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Controller_Cancel_Closes_Host_Approval_Within_2s()
    {
        // Controller "Vazgeç" der → host onay penceresi 60 sn açık kalmaz: peer-cancelled ile kapanır.
        await using var rig = await Rig.StartAsync(approvalTimeout: TimeSpan.FromSeconds(60));

        await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct", connectId = "vazgec1" });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));

        var started = DateTime.UtcNow;
        await rig.Ui.SendAsync("client.cancel", new { connectId = "vazgec1" });
        var cancelled = await rig.Ui.WaitEventAsync("host.incoming.cancelled", TimeSpan.FromSeconds(2));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
        Assert.Equal(incoming.GetProperty("requestId").GetString(), cancelled.GetProperty("requestId").GetString());
        Assert.Equal("peer-cancelled", cancelled.GetProperty("reason").GetString());

        // Vazgeçilmiş isteğe geç yanıt etkisiz; oturum açılmaz.
        int late = await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = true, permissions = Perms.Default });
        Assert.False((await rig.Ui.WaitReplyAsync(late, TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean());
        Assert.Empty(rig.Host.Sessions);
    }

    [Fact]
    public async Task Answered_Request_Does_Not_Broadcast_Cancelled()
    {
        await using var rig = await Rig.StartAsync(approvalTimeout: TimeSpan.FromSeconds(1));
        string? cancelledId = null;
        rig.Host.IncomingRequestCancelled += (id, _) => cancelledId = id;

        int c = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
        await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = false });
        await rig.Ui.WaitReplyAsync(c, TimeSpan.FromSeconds(10));
        await Task.Delay(1500); // onay süresi geçsin
        Assert.Null(cancelledId);
    }

    [Fact]
    public async Task Client_Cancel_Aborts_Pending_Connect()
    {
        await using var rig = await Rig.StartAsync(approvalTimeout: TimeSpan.FromSeconds(30));

        int c = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct", connectId = "deneme1" });
        await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));

        var started = DateTime.UtcNow;
        int x = await rig.Ui.SendAsync("client.cancel", new { connectId = "deneme1" });
        var cancelReply = await rig.Ui.WaitReplyAsync(x, TimeSpan.FromSeconds(5));
        Assert.True(cancelReply.GetProperty("ok").GetBoolean(), cancelReply.ToString());
        Assert.Equal(1, cancelReply.GetProperty("result").GetProperty("cancelled").GetInt32());

        var reply = await rig.Ui.WaitReplyAsync(c, TimeSpan.FromSeconds(5));
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Contains("iptal", reply.GetProperty("error").GetString());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3), "iptal hemen sonuçlanmalı");
        Assert.Empty(rig.Controllers.Sessions);

        // Bitmiş denemeyi tekrar iptal etmek etkisiz.
        int y = await rig.Ui.SendAsync("client.cancel", new { target = rig.Target });
        Assert.Equal(0, (await rig.Ui.WaitReplyAsync(y, TimeSpan.FromSeconds(5))).GetProperty("result").GetProperty("cancelled").GetInt32());
    }

    [Fact]
    public async Task Kick_Shows_Turkish_Close_Reason()
    {
        await using var rig = await Rig.StartAsync();
        await ConnectAcceptedAsync(rig);
        await WaitUntil(() => rig.Host.Sessions.Count == 1);

        rig.Host.Kick(rig.Host.Sessions[0].SessionId);
        var closed = await rig.Ui.WaitEventAsync("session.closed", TimeSpan.FromSeconds(5));
        Assert.Equal("Karşı taraf oturumu sonlandırdı", closed.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task View_Socket_Gets_Video_Info_Sent_Before_It_Opened()
    {
        await using var rig = await Rig.StartAsync();
        string sid = await ConnectAcceptedAsync(rig);
        // Host "video" mesajını ekran soketi yokken gönderir; controller saklamalı.
        await WaitUntil(() => rig.Controllers.Get(sid)?.Video is not null);

        using var view = new ClientWebSocket();
        await view.ConnectAsync(new Uri($"ws://127.0.0.1:{rig.Bridge.Port}/view?token={rig.Bridge.Token}&session={sid}"), default);
        var buf = new byte[1 << 20];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var r = await view.ReceiveAsync(buf, cts.Token);
            if (r.MessageType != WebSocketMessageType.Text) continue;
            var m = JsonSerializer.Deserialize<JsonElement>(buf.AsSpan(0, r.Count));
            if (m.GetProperty("type").GetString() != "video") continue;
            Assert.True(m.TryGetProperty("codec", out var codec) && codec.GetString() is "h264" or "jpeg");
            break;
        }
    }

    [Fact]
    public async Task History_Records_Connection_Without_Password_And_Removes()
    {
        await using var rig = await Rig.StartAsync();
        await ConnectAcceptedAsync(rig);
        await WaitUntil(() => rig.Config.History.Count == 1 && rig.Config.History[0].Name.Length > 0);

        int l = await rig.Ui.SendAsync("history.list", new { });
        var list = (await rig.Ui.WaitReplyAsync(l, TimeSpan.FromSeconds(5))).GetProperty("result");
        Assert.Equal(1, list.GetArrayLength());
        var item = list[0];
        Assert.Equal(rig.Target, item.GetProperty("target").GetString());
        Assert.Equal(Environment.MachineName, item.GetProperty("name").GetString());
        Assert.Equal("direct", item.GetProperty("via").GetString());
        Assert.True(item.TryGetProperty("lastConnected", out _));
        Assert.DoesNotContain(rig.Host.TempPassword, JsonSerializer.Serialize(rig.Config));

        int r = await rig.Ui.SendAsync("history.remove", new { target = rig.Target });
        Assert.True((await rig.Ui.WaitReplyAsync(r, TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean());
        int l2 = await rig.Ui.SendAsync("history.list", new { });
        Assert.Equal(0, (await rig.Ui.WaitReplyAsync(l2, TimeSpan.FromSeconds(5))).GetProperty("result").GetArrayLength());
    }

    private static async Task<string> ConnectAcceptedAsync(Rig rig)
    {
        int c = await rig.Ui.SendAsync("client.connect", new { target = rig.Target, password = rig.Host.TempPassword, mode = "direct" });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", TimeSpan.FromSeconds(10));
        await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = true, permissions = Perms.Default });
        var reply = await rig.Ui.WaitReplyAsync(c, TimeSpan.FromSeconds(10));
        Assert.True(reply.GetProperty("ok").GetBoolean(), reply.ToString());
        return reply.GetProperty("result").GetProperty("sessionId").GetString()!;
    }

    private static async Task WaitUntil(Func<bool> cond)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!cond())
        {
            if (DateTime.UtcNow > until) Assert.Fail("Koşul 5 sn içinde sağlanmadı.");
            await Task.Delay(50);
        }
    }

    /// <summary>HostService + ControllerManager + LocalBridge (uygulamadaki gibi) ve arayüzü taklit eden tek WebSocket.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public required HostService Host { get; init; }
        public required ControllerManager Controllers { get; init; }
        public required LocalBridge Bridge { get; init; }
        public required UiSocket Ui { get; init; }
        public required string Target { get; init; }
        public required AppConfig Config { get; init; }

        public static async Task<Rig> StartAsync(TimeSpan? approvalTimeout = null)
        {
            var config = new AppConfig { AllowLanDiscovery = false, UseRelay = false, HostPort = 0 };
            var host = new HostService(config.ToHostSettings());
            if (approvalTimeout is { } t) host.ApprovalTimeout = t;
            host.Start();
            var controllers = new ControllerManager();
            var bridge = new LocalBridge(AppContext.BaseDirectory, config, host, controllers);
            bridge.Start();
            var ui = await UiSocket.ConnectAsync($"ws://127.0.0.1:{bridge.Port}/ws?token={bridge.Token}");
            return new Rig { Host = host, Controllers = controllers, Bridge = bridge, Ui = ui, Target = $"127.0.0.1:{ListenerPort(host)}", Config = config };
        }

        private static int ListenerPort(HostService svc)
        {
            var listener = typeof(HostService).GetField("_listener",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(svc)!;
            return (int)listener.GetType().GetProperty("Port")!.GetValue(listener)!;
        }

        public async ValueTask DisposeAsync()
        {
            await Ui.DisposeAsync();
            await Bridge.DisposeAsync();
            await Controllers.DisposeAsync();
            await Host.DisposeAsync();
        }
    }

    internal sealed class UiSocket : IAsyncDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private readonly Channel<JsonElement> _inbox = Channel.CreateUnbounded<JsonElement>();
        private readonly List<JsonElement> _seen = new();
        /// <summary>Gelen tüm ham mesajlar (sızıntı kontrolleri için).</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Raw { get; } = new();
        private int _seq;
        private Task? _rx;

        public static async Task<UiSocket> ConnectAsync(string url)
        {
            var s = new UiSocket();
            await s._ws.ConnectAsync(new Uri(url), default);
            s._rx = s.ReceiveLoop();
            return s;
        }

        private async Task ReceiveLoop()
        {
            var buf = new byte[256 * 1024];
            var sb = new StringBuilder();
            try
            {
                while (_ws.State == WebSocketState.Open)
                {
                    var r = await _ws.ReceiveAsync(buf, default);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                    if (!r.EndOfMessage) continue;
                    Raw.Enqueue(sb.ToString());
                    _inbox.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(sb.ToString()));
                    sb.Clear();
                }
            }
            catch { }
        }

        public async Task<int> SendAsync(string cmd, object args)
        {
            int id = Interlocked.Increment(ref _seq);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, cmd, args });
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, default);
            return id;
        }

        public Task<JsonElement> WaitReplyAsync(int id, TimeSpan timeout)
            => WaitAsync(m => m.TryGetProperty("id", out var i) && i.GetInt32() == id, timeout, $"yanıt #{id}");

        public async Task<JsonElement> WaitEventAsync(string ev, TimeSpan timeout)
            => (await WaitAsync(m => m.TryGetProperty("event", out var e) && e.GetString() == ev, timeout, ev)).GetProperty("data");

        private async Task<JsonElement> WaitAsync(Func<JsonElement, bool> match, TimeSpan timeout, string what)
        {
            int idx = _seen.FindIndex(m => match(m));
            if (idx >= 0) { var hit = _seen[idx]; _seen.RemoveAt(idx); return hit; }
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                while (true)
                {
                    var m = await _inbox.Reader.ReadAsync(cts.Token);
                    if (match(m)) return m;
                    _seen.Add(m);
                }
            }
            catch (OperationCanceledException) { throw new TimeoutException($"{what} {timeout.TotalSeconds} sn içinde gelmedi."); }
        }

        public async ValueTask DisposeAsync()
        {
            try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", new CancellationTokenSource(1000).Token); } catch { }
            _ws.Dispose();
            if (_rx is not null) await _rx;
        }
    }
}
