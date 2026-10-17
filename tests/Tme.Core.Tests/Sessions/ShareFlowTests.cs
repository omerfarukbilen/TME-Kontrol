using System.Net.Sockets;
using System.Text.Json;
using Tme.App;
using Tme.Core.Cloudflare;
using Tme.Core.Sessions;
using Tme.Core.Tests.Cloudflare;

namespace Tme.Core.Tests.Sessions;

/// <summary>
/// "Bağlantı bağlantısı" (genel adres) akışı uygulamanın gerçek yolundan: LocalBridge komutları + HostService WS
/// dinleyicisi + ControllerManager'ın tünel bağlantısı. cloudflared sahte süreçle taklit edilir; gerçek süreç ya da
/// internet kullanılmaz (tünel yerine controller doğrudan yerel WS dinleyiciye bağlanır).
/// </summary>
[Collection("Ekran")] // kabul edilen oturum ekran yakalamayı başlatır
public class ShareFlowTests
{
    private const string FakeExe = @"C:\fake\cloudflared.exe";
    private const string QuickUrl = "https://sakin-nehir-ornek-tepe.trycloudflare.com";
    private static readonly TimeSpan T = TimeSpan.FromSeconds(10);

    // ---- Paylaşım yaşam döngüsü ----

    [Fact]
    public async Task Share_Is_Off_By_Default_And_No_Ws_Port_Is_Open()
    {
        await using var rig = await Rig.StartAsync();
        Assert.Null(rig.Host.ShareListenerPort);
        Assert.Equal("stopped", rig.Host.GetShareState().State);

        int g = await rig.Ui.SendAsync("share.getState", new { });
        var st = (await rig.Ui.WaitReplyAsync(g, T)).GetProperty("result");
        Assert.Equal("stopped", st.GetProperty("state").GetString());
        Assert.False(st.GetProperty("persistent").GetBoolean());
        Assert.Empty(rig.Launcher.Started);
    }

    [Fact]
    public async Task Share_Start_Runs_With_Public_Url_Then_Stop_Closes_Listener_And_Process()
    {
        await using var rig = await Rig.StartAsync();

        var running = await rig.StartShareAndWaitRunningAsync();
        Assert.Equal(QuickUrl, running.GetProperty("publicUrl").GetString());
        int port = rig.Host.ShareListenerPort ?? throw new Xunit.Sdk.XunitException("WS dinleyici açılmadı");
        Assert.Equal(port, running.GetProperty("localPort").GetInt32());

        // cloudflared yalnız 127.0.0.1'deki bu porta yönlendirilir.
        Assert.True(rig.Launcher.Started.TryPeek(out var proc));
        Assert.Equal(new[] { "tunnel", "--url", $"http://127.0.0.1:{port}", "--no-autoupdate" }, proc!.Spec.Arguments);
        Assert.True(await CanConnect(port));

        int s = await rig.Ui.SendAsync("share.stop", new { });
        var stopped = (await rig.Ui.WaitReplyAsync(s, T)).GetProperty("result");
        Assert.Equal("stopped", stopped.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("publicUrl").ValueKind);
        Assert.True(proc.Killed);
        Assert.Null(rig.Host.ShareListenerPort);
        Assert.False(await CanConnect(port));
    }

    [Fact]
    public async Task Missing_Cloudflared_Reports_Missing_With_Hint_And_Keeps_Port_Closed()
    {
        await using var rig = await Rig.StartAsync(cloudflaredFound: false);

        int s = await rig.Ui.SendAsync("share.start", new { });
        var st = (await rig.Ui.WaitReplyAsync(s, T)).GetProperty("result");
        Assert.Equal("missing", st.GetProperty("state").GetString());
        Assert.Equal(CloudflaredLocator.InstallUrl, st.GetProperty("installUrl").GetString());
        Assert.Contains("cloudflared", st.GetProperty("installHint").GetString());
        Assert.Equal(JsonValueKind.Null, st.GetProperty("publicUrl").ValueKind);
        Assert.Empty(rig.Launcher.Started);   // indirme/çalıştırma denemesi yok
        await WaitUntil(() => rig.Host.ShareListenerPort is null);
    }

