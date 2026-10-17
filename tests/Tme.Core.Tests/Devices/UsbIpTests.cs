using Tme.Core.Devices;
using Tme.Core.Tunnels;

namespace Tme.Core.Tests.Devices;

public class UsbIpTests
{
    private static readonly UsbIpDevice SampleDevice = new()
    {
        Path = "/sys/devices/pci0000:00/usb1/1-3", BusId = "1-3", BusNum = 1, DevNum = 4, Speed = 3,
        IdVendor = 0x1A86, IdProduct = 0x7523, BcdDevice = 0x0264, DeviceClass = 0xFF, ConfigurationValue = 1,
        NumConfigurations = 1, NumInterfaces = 2,
        Interfaces = [new UsbIpInterface(0xFF, 1, 2), new UsbIpInterface(3, 0, 0)],
    };

    [Fact]
    public async Task Op_Messages_Roundtrip()
    {
        var ms = new MemoryStream();
        ms.Write(UsbIpCodec.ReqDevlist());
        ms.Write(UsbIpCodec.RepDevlist([SampleDevice, SampleDevice with { BusId = "2-1", Interfaces = [] , NumInterfaces = 0 }]));
        ms.Write(UsbIpCodec.ReqImport("1-3"));
        ms.Write(UsbIpCodec.RepImport(0, SampleDevice));
        ms.Write(UsbIpCodec.RepImport(1, null));
        ms.Position = 0;

        var h = await UsbIpCodec.ReadOpHeaderAsync(ms, default);
        Assert.Equal((UsbIp.Version, UsbIp.OpReqDevlist, 0u), h);

        h = await UsbIpCodec.ReadOpHeaderAsync(ms, default);
        Assert.Equal(UsbIp.OpRepDevlist, h!.Value.Code);
        var list = await UsbIpCodec.ReadRepDevlistBodyAsync(ms, default);
        Assert.Equal(2, list.Count);
        Assert.Equal(SampleDevice, list[0]);
        Assert.Equal("2-1", list[1].BusId);

        h = await UsbIpCodec.ReadOpHeaderAsync(ms, default);
        Assert.Equal(UsbIp.OpReqImport, h!.Value.Code);
        Assert.Equal("1-3", await UsbIpCodec.ReadImportBodyAsync(ms, default));

        h = await UsbIpCodec.ReadOpHeaderAsync(ms, default);
        Assert.Equal(UsbIp.OpRepImport, h!.Value.Code);
        var dev = await UsbIpCodec.ReadRepImportBodyAsync(ms, h.Value.Status, default);
        Assert.Equal(SampleDevice with { Interfaces = [] }, dev);

        h = await UsbIpCodec.ReadOpHeaderAsync(ms, default);
        Assert.Equal(1u, h!.Value.Status);
        Assert.Null(await UsbIpCodec.ReadRepImportBodyAsync(ms, h.Value.Status, default));
        Assert.Null(await UsbIpCodec.ReadOpHeaderAsync(ms, default));
    }

    [Fact]
    public async Task Urb_Messages_Roundtrip_With_Direction_Tracking()
    {
        var setup = new byte[] { 0x80, 6, 0, 1, 0, 0, 18, 0 };
        var cmdIn = new UsbIpUrb { Command = UsbIp.CmdSubmit, SeqNum = 10, DevId = 0x10004, Direction = UsbIp.DirIn, Ep = 0, TransferBufferLength = 18, Setup = setup, Interval = 0 };
        var cmdOut = new UsbIpUrb { Command = UsbIp.CmdSubmit, SeqNum = 11, DevId = 0x10004, Direction = UsbIp.DirOut, Ep = 2, TransferBufferLength = 4, Data = [9, 8, 7, 6], TransferFlags = 0x200 };
        var iso = new UsbIpUrb { Command = UsbIp.CmdSubmit, SeqNum = 12, Direction = UsbIp.DirOut, Ep = 3, TransferBufferLength = 2, Data = [1, 2], NumberOfPackets = 2, IsoDescriptors = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray() };
        var retIn = new UsbIpUrb { Command = UsbIp.RetSubmit, SeqNum = 10, ActualLength = 18, Data = Enumerable.Range(0, 18).Select(i => (byte)(i + 100)).ToArray() };
        var retOut = new UsbIpUrb { Command = UsbIp.RetSubmit, SeqNum = 11, ActualLength = 4 }; // OUT yanıtında veri yok
        var unlink = new UsbIpUrb { Command = UsbIp.CmdUnlink, SeqNum = 13, UnlinkSeqNum = 10 };
        var retUnlink = new UsbIpUrb { Command = UsbIp.RetUnlink, SeqNum = 13, Status = -104 };

        // Sunucu rolü: CMD'leri okur
        var toServer = new MemoryStream();
        foreach (var u in new[] { cmdIn, cmdOut, iso, unlink }) toServer.Write(UsbIpCodec.EncodeUrb(u));
        toServer.Position = 0;
        var sr = new UsbIpUrbReader(toServer);
        var r1 = (await sr.ReadAsync(default))!;
        Assert.Equal((10u, UsbIp.DirIn, 18, 0), (r1.SeqNum, r1.Direction, r1.TransferBufferLength, r1.Data.Length));
        Assert.Equal(setup, r1.Setup);
        var r2 = (await sr.ReadAsync(default))!;
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, r2.Data);
        Assert.Equal(0x200u, r2.TransferFlags);
        var r3 = (await sr.ReadAsync(default))!;
        Assert.Equal(iso.IsoDescriptors, r3.IsoDescriptors);
        Assert.Equal(new byte[] { 1, 2 }, r3.Data);
        var r4 = (await sr.ReadAsync(default))!;
        Assert.Equal((UsbIp.CmdUnlink, 10u), (r4.Command, r4.UnlinkSeqNum));
        Assert.Null(await sr.ReadAsync(default));

