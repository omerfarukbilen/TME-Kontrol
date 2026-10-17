using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Tme.Core.Devices;
using Tme.Core.Sessions;
using Xunit.Abstractions;

namespace Tme.Core.Tests.Devices;

/// <summary>Yalnız boş com0com çifti CNCA0 / CNCB0 kuruluysa koşar (COM20/CNCB1 kullanıcınındır; dokunulmaz).</summary>
public sealed class Com0comSparePairFactAttribute : FactAttribute
{
    public Com0comSparePairFactAttribute()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        var names = k?.GetValueNames().Select(n => k.GetValue(n) as string).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names is null || !names.Contains("CNCA0") || !names.Contains("CNCB0")) Skip = "com0com çifti (CNCA0 / CNCB0) kurulu değil.";
        else if (new VirtualComManager().SetupcPath is null) Skip = "setupc.exe bulunamadı.";
    }
}

/// <summary>
/// Gerçek com0com ile sanal port tutamacı sızıntısı regresyonu: Bırak → tekrar Yerele bağla, oturum kapanışı ve
/// bağlantı kopması sonrası \\.\CNCB0 yeniden açılabilmeli (com0com ucu tek açılışlıdır; sızan tutamaç "Erişim engellendi").
/// </summary>
public class VcomHandleReleaseTests(ITestOutputHelper output)
{
    private const string AppPort = "CNCA0";
    private const string PeerPath = @"\\.\CNCB0";

    private static DeviceInventory Inventory() => new(new FakeDeviceSource
    {
        Devices = [new HostDevice { DeviceId = "serial:COM3", Kind = "serial", Port = "COM3", Name = "COM3" }],
    }, TimeSpan.FromHours(1));

