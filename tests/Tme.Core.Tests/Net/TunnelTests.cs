using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Tunnels;

namespace Tme.Core.Tests.Net;

public class TunnelTests
{
    private static async Task<(Mux Host, Mux Controller)> PairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var opts = new HostAuthOptions
        {
            HostId = "123456789", Salt = new byte[16], Iterations = 1000,
            GetCredentials = () => new[] { new HostCredential("pw", false) },
        };
        var clientTcp = new TcpClient();
        var connect = clientTcp.ConnectAsync(IPAddress.Loopback, port);
        var serverTcp = await listener.AcceptTcpClientAsync();
        await connect;
        listener.Stop();
        var hostCh = SecureChannel.AcceptAsServerAsync(new RemoteEndpointStream(serverTcp.GetStream(), "1"), opts, default);
        var ctrlCh = SecureChannel.ConnectAsClientAsync(clientTcp.GetStream(), "pw", null, default);
        await Task.WhenAll(hostCh, ctrlCh);
        var host = new Mux(hostCh.Result, true);
        var controller = new Mux(ctrlCh.Result, false);
        host.Start(); controller.Start();
        return (host, controller);
    }

    [Fact]
    public async Task Tcp_Tunnel_Reaches_Real_Server()
    {
        // Gerçek bir TCP echo sunucusu (uzak LAN'daki bir servisi temsil eder)
        var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        int echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        var echoTask = Task.Run(async () =>
        {
            var c = await echo.AcceptTcpClientAsync();
            var ns = c.GetStream();
            var buf = new byte[4096];
            int n;
            while ((n = await ns.ReadAsync(buf)) > 0) await ns.WriteAsync(buf.AsMemory(0, n));
        });

        var (host, controller) = await PairAsync();
        await using (host)
        await using (controller)
        {
            // Host: gelen stream'leri gerçek hedefe bağla
            var factory = new HostStreamFactory();
            host.StreamAcceptHandler = factory.CreateAsync;

            await using var tunnels = new TunnelManager(controller);
            var info = tunnels.Create(new TunnelSpec
            {
                Kind = "tcp", LocalPort = 0, RemoteHost = "127.0.0.1", RemotePort = echoPort,
            });
            Assert.Equal("listening", info.State);

            // TunnelManager LocalPort=0 verdiğimizde gerçek portu bilmemiz gerek; dinleyici portunu al
            // (Create senkron başlattığı için Info'da localPort 0 kaldı; gerçek portu listener'dan okuyalım)
            int localPort = GetListenerPort(tunnels, info.TunnelId);

            using var app = new TcpClient();
            await app.ConnectAsync(IPAddress.Loopback, localPort);
            var appStream = app.GetStream();
            var payload = RandomNumberGenerator.GetBytes(256 * 1024);
            await appStream.WriteAsync(payload);

            var back = new byte[payload.Length];
            int off = 0;
            while (off < back.Length)
            {
                int r = await appStream.ReadAsync(back.AsMemory(off)).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
                if (r == 0) break;
                off += r;
            }
            Assert.Equal(payload.Length, off);
            Assert.True(payload.AsSpan().SequenceEqual(back));
        }
        echo.Stop();
    }

    [Fact]
    public async Task Socks5_Tunnel_Connects()
    {
        var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        int echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            var c = await echo.AcceptTcpClientAsync();
            var ns = c.GetStream();
            var buf = new byte[1024];
            int n;
            while ((n = await ns.ReadAsync(buf)) > 0) await ns.WriteAsync(buf.AsMemory(0, n));
        });

        var (host, controller) = await PairAsync();
        await using (host)
        await using (controller)
        {
            host.StreamAcceptHandler = new HostStreamFactory().CreateAsync;
            await using var tunnels = new TunnelManager(controller);
            var info = tunnels.Create(new TunnelSpec { Kind = "socks", LocalPort = 0 });
            int localPort = GetListenerPort(tunnels, info.TunnelId);

            using var app = new TcpClient();
            await app.ConnectAsync(IPAddress.Loopback, localPort);
            var s = app.GetStream();
            // SOCKS5 greeting
            await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
            var greet = new byte[2];
            await s.ReadExactlyAsync(greet);
            Assert.Equal(new byte[] { 0x05, 0x00 }, greet);
            // CONNECT 127.0.0.1:echoPort
            var req = new byte[] { 0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1, (byte)(echoPort >> 8), (byte)(echoPort & 0xFF) };
            await s.WriteAsync(req);
            var reply = new byte[10];
            await s.ReadExactlyAsync(reply);
            Assert.Equal(0x00, reply[1]); // başarı

            await s.WriteAsync(new byte[] { 1, 2, 3, 4, 5 });
            var back = new byte[5];
            await s.ReadExactlyAsync(back).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, back);
        }
        echo.Stop();
    }

    // TunnelManager LocalPort=0 ile gerçek portu açar; reflection yerine yeni bir tünel için
    // sabit port kullanmak yerine listener'ı yansımayla okuyoruz.
    private static int GetListenerPort(TunnelManager mgr, string tunnelId)
    {
        var tunnels = typeof(TunnelManager).GetField("_tunnels",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(mgr)!;
        var dict = (System.Collections.IDictionary)tunnels;
        var rt = dict[tunnelId]!;
        var listener = (TcpListener)rt.GetType().GetField("Listener",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!.GetValue(rt)!;
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
