using System.Text.Json;
using Tme.Core.Devices;
using Tme.Core.Tunnels;

namespace Tme.Core.Tests.Devices;

public class DeviceManagementTests
{
    private const string SetupcDir = @"C:\Program Files\com0com";
    private const string SetupcList = """
               CNCA0 PortName=COM10,EmuBR=yes
               CNCB0 PortName=-
               CNCA1 PortName=-
               CNCB1 PortName=-
        """;

    private static (VirtualComManager Vcom, FakeRunner Runner) MakeVcom(string listOutput = SetupcList, string[]? existing = null)
    {
        var probe = new FakeProbe();
        probe.Services.Add("com0com");
        probe.Registry[@"SOFTWARE\com0com|Install_Dir"] = SetupcDir;
        probe.Files.Add(Path.Combine(SetupcDir, "setupc.exe"));
        var runner = new FakeRunner { Handler = args => args == "list" ? (0, listOutput) : (1, "?") };
        return (new VirtualComManager(probe, runner, () => existing ?? ["COM1", "COM10"]), runner);
    }

    [Fact]
    public void Setupc_List_Is_Parsed()
    {
        var pairs = VirtualComManager.ParseList(SetupcList);
        Assert.Equal(2, pairs.Count);
        Assert.Equal("COM10", pairs[0].AppPort);
        Assert.Equal(@"\\.\CNCB0", pairs[0].PeerDevicePath);
        Assert.Equal("CNCA1", pairs[1].AppPort);
    }

    [Fact]
    public void Vcom_Driver_Missing_Gives_Install_Hint()
    {
        var st = new VirtualComManager(new FakeProbe(), new FakeRunner()).GetDriverStatus();
        Assert.Equal(DriverStatus.Missing, st.Status);
        Assert.Equal("local", st.Side);
        Assert.False(string.IsNullOrEmpty(st.InstallHint));
        Assert.Equal(DriverStatus.Ok, MakeVcom().Vcom.GetDriverStatus().Status);
    }

    [Fact]
    public async Task Lease_Reuses_Free_Pair_Then_Creates_New_One()
    {
        var (vcom, runner) = MakeVcom();
        var p1 = await vcom.LeasePairAsync(null);
        Assert.Equal("COM10", p1.AppPort);

        runner.Handler = args => args switch
        {
            "list" => (0, SetupcList),
            "install PortName=COM11 -" => (0, "       CNCA2 PortName=COM11\r\n       CNCB2 PortName=-\r\n"),
            _ => (1, "beklenmeyen"),
        };
        var p2 = await vcom.LeasePairAsync(null);
        Assert.Equal("COM11", p2.AppPort);
        Assert.Contains("install PortName=COM11 -", runner.Calls);

        // Kiralı çift tekrar istenirse meşgul
        var ex = await Assert.ThrowsAsync<DeviceException>(() => vcom.LeasePairAsync("COM10"));
        Assert.Equal("busy", ex.Code);
        vcom.Release(p1);
        Assert.Equal("COM10", (await vcom.LeasePairAsync("COM10")).AppPort);
    }

    [Fact]
    public void Usbipd_List_And_Usbip_Attach_Output_Are_Parsed()
    {
        const string output = """
            Connected:
            BUSID  VID:PID    DEVICE                                                        STATE
            1-3    0403:6001  USB Serial Converter                                          Not shared
            2-1    046d:c52b  USB Input Device, Logitech USB Input Device                   Shared
            2-4    1a86:7523  USB-SERIAL CH340 (COM5)                                       Attached

            Persisted:
            GUID                                  DEVICE
            """;
        var list = UsbipdWinBackend.ParseList(output);
        Assert.Equal(3, list.Count);
        Assert.Equal(("1-3", "0403", "6001", "USB Serial Converter", "Not shared"), list[0]);
        Assert.Equal("046D", list[1].Vid);
        Assert.Equal("Attached", list[2].State);
        Assert.Equal(3, UsbipWin2Vhci.ParseAttachPort("succesfully attached to port 3"));
    }

    [Fact]
    public void Real_Detection_Is_Read_Only_And_Does_Not_Throw()
    {
        // Yalnız SetupAPI/registry okur; port açmaz, sürücü kurmaz.
        var list = new SetupApiDeviceSource().Enumerate();
        Assert.All(list, d => Assert.True(d.Kind is "serial" or "usb"));
        Assert.Contains(new VirtualComManager().GetDriverStatus().Status, new[] { DriverStatus.Ok, DriverStatus.Missing, DriverStatus.Error, DriverStatus.Outdated });
        Assert.NotNull(new UsbipWin2Vhci().GetStatus().Status);
        Assert.NotNull(new UsbipdWinBackend().GetStatus().Status);
    }

    [Fact]
    public void Inventory_Raises_Changed_Only_On_Change()
    {
        var src = new FakeDeviceSource { Devices = [new HostDevice { DeviceId = "serial:COM3", Kind = "serial", Port = "COM3", Name = "x" }] };
        using var inv = new DeviceInventory(src, TimeSpan.FromHours(1));
        int changes = 0;
        inv.Changed += _ => changes++;
        Assert.True(inv.Refresh());
        Assert.False(inv.Refresh());
        src.Devices.Add(new HostDevice { DeviceId = "usb:1-3", Kind = "usb", BusId = "1-3", Name = "y" });
        Assert.True(inv.Refresh());
        Assert.Equal(2, changes);
        Assert.Equal(2, inv.Current.Count);
    }