    /// <summary>Uç şu an açılabiliyor mu (başkası tutmuyor mu)? Açarsa hemen kapatır.</summary>
    internal static bool CanOpen(string path, out int win32)
    {
        using var h = CreateFile(path, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        win32 = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return !h.IsInvalid;
    }

    private static async Task WaitOpenable(string path, int timeoutMs = 5000)
    {
        int err = 0;
        try { await DeviceTestUtil.WaitUntil(() => CanOpen(path, out err), timeoutMs); }
        catch (TimeoutException) { throw new Xunit.Sdk.XunitException($"{path} serbest kalmadı: {new Win32Exception(err).Message}"); }
    }

    [Com0comSparePairFact]
    public async Task Detach_Then_Reattach_Then_Session_Dispose_Releases_Peer_End()
    {
        Assert.True(CanOpen(PeerPath, out var e0), $"Test öncesi {PeerPath} açılamıyor (win32={e0}); başka süreç tutuyor olabilir.");
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            var device = new FakeSerialEndpoint();
            using var inv = Inventory();
            // Her köprü yeni sahte cihaz alır (köprü bitince uç kapatılır).
            using var svc = new DeviceHostService(host, () => true, () => false, inv, new SerialBridgeHost(() => true, (_, _) => device = new FakeSerialEndpoint()));
            host.StreamAcceptHandler = new Tme.Core.Tunnels.HostStreamFactory { AllowSerial = () => true, DeviceHandler = svc.CreateStreamAsync }.CreateAsync;

            var client = new DeviceClient("s1", controller, controller, new VirtualComManager(), new FakeVhci());
            DeviceState? last = null;
            client.Updated += s => last = s;
            await client.ListAsync();
            await DeviceTestUtil.WaitUntil(() => last?.Devices.Count == 1);

            for (int round = 0; round < 3; round++)
            {
                var dev = await client.AttachAsync("serial:COM3", AppPort);
                Assert.Equal(DeviceStates.Attached, dev.State);
                Assert.False(CanOpen(PeerPath, out _)); // bağlıyken bizde açık
                // Yerel uygulama A ucunu açıp veri gönderir; cihazdan gelen veri okunmadan kalır (yazma bekler).
                // (SerialPort yalnız COMx adını kabul eder; CNCA0 doğrudan açılır.)
                using (var h = CreateFile(@"\\.\" + AppPort, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero))
                using (var app = new FileStream(h, FileAccess.ReadWrite, 0, false))
                {
                    Assert.False(h.IsInvalid);
                    app.Write("AT\r"u8);
                    app.Flush();
                    await DeviceTestUtil.WaitUntil(() => device.Received.Length >= 3);
                    device.Emit(new byte[64]);
                    await Task.Delay(100);
                }
                await client.DetachAsync("serial:COM3");
                Assert.Equal(DeviceStates.Available, client.GetDevice("serial:COM3")!.State);
                await WaitOpenable(PeerPath);
                output.WriteLine($"tur {round}: bırakıldı, uç serbest");
            }

            // Bağlıyken oturum kapanır (ControllerPeripherals → DeviceClient dispose zinciri).
            await client.AttachAsync("serial:COM3", AppPort);
            Assert.False(CanOpen(PeerPath, out _));
            await client.DisposeAsync();
            await WaitOpenable(PeerPath);
        }
    }

    [Com0comSparePairFact]
    public async Task Connection_Drop_Releases_Peer_End()
    {
        Assert.True(CanOpen(PeerPath, out var e0), $"Test öncesi {PeerPath} açılamıyor (win32={e0}).");
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (controller)
        {
            var device = new FakeSerialEndpoint();
            using var inv = Inventory();
            var svc = new DeviceHostService(host, () => true, () => false, inv, new SerialBridgeHost(() => true, (_, _) => device));
            host.StreamAcceptHandler = new Tme.Core.Tunnels.HostStreamFactory { AllowSerial = () => true, DeviceHandler = svc.CreateStreamAsync }.CreateAsync;

            await using var client = new DeviceClient("s1", controller, controller, new VirtualComManager(), new FakeVhci());
            DeviceState? last = null;
            client.Updated += s => last = s;
            await client.ListAsync();
            await DeviceTestUtil.WaitUntil(() => last?.Devices.Count == 1);
            await client.AttachAsync("serial:COM3", AppPort);
            Assert.False(CanOpen(PeerPath, out _));

            // Karşı taraf kaybolur (oturum düşer): uç kendiliğinden serbest kalmalı ve aynı çift yeniden kiralanabilmeli.
            svc.Dispose();
            await host.DisposeAsync();
            await WaitOpenable(PeerPath, 10000);
            await DeviceTestUtil.WaitUntil(() => client.GetDevice("serial:COM3")?.State == DeviceStates.Error);
        }
    }

    [Com0comSparePairFact]
    public async Task Detach_While_Attaching_Releases_Peer_End_And_Reattach_Works()
    {
        Assert.True(CanOpen(PeerPath, out var e0), $"Test öncesi {PeerPath} açılamıyor (win32={e0}).");
        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            using var inv = Inventory();
            using var svc = new DeviceHostService(host, () => true, () => false, inv, new SerialBridgeHost(() => true, (_, _) => new FakeSerialEndpoint()));
            // Uzak port açılışı takılır (ör. sürücüsü yanıt vermeyen USB-seri): bağlama "attaching"te kalır.
            var hang = new TaskCompletionSource();
            var factory = new Tme.Core.Tunnels.HostStreamFactory { AllowSerial = () => true, DeviceHandler = svc.CreateStreamAsync };
            host.StreamAcceptHandler = async (t, ct) => { await hang.Task.WaitAsync(ct); return await factory.CreateAsync(t, ct); };

            await using var client = new DeviceClient("s1", controller, controller, new VirtualComManager(), new FakeVhci());
            DeviceState? last = null;
            client.Updated += s => last = s;
            await client.ListAsync();
            await DeviceTestUtil.WaitUntil(() => last?.Devices.Count == 1);

            var attach = client.AttachAsync("serial:COM3", AppPort);
            await DeviceTestUtil.WaitUntil(() => !CanOpen(PeerPath, out _)); // uç açıldı, uzak yanıt bekleniyor
            Assert.Equal(DeviceStates.Attaching, client.GetDevice("serial:COM3")!.State);

            await client.DetachAsync("serial:COM3");
            await WaitOpenable(PeerPath); // uzak yanıt beklenmeden uç kapandı
            Assert.Equal(DeviceStates.Available, client.GetDevice("serial:COM3")!.State);

            // Uzak taraf düzelir: geç açılan akış kapatılır (uzakta port boşa çıkar), aynı çift yeniden bağlanabilir.
            hang.SetResult();
            var ex = await Assert.ThrowsAsync<DeviceException>(() => attach);
            Assert.Equal("cancelled", ex.Code);
            await DeviceTestUtil.WaitUntil(() => svc.Active.Count == 0);
            Assert.True(CanOpen(PeerPath, out _));
            var dev = await client.AttachAsync("serial:COM3", AppPort);
            Assert.Equal(DeviceStates.Attached, dev.State);
            await client.DetachAsync("serial:COM3");
            await WaitOpenable(PeerPath);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);
}
