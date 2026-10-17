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
            return new Rig { Host = host, Controllers = controllers, Bridge = bridge, Ui = ui, Target = $"127.0.0.1:{ListenerPort(host)}" };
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

    private sealed class UiSocket : IAsyncDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private readonly Channel<JsonElement> _inbox = Channel.CreateUnbounded<JsonElement>();
        private readonly List<JsonElement> _seen = new();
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
