using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tests.Net;

public class RelayTests
{
    [Fact]
    public async Task EndToEnd_Over_Relay()
    {
        using var serverCts = new CancellationTokenSource();
        var relay = new Tme.Relay.RelayServer(0);
        var relayTask = relay.RunAsync(serverCts.Token);
        int port = await relay.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        string relayAddr = $"127.0.0.1:{port}";
        const string hostId = "987654321";

        // Host tarafı: relay'e kayıt ol, gelen bağlantıda sunucu el sıkışması yap
        var channelReady = new TaskCompletionSource<SecureChannel>();
        await using var hostClient = new RelayHostClient(relayAddr, hostId)
        {
            IncomingConnection = async (raw, _) =>
            {
                var opts = new HostAuthOptions
                {
                    HostId = hostId,
                    Salt = new byte[16],
                    Iterations = 1000,
                    GetCredentials = () => new[] { new HostCredential("sifre", false) },
                };
                var ch = await SecureChannel.AcceptAsServerAsync(raw, opts, default);
                channelReady.TrySetResult(ch);
                // Bir kayıt al, echo et
                var (buf, len) = await ch.ReadRecordAsync();
                await ch.WriteRecordAsync(buf.AsMemory(0, len));
                SecureChannel.ReturnBuffer(buf);
                await Task.Delay(500);
            },
        };
        hostClient.Start();

        // Kayıt olana kadar bekle
        var connectedTcs = new TaskCompletionSource();
        hostClient.ConnectionChanged += c => { if (c) connectedTcs.TrySetResult(); };
        if (hostClient.IsConnected) connectedTcs.TrySetResult();
        await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Controller tarafı: relay üzerinden bağlan
        var raw = await RelayConnector.ConnectAsync(relayAddr, hostId).WaitAsync(TimeSpan.FromSeconds(10));
        await using var client = await SecureChannel.ConnectAsClientAsync(raw, "sifre", null, default)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(hostId, client.RemoteHostId);
        var payload = System.Text.Encoding.UTF8.GetBytes("relay üzerinden merhaba");
        await client.WriteRecordAsync(payload);
        var (b, l) = await client.ReadRecordAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("relay üzerinden merhaba", System.Text.Encoding.UTF8.GetString(b, 0, l));
        SecureChannel.ReturnBuffer(b);

        serverCts.Cancel();
        try { await relayTask; } catch { }
    }

    [Fact]
    public async Task Offline_Target_Fails()
    {
        using var serverCts = new CancellationTokenSource();
        var relay = new Tme.Relay.RelayServer(0);
        var relayTask = relay.RunAsync(serverCts.Token);
        int port = await relay.Ready.WaitAsync(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<RelayException>(
            () => RelayConnector.ConnectAsync($"127.0.0.1:{port}", "111111111"));
        Assert.Contains("çevrimdışı", ex.Message);

        serverCts.Cancel();
        try { await relayTask; } catch { }
    }

    [Fact]
    public async Task Relay_Wrong_Passwords_Lock_Per_Controller_Ip()
    {
        // Relay incoming.ip ile controller IP'sini iletir; host throttle anahtarı bağlantı başına değil IP başınadır.
        using var serverCts = new CancellationTokenSource();
        var relay = new Tme.Relay.RelayServer(0);
        var relayTask = relay.RunAsync(serverCts.Token);
        int port = await relay.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        const string hostId = "555666777";
        var throttle = new AuthThrottle { MaxFailures = 3, FailureDelay = TimeSpan.Zero };
        var labels = new System.Collections.Concurrent.ConcurrentQueue<string>();

        await using var hostClient = new RelayHostClient($"127.0.0.1:{port}", hostId)
        {
            IncomingConnection = async (raw, _) =>
            {
                labels.Enqueue(((RemoteEndpointStream)raw).RemoteEndPoint);
                var opts = new HostAuthOptions
                {
                    HostId = hostId,
                    Salt = new byte[16],
                    Iterations = 1000,
                    Throttle = throttle,
                    GetCredentials = () => new[] { new HostCredential("dogru", false) },
                };
                try { await using var ch = await SecureChannel.AcceptAsServerAsync(raw, opts, default); }
                catch { await raw.DisposeAsync(); }
            },
        };
        var connectedTcs = new TaskCompletionSource();
        hostClient.ConnectionChanged += c => { if (c) connectedTcs.TrySetResult(); };
        hostClient.Start();
        if (hostClient.IsConnected) connectedTcs.TrySetResult();
        await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        async Task<AuthFailReason?> Attempt(string relayAddr, string password)
        {
            var raw = await RelayConnector.ConnectAsync(relayAddr, hostId).WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                await using var ch = await SecureChannel.ConnectAsClientAsync(raw, password, null, default).WaitAsync(TimeSpan.FromSeconds(10));
                return null;
            }
            catch (AuthenticationFailedException ex) { return ex.Reason; }
            finally { await raw.DisposeAsync(); }
        }

        string v4 = $"127.0.0.1:{port}";
        Assert.Equal(AuthFailReason.BadPassword, await Attempt(v4, "yanlis"));
        Assert.Equal(AuthFailReason.BadPassword, await Attempt(v4, "yanlis"));
        Assert.Equal(AuthFailReason.Locked, await Attempt(v4, "yanlis")); // 3. hata kilitler
        // Aynı IP: doğru parola bile kilide takılır.
        Assert.Equal(AuthFailReason.Locked, await Attempt(v4, "dogru"));
        Assert.All(labels, l => Assert.Equal("relay/127.0.0.1", l));

        // Farklı IP (::1) etkilenmez.
        Assert.Null(await Attempt($"[::1]:{port}", "dogru"));
        Assert.Contains("relay/::1", labels);

        serverCts.Cancel();
        try { await relayTask; } catch { }
    }

