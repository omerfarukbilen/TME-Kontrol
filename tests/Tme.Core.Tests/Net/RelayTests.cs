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
}
