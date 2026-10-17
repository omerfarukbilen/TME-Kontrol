using System.Net.Sockets;
using Tme.Core.Cloudflare;
using Tme.Core.Net;
using Tme.Core.Sessions;
using Tme.Core.Tests.Cloudflare;

namespace Tme.Core.Tests.Sessions;

/// <summary>
/// Davet (ters bağlantı): kontrol eden taraf InviteService ile yerel WS rendezvous + (sahte) cloudflared açar;
/// kontrol edilen taraf DestekClient ile DIŞARI doğru bağlanır, rolü yine Host'tur (onay + izin; PIN yok, el sıkışma davet koduyla).
/// Gerçek cloudflared/internet yok: Destek doğrudan 127.0.0.1 dinleyicisine bağlanır (davet yolu /r/&lt;kod&gt; aynen).
/// </summary>
[Collection("Ekran")] // kabul edilen oturum ekran yakalamayı başlatır
public class InviteFlowTests
{
    private const string FakeExe = @"C:\fake\cloudflared.exe";
    private const string QuickUrl = "https://davet-ornek-tepe.trycloudflare.com";

    // ---- Davet adresi ayrıştırma ----

    [Theory]
    [InlineData("https://abc.trycloudflare.com/r/abcdefghjkmn", true, "wss://abc.trycloudflare.com/r/abcdefghjkmn")]
    [InlineData("  abc.trycloudflare.com/r/abcdefghjkmn/ ", true, "wss://abc.trycloudflare.com/r/abcdefghjkmn")]
    [InlineData("http://127.0.0.1:5000/r/abcdefghjkmn", true, "ws://127.0.0.1:5000/r/abcdefghjkmn")]
    [InlineData("http://abc.trycloudflare.com/r/abcdefghjkmn", false, "")]   // dış adres şifresiz olamaz
    [InlineData("ws://10.0.0.5/r/abcdefghjkmn", false, "")]
    [InlineData("https://abc.trycloudflare.com/", false, "")]                // kod yok
    [InlineData("https://abc.trycloudflare.com/r/kisa", false, "")]
    [InlineData("https://abc.trycloudflare.com/r/abcdefghjkm0", false, "")]  // alfabe dışı karakter
    [InlineData("https://abc.trycloudflare.com/r/abcdefghjkmn?x=1", false, "")]
    [InlineData("", false, "")]
    public void Parses_Invite_Links(string input, bool ok, string expected)
    {
        Assert.Equal(ok, InviteLink.TryParse(input, out var ws, out _));
        if (ok) Assert.Equal(expected, ws);
    }