    [Fact]
    public void Incoming_Label_Falls_Back_To_Shared_Key_Without_Ip()
    {
        Assert.Equal("relay/198.51.100.4", RelayProto.IncomingLabel("198.51.100.4"));
        Assert.Equal("relay/10.1.2.3", RelayProto.IncomingLabel("::ffff:10.1.2.3"));
        Assert.Equal("relay", RelayProto.IncomingLabel(null));      // eski relay: ip alanı yok
        Assert.Equal("relay", RelayProto.IncomingLabel("bozuk"));
        Assert.Equal(AuthThrottle.SharedRelayKey, SecureChannel.ThrottleKey(RelayProto.IncomingLabel(null)));
    }

    [Fact]
    public void Shared_Relay_Key_Never_Locks_But_Rate_Limits_After_Consecutive_Failures()
    {
        var t = new AuthThrottle { MaxFailures = 5, FailureDelay = TimeSpan.FromSeconds(1), MaxSharedDelay = TimeSpan.FromSeconds(8) };
        string k = AuthThrottle.SharedRelayKey;
        for (int i = 0; i < 4; i++) { Assert.Equal(TimeSpan.Zero, t.ReserveAttempt(k)); Assert.False(t.RegisterFailure(k)); }
        Assert.Equal(TimeSpan.Zero, t.ReserveAttempt(k)); // 5. deneme serbest
        Assert.False(t.RegisterFailure(k));               // 5 art arda hata: kilit yok
        Assert.False(t.IsLocked(k));

        // 6. deneme ~1 sn, eşzamanlı 7. deneme onun ardına (~2 sn) dizilir: küresel sınır.
        var d1 = t.ReserveAttempt(k);
        var d2 = t.ReserveAttempt(k);
        Assert.InRange(d1.TotalMilliseconds, 900, 1100);
        Assert.InRange(d2.TotalMilliseconds, 1900, 2100);

        // Gecikme her hatada ikiye katlanır, üst sınırda durur.
        var fresh = new AuthThrottle { MaxFailures = 5, FailureDelay = TimeSpan.FromSeconds(1), MaxSharedDelay = TimeSpan.FromSeconds(8) };
        for (int i = 0; i < 6; i++) fresh.RegisterFailure(k);
        Assert.InRange(fresh.ReserveAttempt(k).TotalMilliseconds, 1900, 2100);
        var capped = new AuthThrottle { MaxFailures = 5, FailureDelay = TimeSpan.FromSeconds(1), MaxSharedDelay = TimeSpan.FromSeconds(8) };
        for (int i = 0; i < 20; i++) capped.RegisterFailure(k);
        Assert.InRange(capped.ReserveAttempt(k).TotalMilliseconds, 7900, 8100);

        // Başarı sayacı sıfırlar; IP anahtarları eski kilit mantığında kalır.
        t.RegisterSuccess(k);
        Assert.Equal(TimeSpan.Zero, t.ReserveAttempt(k));
        Assert.Equal(TimeSpan.Zero, t.ReserveAttempt("203.0.113.1"));
    }
}
