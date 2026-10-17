using System.Text.Json;
using Tme.Core.Devices;
using Tme.Core.Ether;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Sessions;
using Tme.Core.Tests.Devices;
using Tme.Core.Tests.Ether;
using EtherDriverInfo = Tme.Core.Ether.DriverInfo;
using EtherDriverStatus = Tme.Core.Ether.DriverStatus;

namespace Tme.Core.Tests.Sessions;

/// <summary>
/// Oturum düzeyi bağlantı: HostPeripherals (host) ↔ ControllerPeripherals (controller) gerçek Mux loopback üzerinde,
/// sürücüsüz sahte kanallarla. İzin verilmeyen ether/usb stream'leri reddedilmeli; verilince uçtan uca çalışmalı.
/// </summary>
public class PeripheralWiringTests
{
    private static readonly NicInfo Nic = new()
    {
        Id = @"\Device\NPF_{TEST}", Name = "Ethernet", Description = "Test NIC", Mac = "02:00:00:00:00:0B", Up = true,
    };

    private static EtherDriverInfo TapOk() => new() { Id = "tap", Name = "TAP", Side = "local", Status = EtherDriverStatus.Ok };

    private static byte[] BroadcastFrame(byte marker)
    {
        var f = new byte[60];
        for (int i = 0; i < 6; i++) f[i] = 0xFF;
        f[6] = 0x02; f[11] = 0x0A;
        f[12] = 0x08; f[13] = 0x06;
        for (int i = 14; i < f.Length; i++) f[i] = marker;
        return f;
    }

    private static DeviceHostService FakeDeviceHost(Mux host, Perms perms, FakeSerialEndpoint device) => new(
        host, () => perms.Serial, () => perms.Usb,
        new DeviceInventory(new FakeDeviceSource
        {
            Devices =
            [
                new HostDevice { DeviceId = "serial:COM3", Kind = "serial", Port = "COM3", Name = "COM3" },
                new HostDevice { DeviceId = "usb:1-3", Kind = "usb", BusId = "1-3", Name = "FTDI", Vid = "0403", Pid = "6001" },
            ],
        }, TimeSpan.FromHours(1)),
        new SerialBridgeHost(() => perms.Serial, (_, _) => device),
        new UsbIpHost(() => perms.Usb, new FakeUsbIpBackend()));

    private static VirtualComManager FakeVcom()
    {
        const string dir = @"C:\Program Files\com0com";
        var probe = new FakeProbe();
        probe.Services.Add("com0com");
        probe.Registry[@"SOFTWARE\com0com|Install_Dir"] = dir;
        probe.Files.Add(Path.Combine(dir, "setupc.exe"));
        var runner = new FakeRunner { Handler = a => a == "list" ? (0, "       CNCA0 PortName=COM10\r\n       CNCB0 PortName=-\r\n") : (1, "?") };
        return new VirtualComManager(probe, runner, () => ["COM1", "COM10"]);
    }

    [Fact]
    public async Task Ether_And_Usb_Streams_Are_Rejected_Without_Permission()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            // Tünel izni var (kabul işleyicisi takılı) ama ether/usb yok.
            var perms = new Perms(true, true, true, false);
            var remoteNic = new FakeFrameChannel();
            await using var hp = new HostPeripherals(host, host, perms, new FakeNicProvider(Nic, () => remoteNic),
                FakeDeviceHost(host, perms, new FakeSerialEndpoint()));
            hp.Start();

            var ex = await Assert.ThrowsAsync<StreamOpenException>(() => controller.OpenStreamAsync(StreamTarget.Ether(Nic.Id)));
            Assert.Contains("izni yok", ex.Message);
            var ux = await Assert.ThrowsAsync<StreamOpenException>(() => controller.OpenStreamAsync(StreamTarget.UsbIp("1-3")));
            Assert.Equal("permission-denied", DeviceException.FromWire(ux.Message).Code);
            Assert.Empty(hp.ActiveEther);
            Assert.Equal(0, remoteNic.Disposed); // NIC hiç açılmadı

            // Envanter: izin yoksa NIC listesi sızmaz.
            Assert.False(hp.BuildEtherInventory().Allowed);
            Assert.Empty(hp.BuildEtherInventory().Nics);