    [Fact]
    public void Codes_Are_Random_And_Valid()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => InviteLink.NewCode()).ToList();
        Assert.All(codes, c => Assert.True(InviteLink.IsValidCode(c)));
        Assert.Equal(codes.Count, codes.Distinct().Count());
    }

    // ---- Davet yaşam döngüsü ----

    [Fact]
    public async Task Create_Opens_Loopback_Listener_And_Tunnel_With_Coded_Url()
    {
        await using var rig = await Rig.StartAsync();
        var st = await rig.Invite.CreateAsync();

        Assert.Equal("waiting", st.State);
        Assert.NotNull(st.Code);
        Assert.Equal($"{QuickUrl}/r/{st.Code}", st.Url);
        Assert.NotNull(st.ExpiresAt);
        int port = rig.Invite.ListenerPort ?? throw new Xunit.Sdk.XunitException("dinleyici yok");
        Assert.True(rig.Launcher.Started.TryPeek(out var proc));
        Assert.Equal(new[] { "tunnel", "--url", $"http://127.0.0.1:{port}", "--no-autoupdate" }, proc!.Spec.Arguments);
        // Adres göstermeden önce tünel adının DNS'te çözülmesi beklendi.
        Assert.Equal(new[] { new Uri(QuickUrl).Host }, rig.DnsChecked);
    }

    [Fact]
    public async Task Wrong_Code_Is_Rejected_And_Invite_Stays_Valid()
    {
        await using var rig = await Rig.StartAsync();
        var st = await rig.Invite.CreateAsync();
        int port = rig.Invite.ListenerPort!.Value;

        await Assert.ThrowsAsync<IOException>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/r/{OtherCode(st.Code!)}"));
        await Assert.ThrowsAsync<IOException>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/"));
        Assert.Equal("waiting", rig.Invite.GetState().State);

        // Destek tarafı yanlış kodu Türkçe "geçersiz davet" olarak görür.
        var d = await rig.Destek.ConnectAsync($"http://127.0.0.1:{port}/r/{OtherCode(st.Code!)}");
        Assert.Equal("failed", d.State);
        Assert.Equal(DestekClient.InvalidCodeMessage, d.Error);
    }

    [Fact]
    public async Task Too_Many_Wrong_Codes_Cancel_The_Invite()
    {
        await using var rig = await Rig.StartAsync();
        rig.Invite.MaxBadAttempts = 3;
        var st = await rig.Invite.CreateAsync();
        int port = rig.Invite.ListenerPort!.Value;
        for (int i = 0; i < 3; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/r/{OtherCode(st.Code!)}"));

        await WaitUntil(() => rig.Invite.GetState().State == "failed");
        Assert.Null(rig.Invite.ListenerPort);
        Assert.False(await CanConnect(port));
        // Doğru kod bile artık işe yaramaz.
        await Assert.ThrowsAnyAsync<Exception>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/r/{st.Code}"));
    }

    [Fact]
    public async Task Passwordless_Flow_Approval_Opens_Session_And_Close_Tears_Down_Tunnel()
    {
        await using var rig = await Rig.StartAsync();
        var st = await rig.Invite.CreateAsync();
        int port = rig.Invite.ListenerPort!.Value;
        string local = $"http://127.0.0.1:{port}/r/{st.Code}";
        IncomingRequest? req = null;
        rig.Host.IncomingRequestRaised += r => req = r;

        // Edilen taraf dışarı bağlanır; PIN sorulmadan el sıkışma başlar ve karşıda yalnız onay penceresi açılır.
        var d = await rig.Destek.ConnectAsync(local);
        Assert.Equal("connected", d.State);
        await WaitUntil(() => req is not null);
        Assert.Equal("invite", req!.Via);
        await WaitUntil(() => rig.Invite.GetState().State == "waiting-approval" && rig.Destek.State.State == "waiting-approval");
        Assert.Empty(rig.Controllers.Sessions); // onaysız oturum yok

        // Kod tek kullanımlık: aynı adrese ikinci bağlantı reddedilir.
        await Assert.ThrowsAsync<IOException>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/r/{st.Code}"));

        Assert.True(rig.Host.RespondToRequest(req.RequestId, true, Perms.Default));
        await WaitUntil(() => rig.Invite.GetState().State == "active" && rig.Destek.State.State == "active");
        string sid = rig.Invite.GetState().SessionId!;
        Assert.NotNull(rig.Controllers.Get(sid));
        Assert.Equal("invite", rig.Controllers.Get(sid)!.Via);
        Assert.Single(rig.Host.Sessions);

        // Oturum kapanınca tünel + dinleyici kapanır, kod geçersizdir.
        Assert.True(rig.Launcher.Started.TryPeek(out var proc));
        await rig.Controllers.DisconnectAsync(sid);
        await WaitUntil(() => rig.Invite.GetState().State == "closed");
        Assert.True(proc!.Killed);
        Assert.Null(rig.Invite.ListenerPort);
        Assert.False(await CanConnect(port));
        await WaitUntil(() => rig.Host.Sessions.Count == 0 && rig.Destek.State.State == "closed");

        // Kod ikinci kez kullanılamaz.
        var again = await rig.Destek.ConnectAsync(local);
        Assert.Equal("failed", again.State);
        Assert.Empty(rig.Host.Sessions);
    }

    [Fact]
    public async Task Rejected_By_Controlled_Side_Opens_No_Session_And_Closes_Tunnel()
    {
        await using var rig = await Rig.StartAsync();
        var st = await rig.Invite.CreateAsync();
        int port = rig.Invite.ListenerPort!.Value;
        IncomingRequest? req = null;
        rig.Host.IncomingRequestRaised += r => req = r;

        await rig.Destek.ConnectAsync($"http://127.0.0.1:{port}/r/{st.Code}");
        await WaitUntil(() => req is not null);
        rig.Host.RespondToRequest(req!.RequestId, false, Perms.Default);

        await WaitUntil(() => rig.Invite.GetState().State == "failed");
        Assert.Contains("reddedildi", rig.Invite.GetState().Error);
        Assert.Empty(rig.Controllers.Sessions);
        Assert.Empty(rig.Host.Sessions);
        Assert.Null(rig.Invite.ListenerPort);
        Assert.True(rig.Launcher.Started.TryPeek(out var proc) && proc.Killed);
        await WaitUntil(() => rig.Destek.State.State == "failed");
        Assert.Contains("reddettiniz", rig.Destek.State.Error);

        // Reddedilen davetin kodu yeniden denenemez.
        var again = await rig.Destek.ConnectAsync($"http://127.0.0.1:{port}/r/{st.Code}");
        Assert.Equal("failed", again.State);
        Assert.Empty(rig.Host.Sessions);
    }

    [Fact]
    public async Task Handshake_Requires_The_Invite_Code_Not_Any_Password()
    {
        // Yol süzgecini geçmiş bir akışta bile el sıkışma davet koduna bağlıdır: başka kod, geçici ya da kalıcı parola
        // ile karşı taraf onay penceresine hiç ulaşamaz.
        var s = DestekSettings();
        s.PermanentPassword = "KALICI123";
        await using var host = new HostService(s);
        bool prompted = false;
        host.IncomingRequestRaised += _ => prompted = true;
        string code = InviteLink.NewCode();
        foreach (var secret in new[] { OtherCode(code), host.TempPassword, "KALICI123" })
        {
            var (server, client) = await TcpPairAsync();
            var accept = host.AcceptOutboundAsync(server, "127.0.0.1", code, default);
            var connect = SecureChannel.ConnectAsClientAsync(client, secret, null, default);
            await Assert.ThrowsAnyAsync<Exception>(() => accept);
            await Assert.ThrowsAnyAsync<Exception>(() => connect);
            client.Dispose();
        }
        Assert.False(prompted);
        Assert.Empty(host.Sessions);
        Assert.Throws<ArgumentException>(() => { _ = host.AcceptOutboundAsync(Stream.Null, "x", "", default); });
    }

    [Fact]
    public async Task Stolen_Address_Without_Code_Or_With_Wrong_Code_Cannot_Connect()
    {
        await using var rig = await Rig.StartAsync();
        var st = await rig.Invite.CreateAsync();
        int port = rig.Invite.ListenerPort!.Value;
        bool prompted = false;
        rig.Host.IncomingRequestRaised += _ => prompted = true;

        // Kodsuz /r/ adresi davet adresi sayılmaz (hiç bağlanılmaz); doğrudan denense 404.
        await Assert.ThrowsAsync<FormatException>(() => rig.Destek.ConnectAsync($"http://127.0.0.1:{port}/r/"));
        await Assert.ThrowsAsync<IOException>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/r/"));
        await Assert.ThrowsAsync<IOException>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/r/{st.Code}x"));
        // Yanlış kod: Türkçe "geçersiz davet".
        var d = await rig.Destek.ConnectAsync($"http://127.0.0.1:{port}/r/{OtherCode(st.Code!)}");
        Assert.Equal("failed", d.State);
        Assert.Equal(DestekClient.InvalidCodeMessage, d.Error);

        Assert.False(prompted);
        Assert.Empty(rig.Host.Sessions);
        Assert.Equal("waiting", rig.Invite.GetState().State); // gerçek davet hâlâ geçerli
    }

    [Fact]
    public async Task Invite_Expires_And_Listener_Closes()
    {
        await using var rig = await Rig.StartAsync();
        rig.Invite.Ttl = TimeSpan.FromMilliseconds(300);
        var st = await rig.Invite.CreateAsync();
        int port = rig.Invite.ListenerPort!.Value;

        await WaitUntil(() => rig.Invite.GetState().State == "expired");
        Assert.Null(rig.Invite.GetState().Url);
        Assert.Null(rig.Invite.ListenerPort);
        Assert.False(await CanConnect(port));
        Assert.True(rig.Launcher.Started.TryPeek(out var proc) && proc.Killed);

        // Süresi dolan kodla bağlanılamaz.
        var d = await rig.Destek.ConnectAsync($"http://127.0.0.1:{port}/r/{st.Code}");
        Assert.Equal("failed", d.State);
        Assert.Empty(rig.Host.Sessions);
    }

    [Fact]
    public async Task Cancel_While_Waiting_Closes_Listener_And_Process()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Invite.CreateAsync();
        int port = rig.Invite.ListenerPort!.Value;

        var st = await rig.Invite.CancelAsync();
        Assert.Equal("cancelled", st.State);
        Assert.Null(rig.Invite.ListenerPort);
        Assert.False(await CanConnect(port));
        Assert.True(rig.Launcher.Started.TryPeek(out var proc) && proc.Killed);
    }

    [Fact]
    public async Task Destek_Disconnect_During_Approval_Cancels_Prompt()
    {
        await using var rig = await Rig.StartAsync();
        var st = await rig.Invite.CreateAsync();
        string? cancelled = null;
        IncomingRequest? req = null;
        rig.Host.IncomingRequestRaised += r => req = r;
        rig.Host.IncomingRequestCancelled += (id, _) => cancelled = id;
        await rig.Destek.ConnectAsync($"http://127.0.0.1:{rig.Invite.ListenerPort}/r/{st.Code}");
        await WaitUntil(() => req is not null);

        rig.Destek.Disconnect();
        await WaitUntil(() => cancelled == req!.RequestId);
        Assert.False(rig.Host.RespondToRequest(req!.RequestId, true, Perms.Default)); // geç onay işe yaramaz
        await WaitUntil(() => rig.Invite.GetState().State == "failed");
        Assert.Empty(rig.Host.Sessions);
        Assert.Empty(rig.Controllers.Sessions);
    }

    [Fact]
    public async Task Missing_Cloudflared_Reports_Missing_And_Opens_Nothing()
    {
        await using var rig = await Rig.StartAsync(cloudflaredFound: false);
        var st = await rig.Invite.CreateAsync();
        Assert.Equal("missing", st.State);
        Assert.Equal(CloudflaredLocator.InstallUrl, st.InstallUrl);
        Assert.Null(st.Url);
        Assert.Null(rig.Invite.ListenerPort);
        Assert.Empty(rig.Launcher.Started);
    }

    [Fact]
    public async Task Destek_Rejects_Non_Invite_Address_Without_Dialing()
    {
        int dials = 0;
        var host = new HostService(DestekSettings());
        await using var _ = host;
        await using var d = new DestekClient(host, (_, _) => { dials++; throw new IOException("çağrılmamalı"); });
        await Assert.ThrowsAsync<FormatException>(() => d.ConnectAsync("https://abc.trycloudflare.com"));
        await Assert.ThrowsAsync<FormatException>(() => d.ConnectAsync("http://ornek.com/r/abcdefghjkmn"));
        Assert.Equal(0, dials);
        Assert.Equal("idle", d.State.State);
    }

    [Fact]
    public async Task Destek_Host_Never_Listens_And_Always_Asks_Consent()
    {
        var s = DestekSettings();
        s.RequireConsent = false;           // ayar kapalı olsa bile ters bağlantıda onay sorulur
        s.PermanentPassword = "KALICI123";   // kalıcı parola ters bağlantıda kabul edilmez (bkz. Handshake_Requires_The_Invite_Code)
        await using var rig = await Rig.StartAsync(hostSettings: s);
        Assert.False(rig.Host.Listening);

        IncomingRequest? req = null;
        rig.Host.IncomingRequestRaised += r => req = r;
        var st = await rig.Invite.CreateAsync();
        await rig.Destek.ConnectAsync($"http://127.0.0.1:{rig.Invite.ListenerPort}/r/{st.Code}");
        await WaitUntil(() => req is not null);
        Assert.Empty(rig.Host.Sessions); // onay gelmeden oturum yok
        rig.Host.RespondToRequest(req!.RequestId, false, Perms.Default);
        await WaitUntil(() => rig.Invite.GetState().State == "failed");
        Assert.Empty(rig.Host.Sessions);
    }

    // ---- Köprü (UI-API) ----

    [Fact]
    public async Task Bridge_Destek_Mode_Allows_Only_Destek_Commands()
    {
        var host = new HostService(DestekSettings());
        host.Start();
        var controllers = new ControllerManager();
        var destek = new DestekClient(host);
        var config = new Tme.App.AppConfig { HostEnabled = false, AllowLanDiscovery = false, UseRelay = false };
        var bridge = new Tme.App.LocalBridge(AppContext.BaseDirectory, config, host, controllers, null, destek);
        bridge.Start();
        Assert.Contains("mode=destek", bridge.Url);
        await using var ui = await ConsentFlowTests.UiSocket.ConnectAsync($"ws://127.0.0.1:{bridge.Port}/ws?token={bridge.Token}");
        try
        {
            foreach (var cmd in new[] { "client.connect", "share.start", "host.setSettings", "invite.create", "settings.set" })
            {
                int id = await ui.SendAsync(cmd, new { target = "1.2.3.4", password = "x" });
                var r = await ui.WaitReplyAsync(id, TimeSpan.FromSeconds(5));
                Assert.False(r.GetProperty("ok").GetBoolean(), cmd);
            }
            int g = await ui.SendAsync("destek.getState", new { });
            var st = await ui.WaitReplyAsync(g, TimeSpan.FromSeconds(5));
            Assert.Equal("idle", st.GetProperty("result").GetProperty("state").GetString());
            int c = await ui.SendAsync("destek.connect", new { url = "https://abc.trycloudflare.com" });
            var bad = await ui.WaitReplyAsync(c, TimeSpan.FromSeconds(5));
            Assert.False(bad.GetProperty("ok").GetBoolean());
            Assert.Equal(InviteLink.InvalidMessage, bad.GetProperty("error").GetString());
        }
        finally
        {
            await bridge.DisposeAsync();
            await destek.DisposeAsync();
            await controllers.DisposeAsync();
            await host.DisposeAsync();
        }
    }

    // ---- yardımcılar ----

    private static HostSettings DestekSettings() => new()
    {
        Enabled = false, UseRelay = false, AllowLanDiscovery = false, RequireConsent = true, PermanentPassword = null,
        DefaultPerms = new Perms(true, true, false, false, false, false),
    };

    private static string OtherCode(string code) => (code[0] == 'a' ? "b" : "a") + code[1..];

    private static async Task<(Stream Server, Stream Client)> TcpPairAsync()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        var connect = client.ConnectAsync(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
        var server = await listener.AcceptTcpClientAsync();
        await connect;
        listener.Stop();
        return (new RemoteEndpointStream(server.GetStream(), "127.0.0.1"), client.GetStream());
    }

    private static async Task<bool> CanConnect(int port)
    {
        using var c = new TcpClient();
        try { await c.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(2)); return true; }
        catch { return false; }
    }

    private static async Task WaitUntil(Func<bool> cond, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!cond())
        {
            if (DateTime.UtcNow > until) Assert.Fail($"Koşul {seconds} sn içinde sağlanmadı.");
            await Task.Delay(30);
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required HostService Host { get; init; }          // kontrol EDİLEN (Destek) taraf
        public required DestekClient Destek { get; init; }
        public required ControllerManager Controllers { get; init; } // kontrol EDEN taraf
        public required InviteService Invite { get; init; }
        public required FakeLauncher Launcher { get; init; }
        public required List<string> DnsChecked { get; init; }

        public static Task<Rig> StartAsync(bool cloudflaredFound = true, HostSettings? hostSettings = null)
        {
            var launcher = new FakeLauncher { OnStart = p => p.Emit($"2026-10-17T10:00:01Z INF |  {QuickUrl}  |") };
            var locator = cloudflaredFound
                ? new CloudflaredLocator(() => new[] { FakeExe }, p => p == FakeExe)
                : new CloudflaredLocator(() => new[] { @"C:\yok\cloudflared.exe" }, _ => false);
            var controllers = new ControllerManager { HandshakeTimeout = TimeSpan.FromSeconds(20) };
            var dnsChecked = new List<string>();
            var invite = new InviteService(controllers, () => new CloudflaredManager(locator, launcher,
                new CloudflaredOptions { StartTimeout = TimeSpan.FromSeconds(10), RestartBaseDelay = TimeSpan.FromMilliseconds(10) }),
                (h, _) => { lock (dnsChecked) dnsChecked.Add(h); return Task.FromResult(true); });
            var host = new HostService(hostSettings ?? DestekSettings());
            host.Start();
            var destek = new DestekClient(host);
            return Task.FromResult(new Rig { Host = host, Destek = destek, Controllers = controllers, Invite = invite, Launcher = launcher, DnsChecked = dnsChecked });
        }

        public async ValueTask DisposeAsync()
        {
            await Destek.DisposeAsync();
            await Invite.DisposeAsync();
            await Controllers.DisposeAsync();
            await Host.DisposeAsync();
        }
    }
}