    private static FakeDeviceSource SampleSource() => new()
    {
        Devices =
        [
            new HostDevice { DeviceId = "serial:COM3", Kind = "serial", Port = "COM3", Name = "USB-SERIAL CH340 (COM3)", Vid = "1A86", Pid = "7523" },
            new HostDevice { DeviceId = "usb:1-3", Kind = "usb", BusId = "1-3", Name = "USB-SERIAL CH340", Vid = "1A86", Pid = "7523" },
        ],
    };

    [Fact]
    public async Task Host_Lists_Only_Permitted_Kinds()
    {
        var ctl = new FakeControlChannel();
        using var inv = new DeviceInventory(SampleSource(), TimeSpan.FromHours(1));
        using var svc = new DeviceHostService(ctl, () => true, () => false, inv);
        ctl.Receive(new { type = "deviceList" });
        await DeviceTestUtil.WaitUntil(() => ctl.Sent.Count > 0);
        var data = ctl.Sent.Last().GetProperty("data");
        Assert.Equal("devices", ctl.Sent.Last().GetProperty("type").GetString());
        var list = data.Deserialize<HostDeviceList>()!;
        Assert.Equal("serial:COM3", Assert.Single(list.Devices).DeviceId);
        Assert.False(list.UsbAllowed);

        var ctl2 = new FakeControlChannel();
        using var svc2 = new DeviceHostService(ctl2, () => false, () => false, inv);
        var empty = await svc2.BuildListAsync();
        Assert.Empty(empty.Devices);
    }

    [Fact]
    public async Task Client_Attaches_Serial_End_To_End_And_Marks_Usb_Unsupported()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            // Host: seri izinli, USB izinli ama sunucu sürücüsü yok
            var device = new FakeSerialEndpoint();
            using var inv = new DeviceInventory(SampleSource(), TimeSpan.FromHours(1));
            var active = new List<IReadOnlyList<ActiveDevice>>();
            using var svc = new DeviceHostService(host, () => true, () => true, inv,
                new SerialBridgeHost(() => true, (_, _) => device), new UsbIpHost(() => true, new UnsupportedUsbIpBackend()));
            svc.ActiveChanged += a => { lock (active) active.Add(a); };
            host.StreamAcceptHandler = new HostStreamFactory
            {
                AllowSerial = () => true, AllowUsb = () => true, DeviceHandler = svc.CreateStreamAsync,
            }.CreateAsync;

            // Controller
            var app = new FakeSerialEndpoint();
            var (vcom, _) = MakeVcom();
            await using var client = new DeviceClient("s1", controller, controller, vcom, new FakeVhci(), _ => app);
            DeviceState? last = null;
            client.Updated += s => last = s;
            await client.ListAsync();
            await DeviceTestUtil.WaitUntil(() => last?.Devices.Count == 2);

            var usb = last!.Devices.Single(d => d.Kind == "usb");
            Assert.Equal(DeviceStates.Unsupported, usb.State);
            Assert.Contains("COM3", usb.Error);
            Assert.Contains(last.Drivers, d => d.Id == "usbip-host" && d.Status == DriverStatus.Unsupported && d.Side == "remote");
            Assert.Contains(last.Drivers, d => d.Id == "vcom" && d.Status == DriverStatus.Ok);

            var ex = await Assert.ThrowsAsync<DeviceException>(() => client.AttachAsync("usb:1-3"));
            Assert.Equal("unsupported-host", ex.Code);

            var dev = await client.AttachAsync("serial:COM3");
            Assert.Equal(DeviceStates.Attached, dev.State);
            Assert.Equal("COM10", dev.LocalPort);
            lock (active) Assert.Contains(active, a => a.Any(x => x.DeviceId == "serial:COM3"));

            app.Emit("AT\r"u8.ToArray());
            await DeviceTestUtil.WaitUntil(() => device.Received.Length == 3);
            app.RaiseConfig(new SerialConfig { Baud = 38400 });
            await DeviceTestUtil.WaitUntil(() => device.AppliedConfigs.LastOrDefault()?.Baud == 38400);

            // Host listesi "uzaktan kullanılıyor" bilgisini taşır
            await DeviceTestUtil.WaitUntil(() => svc.Active.Count == 1);

            var after = await client.DetachAsync("serial:COM3");
            Assert.Equal(DeviceStates.Available, after!.State);
            await DeviceTestUtil.WaitUntil(() => svc.Active.Count == 0);
        }
    }

    [Fact]
    public async Task Client_Serial_Attach_Without_Vcom_Driver_Is_Rejected()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            using var inv = new DeviceInventory(SampleSource(), TimeSpan.FromHours(1));
            using var svc = new DeviceHostService(host, () => true, () => false, inv,
                new SerialBridgeHost(() => true, (_, _) => new FakeSerialEndpoint()));
            await using var client = new DeviceClient("s1", controller, controller,
                new VirtualComManager(new FakeProbe(), new FakeRunner()), new FakeVhci(), _ => new FakeSerialEndpoint());
            DeviceState? last = null;
            client.Updated += s => last = s;
            await client.ListAsync();
            await DeviceTestUtil.WaitUntil(() => last?.Devices.Count == 1);
            Assert.Contains(last!.Drivers, d => d.Id == "vcom" && d.Status == DriverStatus.Missing);
            var ex = await Assert.ThrowsAsync<DeviceException>(() => client.AttachAsync("serial:COM3"));
            Assert.Equal("driver-missing", ex.Code);
        }
    }
}
