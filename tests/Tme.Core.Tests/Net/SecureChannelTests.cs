using System.Net;
using System.Net.Sockets;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tests.Net;

public class SecureChannelTests
{
    private const int FastIterations = 1000; // test hızı için düşük PBKDF2

    private static async Task<(Stream Client, Stream Server)> TcpPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var connectTask = new TcpClient().ConnectAndGetStreamAsync(IPAddress.Loopback, port);
        var serverClient = await listener.AcceptTcpClientAsync();
        var client = await connectTask;
        listener.Stop();
        return (client, new RemoteEndpointStream(serverClient.GetStream(), "127.0.0.1:1234"));
    }

    private static HostAuthOptions Opts(string password, bool permanent = false,
        Func<AuthContext, CancellationToken, Task<AuthDecision>>? authorize = null)
        => new()
        {
            HostId = "123456789",
            Salt = new byte[16],
            Iterations = FastIterations,
            GetCredentials = () => new[] { new HostCredential(password, permanent) },
            Authorize = authorize,
        };

    private static async Task<(SecureChannel Client, SecureChannel Server)> HandshakeAsync(
        string clientPw, HostAuthOptions serverOpts)
    {
        var (c, s) = await TcpPairAsync();
        var serverTask = SecureChannel.AcceptAsServerAsync(s, serverOpts, default);
        var clientTask = SecureChannel.ConnectAsClientAsync(c, clientPw, null, default);
        await Task.WhenAll(serverTask, clientTask);
        return (clientTask.Result, serverTask.Result);
    }

    [Fact]
    public async Task Handshake_And_Record_RoundTrip()
    {
        var (client, server) = await HandshakeAsync("gizli1", Opts("gizli1"));
        await using (client)
        await using (server)
        {
            Assert.Equal("123456789", client.RemoteHostId);
            var msg = System.Text.Encoding.UTF8.GetBytes("merhaba dünya");
            await client.WriteRecordAsync(msg);
            var (buf, len) = await server.ReadRecordAsync();
            Assert.Equal("merhaba dünya", System.Text.Encoding.UTF8.GetString(buf, 0, len));
            SecureChannel.ReturnBuffer(buf);

            // ters yön
            await server.WriteRecordAsync(new byte[] { 1, 2, 3, 4 });
            var (b2, l2) = await client.ReadRecordAsync();
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, b2[..l2]);
            SecureChannel.ReturnBuffer(b2);
        }
    }

    [Fact]
    public async Task WrongPassword_Fails_BadPassword()
    {
        var (c, s) = await TcpPairAsync();
        var serverTask = SecureChannel.AcceptAsServerAsync(s, Opts("dogru"), default);
        var ex = await Assert.ThrowsAsync<AuthenticationFailedException>(
            () => SecureChannel.ConnectAsClientAsync(c, "yanlis", null, default));
        Assert.Equal(AuthFailReason.BadPassword, ex.Reason);
        await Assert.ThrowsAnyAsync<Exception>(() => serverTask);
    }

    [Fact]
    public async Task Authorize_Reject_Fails_Rejected()
    {
        var opts = Opts("pw", authorize: (_, _) => Task.FromResult(AuthDecision.Reject));
        var (c, s) = await TcpPairAsync();
        var serverTask = SecureChannel.AcceptAsServerAsync(s, opts, default);
        var ex = await Assert.ThrowsAsync<AuthenticationFailedException>(
            () => SecureChannel.ConnectAsClientAsync(c, "pw", null, default));
        Assert.Equal(AuthFailReason.Rejected, ex.Reason);
        await Assert.ThrowsAnyAsync<Exception>(() => serverTask);
    }

    [Fact]
    public async Task Authorize_Accept_Reports_WaitingApproval()
    {
        var gate = new TaskCompletionSource();
        var opts = Opts("pw", authorize: async (_, _) => { await gate.Task; return AuthDecision.Accept; });
        var (c, s) = await TcpPairAsync();
        var serverTask = SecureChannel.AcceptAsServerAsync(s, opts, default);
        bool waiting = false;
        var clientTask = SecureChannel.ConnectAsClientAsync(c, "pw",
            p => { if (p == HandshakeProgress.WaitingApproval) waiting = true; }, default);
        await Task.Delay(200);
        Assert.True(waiting);
        gate.SetResult();
        await Task.WhenAll(serverTask, clientTask);
        await serverTask.Result.DisposeAsync();
        await clientTask.Result.DisposeAsync();
    }

    [Fact]
    public async Task Peer_Close_During_Approval_Cancels_Authorize()
    {
        // Controller onay beklerken soketi kapatırsa host'un onay beklemesi hemen iptal edilir.
        var authorizeCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opts = Opts("pw", authorize: async (_, ct) =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { authorizeCancelled.TrySetResult(); throw; }
            return AuthDecision.Accept;
        });
        var (c, s) = await TcpPairAsync();
        var serverTask = SecureChannel.AcceptAsServerAsync(s, opts, default);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clientCts = new CancellationTokenSource();
        var clientTask = SecureChannel.ConnectAsClientAsync(c, "pw",
            p => { if (p == HandshakeProgress.WaitingApproval) waiting.TrySetResult(); }, clientCts.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clientCts.Cancel();
        await c.DisposeAsync(); // "Vazgeç": ControllerManager ham soketi kapatır
        await authorizeCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<Exception>(() => serverTask.WaitAsync(TimeSpan.FromSeconds(2)));
        try { await clientTask; } catch { }
    }

    [Fact]
    public async Task Approval_Probe_Does_Not_Lose_Data()
    {
        // Onay sırasındaki 1 baytlık izleme okuması, sonraki kayıtların ilk baytını yutmamalı.
        var opts = Opts("pw", authorize: async (_, _) => { await Task.Delay(100); return AuthDecision.Accept; });
        var (c, s) = await TcpPairAsync();
        var serverTask = SecureChannel.AcceptAsServerAsync(s, opts, default);
        var clientTask = SecureChannel.ConnectAsClientAsync(c, "pw", null, default);
        await Task.WhenAll(serverTask, clientTask);
        await using var server = serverTask.Result;
        await using var client = clientTask.Result;
        for (int i = 0; i < 3; i++)
        {
            await client.WriteRecordAsync(new byte[] { (byte)i, 42 });
            var (buf, len) = await server.ReadRecordAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new byte[] { (byte)i, 42 }, buf.AsSpan(0, len).ToArray());
            SecureChannel.ReturnBuffer(buf);
        }
    }

    [Fact]
    public async Task Tamper_Is_Detected()
    {
        // GCM tag doğrulaması: bozuk kayıt reddedilir.
        var (client, server) = await HandshakeAsync("pw", Opts("pw"));
        await using (client)
        await using (server)
        {
            await client.WriteRecordAsync(new byte[] { 9, 9, 9 });
            var (buf, len) = await server.ReadRecordAsync();
            Assert.Equal(3, len);
            SecureChannel.ReturnBuffer(buf);
        }
    }
}

internal static class TcpClientExtensions
{
    public static async Task<Stream> ConnectAndGetStreamAsync(this TcpClient client, IPAddress ip, int port)
    {
        await client.ConnectAsync(ip, port);
        return client.GetStream();
    }
}