    [Fact]
    public async Task Share_Requires_Incoming_Connections_Enabled()
    {
        await using var rig = await Rig.StartAsync();
        rig.Host.Settings.Enabled = false;
        int s = await rig.Ui.SendAsync("share.start", new { });
        var r = await rig.Ui.WaitReplyAsync(s, T);
        Assert.False(r.GetProperty("ok").GetBoolean());
        Assert.Null(rig.Host.ShareListenerPort);
    }

    [Fact]
    public async Task Dispose_Stops_Cloudflared_And_Listener()
    {
        var rig = await Rig.StartAsync();
        await rig.StartShareAndWaitRunningAsync();
        Assert.True(rig.Launcher.Started.TryPeek(out var proc));
        int port = rig.Host.ShareListenerPort!.Value;

        await rig.DisposeAsync();
        Assert.True(proc!.Killed);
        Assert.False(await CanConnect(port));
    }

    // ---- WS üzerinden tam bağlantı (parola + onay) ----

    [Fact]
    public async Task Connect_Over_Share_Asks_Approval_And_Connects_When_Accepted()
    {
        await using var rig = await Rig.StartAsync();
        await rig.StartShareAndWaitRunningAsync();
        // https→wss dönüşümünün yerel eşdeğeri: http://127.0.0.1:port → ws://127.0.0.1:port
        string target = $"http://127.0.0.1:{rig.Host.ShareListenerPort}";

        int c = await rig.Ui.SendAsync("client.connect", new { target, password = rig.Host.TempPassword, mode = "auto" });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", T);
        Assert.Equal("tunnel", incoming.GetProperty("via").GetString());
        await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = true, permissions = Perms.Default });

        var reply = await rig.Ui.WaitReplyAsync(c, T);
        Assert.True(reply.GetProperty("ok").GetBoolean(), reply.ToString());
        string sid = reply.GetProperty("result").GetProperty("sessionId").GetString()!;
        Assert.Equal("tunnel", rig.Controllers.Get(sid)!.Via);
        await WaitUntil(() => rig.Host.Sessions.Count == 1);

        // Geçmişe hedef adres yazılır, parola yazılmaz.
        var h = rig.Config.History.Single();
        Assert.Equal(target, h.Target);
        Assert.Equal("tunnel", h.Via);
        Assert.DoesNotContain(rig.Host.TempPassword, JsonSerializer.Serialize(rig.Config));
    }

    [Fact]
    public async Task Connect_Over_Share_Is_Rejected_When_Host_Declines()
    {
        await using var rig = await Rig.StartAsync();
        await rig.StartShareAndWaitRunningAsync();

        int c = await rig.Ui.SendAsync("client.connect", new { target = $"ws://127.0.0.1:{rig.Host.ShareListenerPort}/", password = rig.Host.TempPassword });
        var incoming = await rig.Ui.WaitEventAsync("host.incoming", T);
        await rig.Ui.SendAsync("host.respond", new { requestId = incoming.GetProperty("requestId").GetString(), accept = false });

        var reply = await rig.Ui.WaitReplyAsync(c, T);
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Contains("reddedildi", reply.GetProperty("error").GetString());
        Assert.Empty(rig.Host.Sessions);
        Assert.Empty(rig.Config.History);
    }

    [Fact]
    public async Task Connect_Over_Share_With_Wrong_Password_Is_Rejected_Without_Prompt()
    {
        await using var rig = await Rig.StartAsync();
        await rig.StartShareAndWaitRunningAsync();
        bool prompted = false;
        rig.Host.IncomingRequestRaised += _ => prompted = true;

        int c = await rig.Ui.SendAsync("client.connect", new { target = $"ws://127.0.0.1:{rig.Host.ShareListenerPort}/", password = "YANLIS123" });
        var reply = await rig.Ui.WaitReplyAsync(c, T);
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Contains("Parola", reply.GetProperty("error").GetString());
        Assert.False(prompted);
        Assert.Empty(rig.Host.Sessions);
    }

    [Fact]
    public async Task Connect_After_Share_Stopped_Fails_With_Turkish_Message()
    {
        await using var rig = await Rig.StartAsync();
        await rig.StartShareAndWaitRunningAsync();
        int port = rig.Host.ShareListenerPort!.Value;
        int s = await rig.Ui.SendAsync("share.stop", new { });
        await rig.Ui.WaitReplyAsync(s, T);

        int c = await rig.Ui.SendAsync("client.connect", new { target = $"ws://127.0.0.1:{port}/", password = rig.Host.TempPassword });
        var reply = await rig.Ui.WaitReplyAsync(c, T);
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Equal(ControllerManager.TunnelUnreachableMessage, reply.GetProperty("error").GetString());
    }

    // ---- Kalıcı tünel: token gizliliği ----

    [Fact]
    public async Task Persistent_Token_Is_Encrypted_In_Config_And_Never_Returned_To_Ui()
    {
        const string token = "eyJhIjoiZGVuZW1lLWdpemxpLXRva2VuLTEyMzQ1Njc4OTAifQ";
        const string publicUrl = "https://uzak.ornekalanadi.com";
        await using var rig = await Rig.StartAsync(registerPersistent: true);
        int port = FreePort();

        int set = await rig.Ui.SendAsync("share.setPersistent", new { token, publicUrl, localPort = port });
        var setReply = await rig.Ui.WaitReplyAsync(set, T);
        Assert.True(setReply.GetProperty("ok").GetBoolean(), setReply.ToString());
        Assert.DoesNotContain(token, setReply.GetRawText());
        var st = setReply.GetProperty("result");
        Assert.True(st.GetProperty("persistent").GetBoolean());
        Assert.Equal(publicUrl, st.GetProperty("persistentUrl").GetString());
        Assert.Equal("stopped", st.GetProperty("state").GetString()); // ayar kaydetmek paylaşımı açmaz

        // Config'te düz metin yok; DPAPI ile çözülür.
        string json = JsonSerializer.Serialize(rig.Config);
        Assert.DoesNotContain(token, json);
        Assert.False(string.IsNullOrEmpty(rig.Config.TunnelTokenProtected));
        Assert.Equal(token, rig.Config.UnprotectTunnelToken());

        // Kalıcı tünelle başlat: token ortam değişkeniyle gider, komut satırında yok; adres kullanıcınınki.
        var running = await rig.StartShareAndWaitRunningAsync();
        Assert.Equal(publicUrl, running.GetProperty("publicUrl").GetString());
        Assert.Equal(port, rig.Host.ShareListenerPort);
        Assert.True(rig.Launcher.Started.TryPeek(out var proc));
        Assert.DoesNotContain(proc!.Spec.Arguments, a => a.Contains(token));
        Assert.Equal(token, proc.Spec.Environment!["TUNNEL_TOKEN"]);

        // Hiçbir UI yanıtı/olayı token'ı taşımaz.
        foreach (var cmd in new[] { "share.getState", "host.getState", "settings.get" })
        {
            int id = await rig.Ui.SendAsync(cmd, new { });
            Assert.DoesNotContain(token, (await rig.Ui.WaitReplyAsync(id, T)).GetRawText());
        }
        Assert.DoesNotContain(rig.Ui.Raw, m => m.Contains(token));

        // Kaldır: token ve adres silinir.
        int clr = await rig.Ui.SendAsync("share.clearPersistent", new { });
        var cleared = (await rig.Ui.WaitReplyAsync(clr, T)).GetProperty("result");
        Assert.False(cleared.GetProperty("persistent").GetBoolean());
        Assert.Null(rig.Config.TunnelTokenProtected);
        Assert.Null(rig.Host.Settings.TunnelToken);
    }

    [Fact]
    public async Task SetPersistent_Rejects_Non_Https_Url()
    {
        await using var rig = await Rig.StartAsync();
        int set = await rig.Ui.SendAsync("share.setPersistent", new { token = "abc", publicUrl = "http://ornek.com" });
        var r = await rig.Ui.WaitReplyAsync(set, T);
        Assert.False(r.GetProperty("ok").GetBoolean());
        Assert.Null(rig.Config.TunnelTokenProtected);
    }

    // ---- Hedef tanıma ----

    [Theory]
    [InlineData("https://abc-def.trycloudflare.com", true)]
    [InlineData("  wss://x.ornek.com/yol ", true)]
    [InlineData("http://127.0.0.1:5000", true)]
    [InlineData("abc-def.trycloudflare.com", true)]
    [InlineData("482910375", false)]
    [InlineData("192.168.1.20:47800", false)]
    [InlineData("ATOLYE-PC", false)]
    public void Recognizes_Tunnel_Targets(string target, bool expected)
        => Assert.Equal(expected, ControllerManager.IsTunnelTarget(target));

    [Theory]
    [InlineData("https://abc-def.trycloudflare.com", "wss://abc-def.trycloudflare.com/")]
    [InlineData("HTTP://127.0.0.1:5000/yol", "ws://127.0.0.1:5000/yol")]
    [InlineData("abc-def.trycloudflare.com", "wss://abc-def.trycloudflare.com/")]
    [InlineData("wss://x.ornek.com", "wss://x.ornek.com/")]
    public void Converts_Tunnel_Target_To_WebSocket_Url(string target, string expected)
        => Assert.Equal(expected, ControllerManager.ToWebSocketUrl(target));

    // ---- yardımcılar ----

    private static async Task<bool> CanConnect(int port)
    {
        using var c = new TcpClient();
        try { await c.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(2)); return true; }
        catch { return false; }
    }

    private static int FreePort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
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

    private sealed class Rig : IAsyncDisposable
    {
        public required HostService Host { get; init; }
        public required ControllerManager Controllers { get; init; }
        public required LocalBridge Bridge { get; init; }
        public required ConsentFlowTests.UiSocket Ui { get; init; }
        public required AppConfig Config { get; init; }
        public required FakeLauncher Launcher { get; init; }
        private bool _disposed;

        public static async Task<Rig> StartAsync(bool cloudflaredFound = true, bool registerPersistent = false)
        {
            var launcher = new FakeLauncher
            {
                OnStart = p =>
                {
                    if (p.Spec.Arguments.Contains("run")) p.Emit("2026-10-17T10:00:02Z INF Registered tunnel connection connIndex=0 location=ist01");
                    else p.Emit($"2026-10-17T10:00:01Z INF |  {QuickUrl}  |");
                },
            };
            var locator = cloudflaredFound
                ? new CloudflaredLocator(() => new[] { FakeExe }, p => p == FakeExe)
                : new CloudflaredLocator(() => new[] { @"C:\yok\cloudflared.exe" }, _ => false);
            var cf = new CloudflaredManager(locator, launcher, new CloudflaredOptions { StartTimeout = TimeSpan.FromSeconds(10), RestartBaseDelay = TimeSpan.FromMilliseconds(10) });

            var config = new AppConfig { AllowLanDiscovery = false, UseRelay = false, HostPort = 0 };
            var host = new HostService(config.ToHostSettings(), cf);
            host.Start();
            var controllers = new ControllerManager();
            var bridge = new LocalBridge(AppContext.BaseDirectory, config, host, controllers);
            bridge.Start();
            var ui = await ConsentFlowTests.UiSocket.ConnectAsync($"ws://127.0.0.1:{bridge.Port}/ws?token={bridge.Token}");
            return new Rig { Host = host, Controllers = controllers, Bridge = bridge, Ui = ui, Config = config, Launcher = launcher };
        }

        /// <summary>share.start gönderir, "running" durumunu (yanıt ya da share.update) bekler.</summary>
        public async Task<JsonElement> StartShareAndWaitRunningAsync()
        {
            int s = await Ui.SendAsync("share.start", new { });
            var r = await Ui.WaitReplyAsync(s, T);
            Assert.True(r.GetProperty("ok").GetBoolean(), r.ToString());
            var st = r.GetProperty("result");
            while (st.GetProperty("state").GetString() != "running")
            {
                Assert.Contains(st.GetProperty("state").GetString(), new[] { "starting", "stopped" });
                st = await Ui.WaitEventAsync("share.update", T);
            }
            return st;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await Ui.DisposeAsync();
            await Bridge.DisposeAsync();
            await Controllers.DisposeAsync();
            await Host.DisposeAsync();
        }
    }
}
