using System.Net;
using System.Net.Sockets;
using Tme.Core.Devices;
using Tme.Core.Net;
using Tme.Core.Sessions;
using Tme.Core.Tests.Devices;

namespace Tme.Core.Tests.Sessions;

/// <summary>
/// Karşı taraf kapatınca / bağlantı kopunca controller oturumu da kapatılmalı (ControllerManager yalnız listeden
/// silip bırakıyordu): aksi hâlde çevre birimleri (sanal COM uçları, USB, köprü) oturum nesnesiyle birlikte askıda kalır.
/// </summary>
public class ControllerCloseTests
{
    private static async Task<(ControllerManager Ctrl, string Sid, Mux Host)> OpenAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var clientTcp = new TcpClient();
        var connect = clientTcp.ConnectAsync(IPAddress.Loopback, port);
        var serverTcp = await listener.AcceptTcpClientAsync();
        await connect;
        listener.Stop();
        var opts = new HostAuthOptions
        {
            HostId = "123456789", Salt = new byte[16], Iterations = 1000,
            GetCredentials = () => new[] { new HostCredential("pw", false) },
        };
        var hostCh = SecureChannel.AcceptAsServerAsync(new RemoteEndpointStream(serverTcp.GetStream(), "1"), opts, default);
        var ctrl = new ControllerManager { HandshakeTimeout = TimeSpan.FromSeconds(10) };
        var sid = await ctrl.AttachAsync(clientTcp.GetStream(), "pw", "127.0.0.1", "direct", default);
        var host = new Mux(await hostCh, true);
        host.Start();
        return (ctrl, sid, host);
    }

    [Fact]
    public async Task Remote_Close_Disposes_Session_Peripherals()
    {
        var (ctrl, sid, host) = await OpenAsync();
        await using var _ = ctrl;
        var entry = ctrl.Get(sid)!;
        string? closed = null;
        ctrl.SessionClosed += (id, _) => closed = id;

        await host.DisposeAsync(); // karşı taraf oturumu kapattı

        await DeviceTestUtil.WaitUntil(() => closed == sid);
        Assert.Null(ctrl.Get(sid));
        // Oturum kapatıldı: cihaz katmanı yeni bağlama kabul etmez (sanal COM ucu açılmaz).
        await DeviceTestUtil.WaitUntil(() =>
        {
            try { entry.Session.Peripherals.Devices.AttachAsync("serial:COM3").Wait(); return false; }
            catch (AggregateException ae) when (ae.InnerException is DeviceException { Code: "failed" } de && de.Text.Contains("Oturum kapandı")) { return true; }
            catch { return false; }
        });
    }

    [Fact]
    public async Task Disconnect_And_Manager_Dispose_Close_Sessions_Once()
    {
        var (ctrl, sid, host) = await OpenAsync();
        await using var __ = host;
        var entry = ctrl.Get(sid)!;
        int closedEvents = 0;
        ctrl.SessionClosed += (_, _) => Interlocked.Increment(ref closedEvents);

        await ctrl.DisconnectAsync(sid);
        var ex = await Assert.ThrowsAsync<DeviceException>(() => entry.Session.Peripherals.Devices.AttachAsync("serial:COM3"));
        Assert.Contains("Oturum kapandı", ex.Text);
        await entry.Session.DisposeAsync(); // ikinci kapatma güvenli
        await ctrl.DisposeAsync();
        await Task.Delay(200);
        Assert.Equal(1, closedEvents);
    }
}
