using System.Security.Cryptography;
using Tme.Core.Devices;
using Tme.Core.Tunnels;

namespace Tme.Core.Tests.Devices;

public class SerialBridgeTests
{
    [Fact]
    public async Task Bridge_Carries_Data_Config_And_Lines_Over_Mux()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var device = new FakeSerialEndpoint();   // uzak gerçek port yerine
            var app = new FakeSerialEndpoint();      // yerel sanal COM ucu yerine
            string? openedPort = null; SerialConfig? openedCfg = null;
            var serialHost = new SerialBridgeHost(() => true, (p, c) => { openedPort = p; openedCfg = c; return device; });
            var factory = new HostStreamFactory { AllowSerial = () => true, DeviceHandler = serialHost.AcceptAsync };
            host.StreamAcceptHandler = factory.CreateAsync;

            var client = await SerialBridgeClient.ConnectAsync(controller, "COM7", app, new SerialConfig { Baud = 115200 });
            Assert.Equal("COM7", openedPort);
            Assert.Equal(115200, openedCfg!.Baud);
            Assert.True(serialHost.IsActive("COM7"));
            await DeviceTestUtil.WaitUntil(() => device.AppliedConfigs.Count >= 1); // ilk ayar çerçevesi

            // uygulama → cihaz
            app.Emit("hello"u8.ToArray());
            await DeviceTestUtil.WaitUntil(() => device.Received.Length == 5);
            Assert.Equal("hello"u8.ToArray(), device.Received);

            // cihaz → uygulama (büyük veri, 0xFF dahil tüm baytlar)
            var big = RandomNumberGenerator.GetBytes(100_000);
            device.Emit(big);
            await DeviceTestUtil.WaitUntil(() => app.Received.Length == big.Length, 10000);
            Assert.Equal(big, app.Received);

            // uygulama baud/parite/stop değiştirdi (SetCommState) → uzak porta uygulanır
            var cfg = new SerialConfig { Baud = 19200, DataBits = 7, Parity = "Even", StopBits = "Two" };
            app.RaiseConfig(cfg);
            await DeviceTestUtil.WaitUntil(() => device.AppliedConfigs.LastOrDefault() == cfg);

            // RTS/DTR (EscapeCommFunction) → uzak
            app.RaiseLines(SerialLines.Rts | SerialLines.Dtr);
            await DeviceTestUtil.WaitUntil(() => device.AppliedLines.LastOrDefault() == (SerialLines.Rts | SerialLines.Dtr));

            // CTS/DSR uzak cihazdan → uygulamaya
            device.RaiseLines(SerialLines.Cts | SerialLines.Dsr);
            await DeviceTestUtil.WaitUntil(() => app.AppliedLines.LastOrDefault() == (SerialLines.Cts | SerialLines.Dsr));

            // Kapatınca host portu bırakır
            await client.DisposeAsync();
            await DeviceTestUtil.WaitUntil(() => !serialHost.IsActive("COM7") && device.Disposed);
        }
    }

    [Fact]
    public async Task Without_Serial_Permission_No_Port_Is_Opened()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            int opened = 0;
            var serialHost = new SerialBridgeHost(() => false, (_, _) => { opened++; return new FakeSerialEndpoint(); });
            // Fabrika izni verse bile cihaz katmanı kendi iznini denetler
            host.StreamAcceptHandler = new HostStreamFactory { AllowSerial = () => true, DeviceHandler = serialHost.AcceptAsync }.CreateAsync;
            var ex = await Assert.ThrowsAsync<DeviceException>(() => SerialBridgeClient.ConnectAsync(controller, "COM3", new FakeSerialEndpoint()));
            Assert.Equal("permission-denied", ex.Code);

            // Fabrika düzeyinde izin yok
            host.StreamAcceptHandler = new HostStreamFactory { AllowSerial = () => false, DeviceHandler = serialHost.AcceptAsync }.CreateAsync;
            ex = await Assert.ThrowsAsync<DeviceException>(() => SerialBridgeClient.ConnectAsync(controller, "COM3", new FakeSerialEndpoint()));
            Assert.Equal("permission-denied", ex.Code);
            Assert.Equal(0, opened);
        }
    }

    [Fact]
    public async Task Port_In_Use_Reports_Busy()
    {
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var serialHost = new SerialBridgeHost(() => true, (_, _) => throw new UnauthorizedAccessException());
            host.StreamAcceptHandler = new HostStreamFactory { DeviceHandler = serialHost.AcceptAsync }.CreateAsync;
            var ex = await Assert.ThrowsAsync<DeviceException>(() => SerialBridgeClient.ConnectAsync(controller, "COM3", new FakeSerialEndpoint()));
            Assert.Equal("busy", ex.Code);
            Assert.False(serialHost.IsActive("COM3"));
        }
    }

    [Fact]
    public void Com0com_Escape_Parser_Decodes_Settings_Lines_And_Data()
    {
        var p = new Com0comEscapeParser(0xFF);
        var data = new List<byte>();
        var ev = new List<Com0comEscapeParser.Event>();
        byte[] stream =
        [
            0x41, 0xFF, 0x00, 0x42,                      // 'A', kaçışlı 0xFF, 'B'
            0xFF, 16, 0x00, 0xC2, 0x01, 0x00,            // RBR 115200
            0xFF, 17, 2, 2, 7,                           // RLC: 2 stop, even, 7 bit
            0xFF, 0x03, 0x30,                            // MST: CTS|DSR
            0xFF, 0x01, 0x00, 0x43,                      // LSR + veri 'C'
            0xFF, 0x02, 0x60,                            // LSR veri yok
        ];
        // Okuma sınırında bölünmüş diziler
        foreach (var chunk in stream.Chunk(3)) p.Feed(chunk, data, ev);

        Assert.Equal(new byte[] { 0x41, 0xFF, 0x42, 0x43 }, data.ToArray());
        Assert.Equal(new Com0comEscapeParser.Event[]
        {
            new Com0comEscapeParser.BaudEvent(115200),
            new Com0comEscapeParser.LineControlEvent(2, 2, 7),
            new Com0comEscapeParser.ModemStatusEvent(0x30),
        }, ev);
        Assert.Equal("Even", Com0comEscapeParser.ParityName(2));
        Assert.Equal("Two", Com0comEscapeParser.StopBitsName(2));
    }

    [Fact]
    public async Task SerialFrame_Roundtrip()
    {
        var ms = new MemoryStream();
        ms.Write(SerialFrame.Encode(SerialFrame.Data, [1, 2, 3]));
        ms.Write(SerialFrame.EncodeConfig(new SerialConfig { Baud = 57600, Parity = "Odd" }));
        ms.Write(SerialFrame.EncodeLines(SerialLines.Rts | SerialLines.Break));
        ms.Position = 0;
        var f1 = await SerialFrame.ReadAsync(ms, default);
        var f2 = await SerialFrame.ReadAsync(ms, default);
        var f3 = await SerialFrame.ReadAsync(ms, default);
        Assert.Null(await SerialFrame.ReadAsync(ms, default));
        Assert.Equal(new byte[] { 1, 2, 3 }, f1!.Value.Payload);
        Assert.Equal(new SerialConfig { Baud = 57600, Parity = "Odd" }, SerialFrame.DecodeConfig(f2!.Value.Payload));
        Assert.Equal((byte)(SerialLines.Rts | SerialLines.Break), f3!.Value.Payload[0]);
    }
}
