using System.Net;
using System.Net.Sockets;
using Tme.Core.Ether;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Tunnels;

namespace Tme.Core.Tests.Ether;

public class EtherBridgeTests
{
    // ---- Çerçeve yardımcıları ----
    private static readonly byte[] MacA = { 0x02, 0, 0, 0, 0, 0x0A };
    private static readonly byte[] MacB = { 0x02, 0, 0, 0, 0, 0x0B };
    private static readonly byte[] Broadcast = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };

    private static byte[] Frame(byte[] dst, byte[] src, byte marker, int payloadLen = 46)
    {
        var f = new byte[14 + payloadLen];
        dst.CopyTo(f, 0);
        src.CopyTo(f, 6);
        f[12] = 0x08; f[13] = 0x06; // ARP ethertype (ARP/ICMP benzeri)
        for (int i = 14; i < f.Length; i++) f[i] = marker;
        return f;
    }

    private static async Task<byte[]?> TryReadInjected(FakeFrameChannel ch, int ms)
    {
        try { return await ch.ReadInjectedAsync(TimeSpan.FromMilliseconds(ms)); }
        catch (OperationCanceledException) { return null; }
    }

    [Fact]
    public async Task Frame_Flows_Both_Directions_Between_Two_Fake_Endpoints()
    {
        // İki bridge sırt sırta (tünel = doğrudan pipe). A = yerel TAP, B = uzak NIC.
        var devA = new FakeFrameChannel();
        var devB = new FakeFrameChannel();
        await using var bridgeA = new EtherBridgeStream(devA, new EtherStats());
        await using var bridgeB = new EtherBridgeStream(devB, new EtherStats());
        var pump = StreamPump.PumpAsync(bridgeA, bridgeB);

        // A → B
        var up = Frame(MacB, MacA, 0x11);
        devA.Inject(up);
        var atB = await TryReadInjected(devB, 3000);
        Assert.NotNull(atB);
        Assert.Equal(up, atB);

        // B → A
        var down = Frame(MacA, MacB, 0x22);
        devB.Inject(down);
        var atA = await TryReadInjected(devA, 3000);
        Assert.NotNull(atA);
        Assert.Equal(down, atA);
    }

    [Fact]
    public async Task Broadcast_Always_Forwarded()
    {
        var devA = new FakeFrameChannel();
        var devB = new FakeFrameChannel();
        await using var bridgeA = new EtherBridgeStream(devA, new EtherStats());
        await using var bridgeB = new EtherBridgeStream(devB, new EtherStats());
        _ = StreamPump.PumpAsync(bridgeA, bridgeB);

        devA.Inject(Frame(Broadcast, MacA, 0x33));
        var got = await TryReadInjected(devB, 3000);
        Assert.NotNull(got);
    }

    [Fact]
    public async Task Mac_Learning_Suppresses_Device_Local_Unicast()
    {
        var devA = new FakeFrameChannel();
        var devB = new FakeFrameChannel();
        await using var bridgeA = new EtherBridgeStream(devA, new EtherStats());
        await using var bridgeB = new EtherBridgeStream(devB, new EtherStats());
        _ = StreamPump.PumpAsync(bridgeA, bridgeB);

        // MacA'yı cihaz (A) tarafında öğren: kaynak MacA olan bir yayın çerçevesi.
        devA.Inject(Frame(Broadcast, MacA, 0x01));
        Assert.NotNull(await TryReadInjected(devB, 3000));

        // Şimdi hedefi MacA olan unicast çerçeve A'dan gelsin → aynı tarafta, köprüye verilmemeli.
        devA.Inject(Frame(MacA, MacB, 0x02));
        var leaked = await TryReadInjected(devB, 500);
        Assert.Null(leaked);
    }

    [Fact]
    public async Task Loop_Prevention_Drops_Echoed_Injected_Frame()
    {
        // devB promiscuous NIC gibi davranır: enjekte edilen çerçeve okuma tarafına geri yankılanır.
        var devA = new FakeFrameChannel();
        var devB = new FakeFrameChannel { EchoWrites = true };
        await using var bridgeA = new EtherBridgeStream(devA, new EtherStats());
        await using var bridgeB = new EtherBridgeStream(devB, new EtherStats());
        _ = StreamPump.PumpAsync(bridgeA, bridgeB);

        // A → B: bridgeB bunu devB'ye enjekte eder; devB yankılar; bridgeB bu yankıyı ele almalı (A'ya geri dönmemeli).
        var f = Frame(MacB, MacA, 0x44);
        devA.Inject(f);
        Assert.NotNull(await TryReadInjected(devB, 3000)); // B'ye bir kez ulaştı

        // A tarafında, yankının geri dönmüş hali enjekte edilmemeli.
        var back = await TryReadInjected(devA, 600);
        Assert.Null(back);
    }

    // ---- Mux loopback (uçtan uca: HostStreamFactory ether dalı + EtherBridgeClient) ----
    [Fact]
    public async Task Mux_Loopback_Ether_Bridge_Carries_Frames()
    {
        var (host, controller) = await PairAsync();
        await using (host)
        await using (controller)
        {
            var remoteNic = new FakeFrameChannel();
            var nicInfo = new NicInfo { Id = "nic1", Name = "Uzak NIC", Bridgeable = true, Up = true };
            var provider = new FakeNicProvider(nicInfo, () => remoteNic);
            var factory = new HostStreamFactory { AllowEther = () => true, NicProvider = provider };
            host.StreamAcceptHandler = factory.CreateAsync;

            var localTap = new FakeFrameChannel();
            await using var client = new EtherBridgeClient(
                controller, "sess1", _ => Task.FromResult<IFrameChannel>(localTap), emitPeriodicStats: false);

            var st = await client.StartAsync("nic1");
            Assert.Equal("on", st.State);

            // Yerel TAP → uzak NIC
            var up = Frame(MacB, MacA, 0x55);
            localTap.Inject(up);
            var atNic = await TryReadInjected(remoteNic, 5000);
            Assert.NotNull(atNic);
            Assert.Equal(up, atNic);

            // Uzak NIC → yerel TAP
            var down = Frame(MacA, MacB, 0x66);
            remoteNic.Inject(down);
            var atTap = await TryReadInjected(localTap, 5000);
            Assert.NotNull(atTap);
            Assert.Equal(down, atTap);

            var stopped = await client.StopAsync();
            Assert.Equal("off", stopped.State);
        }
    }

    [Fact]
    public async Task HostFactory_Rejects_Ether_Without_Permission()
    {
        var provider = new FakeNicProvider(new NicInfo { Id = "nic1", Name = "x" }, () => new FakeFrameChannel());
        var factory = new HostStreamFactory { AllowEther = () => false, NicProvider = provider };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => factory.CreateAsync(StreamTarget.Ether("nic1"), default));
    }

    [Fact]
    public async Task HostFactory_Rejects_Ether_Without_Driver()
    {
        var factory = new HostStreamFactory { AllowEther = () => true, NicProvider = null };
        await Assert.ThrowsAsync<IOException>(
            () => factory.CreateAsync(StreamTarget.Ether("nic1"), default));
    }

    [Fact]
    public async Task Client_Reports_Error_When_Remote_Rejects()
    {
        var (host, controller) = await PairAsync();
        await using (host)
        await using (controller)
        {
            // Host ether iznini vermez → StreamOpen reddedilir.
            var factory = new HostStreamFactory { AllowEther = () => false, NicProvider = null };
            host.StreamAcceptHandler = factory.CreateAsync;

            var localTap = new FakeFrameChannel();
            await using var client = new EtherBridgeClient(
                controller, "sess1", _ => Task.FromResult<IFrameChannel>(localTap), emitPeriodicStats: false);

            var st = await client.StartAsync("nic1");
            Assert.Equal("error", st.State);
            Assert.NotNull(st.Error);
            Assert.Equal(1, localTap.Disposed); // TAP temizlendi
        }
    }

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
}