            // Controller tarafı: köprü açma isteği reddedilir (çökme yok).
            await using var cp = new ControllerPeripherals("s1", controller, controller,
                _ => Task.FromResult<IFrameChannel>(new FakeFrameChannel()), TapOk,
                new DeviceClient("s1", controller, controller, FakeVcom(), new FakeVhci()), emitPeriodicEtherStats: false);
            var updates = new List<EtherState>();
            cp.EtherUpdated += s => { lock (updates) updates.Add(s); };
            await cp.RequestEtherInventoryAsync();
            await DeviceTestUtil.WaitUntil(() => { lock (updates) return updates.Any(u => u.Drivers.Any(d => d.Id == "npcap" && d.Status == "unsupported")); });
            Assert.Throws<InvalidOperationException>(() => cp.EnableEther(Nic.Id));
        }
    }

    [Fact]
    public async Task No_Stream_Permissions_Rejects_Everything()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            await using var hp = new HostPeripherals(host, host, Perms.ViewOnly, new FakeNicProvider(Nic, () => new FakeFrameChannel()),
                FakeDeviceHost(host, Perms.ViewOnly, new FakeSerialEndpoint()));
            hp.Start();
            Assert.Null(host.StreamAcceptHandler);
            await Assert.ThrowsAsync<StreamOpenException>(() => controller.OpenStreamAsync(StreamTarget.Ether(Nic.Id)));
        }
    }

    [Fact]
    public async Task Ether_Bridge_Works_End_To_End_When_Permitted_And_Shows_Indicator()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var perms = new Perms(true, true, false, false, Ether: true);
            var remoteNic = new FakeFrameChannel();
            await using var hp = new HostPeripherals(host, host, perms, new FakeNicProvider(Nic, () => remoteNic),
                FakeDeviceHost(host, perms, new FakeSerialEndpoint()));
            int activeChanges = 0;
            hp.ActiveChanged += () => Interlocked.Increment(ref activeChanges);
            hp.Start();

            var localTap = new FakeFrameChannel();
            await using var cp = new ControllerPeripherals("s1", controller, controller,
                _ => Task.FromResult<IFrameChannel>(localTap), TapOk,
                new DeviceClient("s1", controller, controller, FakeVcom(), new FakeVhci()), emitPeriodicEtherStats: false);
            var updates = new List<EtherState>();
            cp.EtherUpdated += s => { lock (updates) updates.Add(s); };

            // Uzak NIC listesi + sürücü durumları controller'a taşınır.
            var st0 = await cp.GetEtherStateAsync();
            Assert.Equal("s1", st0.SessionId);
            await DeviceTestUtil.WaitUntil(() => cp.EtherBridge.Current.Nics.Count == 1);
            var st = cp.EtherBridge.Current;
            Assert.Equal(Nic.Id, st.Nics[0].Id);
            Assert.Contains(st.Drivers, d => d.Id == "tap" && d.Side == "local" && d.Status == "ok");
            Assert.Contains(st.Drivers, d => d.Id == "npcap" && d.Side == "remote" && d.Status == "ok");

            var started = cp.EnableEther(Nic.Id);
            Assert.Contains(started.State, new[] { "starting", "on" });
            await DeviceTestUtil.WaitUntil(() => cp.EtherBridge.Current.State == "on");
            await DeviceTestUtil.WaitUntil(() => hp.ActiveEther.Count == 1);
            Assert.Equal("Ethernet", hp.ActiveEther[0].Name);
            Assert.True(activeChanges >= 1);

            // Yerel TAP → uzak NIC ve geri.
            var up = BroadcastFrame(0x11);
            localTap.Inject(up);
            Assert.Equal(up, await remoteNic.ReadInjectedAsync(TimeSpan.FromSeconds(5)));
            var down = BroadcastFrame(0x22);
            down[11] = 0x0B;
            remoteNic.Inject(down);
            Assert.Equal(down, await localTap.ReadInjectedAsync(TimeSpan.FromSeconds(5)));

            var off = await cp.DisableEtherAsync();
            Assert.Equal("off", off.State);
            await DeviceTestUtil.WaitUntil(() => hp.ActiveEther.Count == 0);
        }
    }

    [Fact]
    public async Task Usb_And_Serial_Work_Through_Commands_When_Permitted()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var perms = new Perms(true, true, false, true, Usb: true);
            var device = new FakeSerialEndpoint();
            await using var hp = new HostPeripherals(host, host, perms, null, FakeDeviceHost(host, perms, device));
            hp.Start();

            var app = new FakeSerialEndpoint();
            var vhci = new FakeVhci();
            await using var cp = new ControllerPeripherals("s1", controller, controller,
                _ => Task.FromResult<IFrameChannel>(new FakeFrameChannel()), TapOk,
                new DeviceClient("s1", controller, controller, FakeVcom(), vhci, _ => app), emitPeriodicEtherStats: false);
            var cmds = new PeripheralCommands(id => id is null or "s1" ? cp : null);
            DeviceState? last = null;
            cp.DevicesUpdated += s => last = s;

            var list = (DeviceState)(await cmds.RunAsync("device.list", Args(new { sessionId = "s1" })))!;
            Assert.Equal("s1", list.SessionId);
            await DeviceTestUtil.WaitUntil(() => last?.Devices.Count == 2);

            // USB: host'ta (sahte) usbipd var → aktarılır; host göstergesinde görünür.
            var usb = (Device?)await cmds.RunAsync("device.attach", Args(new { sessionId = "s1", deviceId = "usb:1-3" }));
            Assert.NotNull(usb);
            await DeviceTestUtil.WaitUntil(() => cp.Devices.GetDevice("usb:1-3")?.State == DeviceStates.Attached);
            Assert.Equal(-104, vhci.UnlinkReply!.Status);
            await DeviceTestUtil.WaitUntil(() => hp.ActiveDevices.Any(d => d.Kind == "usb"));

            // Seri: sessionId'siz (tek oturum) — yerel sanal COM'a bağlanır.
            await cmds.RunAsync("device.attach", Args(new { deviceId = "serial:COM3", localPort = (string?)null }));
            await DeviceTestUtil.WaitUntil(() => cp.Devices.GetDevice("serial:COM3")?.State == DeviceStates.Attached);
            Assert.Equal("COM10", cp.Devices.GetDevice("serial:COM3")!.LocalPort);
            app.Emit("AT\r"u8.ToArray());
            await DeviceTestUtil.WaitUntil(() => device.Received.Length == 3);
            await DeviceTestUtil.WaitUntil(() => hp.ActiveDevices.Any(d => d.Kind == "serial"));

            await cmds.RunAsync("device.detach", Args(new { sessionId = "s1", deviceId = "serial:COM3" }));
            await DeviceTestUtil.WaitUntil(() => cp.Devices.GetDevice("serial:COM3")?.State == DeviceStates.Available);
            await DeviceTestUtil.WaitUntil(() => hp.ActiveDevices.All(d => d.Kind != "serial"));
        }
    }

    [Fact]
    public async Task Commands_Report_Turkish_Errors_And_Never_Install_Drivers()
    {
        var cmds = new PeripheralCommands(_ => null, id => id == "vcom"
            ? new DriverInstallInfo("vcom", "Sanal COM (com0com)", "local", "missing", "com0com kurun.", "https://example.invalid/c0c")
            : id == "npcap" ? new DriverInstallInfo("npcap", "Npcap", "remote", "missing", "Uzakta kurun.", null) : null);

        var e1 = await Assert.ThrowsAsync<InvalidOperationException>(() => cmds.RunAsync("ether.getState", Args(new { })));
        Assert.Equal("Oturum belirtilmedi.", e1.Message);
        var e2 = await Assert.ThrowsAsync<InvalidOperationException>(() => cmds.RunAsync("device.list", Args(new { sessionId = "x" })));
        Assert.Equal("Oturum bulunamadı.", e2.Message);
        var e3 = await Assert.ThrowsAsync<InvalidOperationException>(() => cmds.RunAsync("device.installDriver", Args(new { driverId = "zzz" })));
        Assert.Contains("Bilinmeyen sürücü", e3.Message);

        var r = JsonSerializer.SerializeToElement(await cmds.RunAsync("device.installDriver", Args(new { driverId = "vcom" })));
        Assert.False(r.GetProperty("installed").GetBoolean());
        Assert.True(r.GetProperty("manual").GetBoolean());
        Assert.Equal("com0com kurun.", r.GetProperty("installHint").GetString());
        Assert.Contains("Elle kurun", r.GetProperty("message").GetString());
        var rr = JsonSerializer.SerializeToElement(await cmds.RunAsync("device.installDriver", Args(new { driverId = "npcap" })));
        Assert.Contains("uzak bilgisayarda", rr.GetProperty("message").GetString());

        Assert.True(PeripheralCommands.Handles("ether.enable"));
        Assert.False(PeripheralCommands.Handles("client.connect"));
    }

    [Fact]
    public void Perms_Json_Uses_Ui_Names_And_Missing_Fields_Are_False()
    {
        var p = JsonSerializer.Deserialize<Perms>("""{"view":true,"input":true,"tunnel":true,"serial":true}""")!;
        Assert.False(p.Ether);
        Assert.False(p.Usb);
        var json = JsonSerializer.SerializeToElement(new Perms(true, false, false, true, true, true));
        foreach (var n in new[] { "view", "input", "tunnel", "serial", "ether", "usb" }) Assert.True(json.TryGetProperty(n, out _), n);
        Assert.True(JsonSerializer.Deserialize<Perms>("""{"ether":true,"usb":true}""")!.Ether);
        Assert.False(new HostSettings().DefaultPerms.Ether);
        Assert.False(new HostSettings().DefaultPerms.Usb);
    }

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);
}