        // İstemci rolü: RET'leri okur; RET_SUBMIT veri uzunluğu, takip edilen CMD yönünden bilinir
        var toClient = new MemoryStream();
        foreach (var u in new[] { retIn, retOut, retUnlink }) toClient.Write(UsbIpCodec.EncodeUrb(u));
        toClient.Position = 0;
        var cr = new UsbIpUrbReader(toClient);
        cr.TrackOutgoing(cmdIn); cr.TrackOutgoing(cmdOut);
        var a = (await cr.ReadAsync(default))!;
        Assert.Equal(retIn.Data, a.Data);
        var b = (await cr.ReadAsync(default))!;
        Assert.Equal((4, 0), (b.ActualLength, b.Data.Length));
        var c = (await cr.ReadAsync(default))!;
        Assert.Equal((UsbIp.RetUnlink, -104), (c.Command, c.Status));
    }

    private static (UsbIpHost Host, HostStreamFactory Factory) MakeHost(IUsbIpServerBackend backend, bool allowUsb = true)
    {
        var usbHost = new UsbIpHost(() => allowUsb, backend);
        return (usbHost, new HostStreamFactory { AllowUsb = () => allowUsb, DeviceHandler = usbHost.AcceptAsync });
    }

    [Fact]
    public async Task UsbIp_Over_Mux_Import_And_Urbs()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var backend = new FakeUsbIpBackend();
            var (usbHost, factory) = MakeHost(backend);
            host.StreamAcceptHandler = factory.CreateAsync;
            var vhci = new FakeVhci();
            await using var client = new UsbIpClient(controller, vhci);

            var at = await client.AttachAsync("1-3");
            Assert.Equal(1, at.VhciPort);
            Assert.Equal(0u, vhci.ImportStatus);
            Assert.Equal("1-3", vhci.ImportedDevice!.BusId);
            Assert.Equal(FakeUsbIpBackend.InData, vhci.InReply!.Data);
            Assert.Equal(5, vhci.OutReply!.ActualLength);
            Assert.Equal("HELLO"u8.ToArray(), Assert.Single(backend.OutReceived));
            Assert.Equal(UsbIp.RetUnlink, vhci.UnlinkReply!.Command);
            Assert.True(usbHost.IsActive("1-3"));

            await client.DetachAsync("1-3");
            Assert.Equal(1, vhci.Detached);
            await DeviceTestUtil.WaitUntil(() => !usbHost.IsActive("1-3"));
        }
    }

    [Fact]
    public async Task Host_Rejects_Import_Of_Other_BusId()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var backend = new FakeUsbIpBackend();
            host.StreamAcceptHandler = MakeHost(backend).Factory.CreateAsync;
            var vhci = new FakeVhci { ImportBusIdOverride = "9-9" }; // izin verilenden başka cihaz istiyor
            await using var client = new UsbIpClient(controller, vhci);
            await Assert.ThrowsAsync<DeviceException>(() => client.AttachAsync("1-3"));
            Assert.Equal(1u, vhci.ImportStatus);
            Assert.Equal(0, backend.Connects);
        }
    }

    [Fact]
    public async Task Unsupported_Host_Rejects_Before_Touching_Vhci()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            host.StreamAcceptHandler = MakeHost(new UnsupportedUsbIpBackend()).Factory.CreateAsync;
            var vhci = new FakeVhci();
            await using var client = new UsbIpClient(controller, vhci);
            var ex = await Assert.ThrowsAsync<DeviceException>(() => client.AttachAsync("1-3"));
            Assert.Equal("unsupported-host", ex.Code);
            Assert.Contains("usbipd-win", ex.Text);
            Assert.Equal(0, vhci.AttachCalls);
        }
    }

    [Fact]
    public async Task Without_Usb_Permission_Attach_Is_Denied()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var backend = new FakeUsbIpBackend();
            host.StreamAcceptHandler = MakeHost(backend, allowUsb: false).Factory.CreateAsync;
            var vhci = new FakeVhci();
            await using var client = new UsbIpClient(controller, vhci);
            var ex = await Assert.ThrowsAsync<DeviceException>(() => client.AttachAsync("1-3"));
            Assert.Equal("permission-denied", ex.Code);
            Assert.Equal(0, vhci.AttachCalls);
            Assert.Equal(0, backend.Connects);
        }
    }

    [Fact]
    public async Task Missing_Local_Vhci_Driver_Fails_Fast()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            await using var client = new UsbIpClient(controller, new FakeVhci { Status = DriverStatus.Missing });
            var ex = await Assert.ThrowsAsync<DeviceException>(() => client.AttachAsync("1-3"));
            Assert.Equal("driver-missing", ex.Code);
        }
    }
}
