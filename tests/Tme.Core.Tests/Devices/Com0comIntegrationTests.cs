using System.IO.Ports;
using Microsoft.Win32;
using Tme.Core.Devices;
using Xunit.Abstractions;

namespace Tme.Core.Tests.Devices;

/// <summary>Yalnız com0com çifti CNCA1=COM20 / CNCB1 kuruluysa koşar; yoksa atlanır.</summary>
public sealed class Com0comPairFactAttribute : FactAttribute
{
    public Com0comPairFactAttribute()
    {
        if (!Present()) Skip = "com0com çifti (COM20 / CNCB1) kurulu değil.";
    }

    private static bool Present()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        if (k is null) return false;
        var names = k.GetValueNames().Select(n => k.GetValue(n) as string).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains(Com0comIntegrationTests.AppPort) && names.Contains("CNCB1");
    }
}

/// <summary>Gerçek com0com sürücüsüyle uçtan uca: CNCB1 escape modu + COM20'yi açan "yerel uygulama".</summary>
public class Com0comIntegrationTests(ITestOutputHelper output)
{
    public const string AppPort = "COM20";
    private const string PeerPath = @"\\.\CNCB1";

    [Com0comPairFact]
    public async Task Escape_Mode_Bridges_Settings_Lines_And_Data()
    {
        var configs = new List<SerialConfig>();
        var lines = new List<SerialLines>();
        var host = new FakeSerialEndpoint(); // köprünün öbür ucu: "cihaz"
        await using var peer = new Com0comEndpoint(PeerPath);
        peer.ConfigChanged += c => { lock (configs) configs.Add(c); output.WriteLine($"ConfigChanged: {c}"); };
        peer.LinesChanged += l => { lock (lines) lines.Add(l); output.WriteLine($"LinesChanged: {l}"); };

        var (a, b) = DuplexPipe.CreatePair();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ctrlRun = SerialBridge.RunAsync(a, peer, null, null, cts.Token);
        var hostRun = SerialBridge.RunAsync(b, host, null, null, cts.Token);

        using var app = new SerialPort(AppPort, 115200, Parity.None, 8, StopBits.One) { ReadTimeout = 5000 };
        app.Open();

        // SetCommState → C0CE_INSERT_RBR / RLC
        await DeviceTestUtil.WaitUntil(() => Has(configs, c => c is { Baud: 115200, DataBits: 8, Parity: "None", StopBits: "One" }));
        await DeviceTestUtil.WaitUntil(() => host.AppliedConfigs.Any(c => c.Baud == 115200));

        // Farklı ayar: 7E2
        app.DataBits = 7; app.Parity = Parity.Even; app.StopBits = StopBits.Two;
        await DeviceTestUtil.WaitUntil(() => Has(configs, c => c is { DataBits: 7, Parity: "Even", StopBits: "Two" }));
        app.DataBits = 8; app.Parity = Parity.None; app.StopBits = StopBits.One;

        // RTS/DTR → SERIAL_LSRMST_MST (bizde CTS/DSR)
        app.DtrEnable = true;
        await DeviceTestUtil.WaitUntil(() => host.AppliedLines.LastOrDefault().HasFlag(SerialLines.Dtr));
        app.RtsEnable = true;
        await DeviceTestUtil.WaitUntil(() => host.AppliedLines.LastOrDefault() == (SerialLines.Rts | SerialLines.Dtr));
        // Uno sıfırlama darbesi: DTR düşer → uzağa DTR'siz SetLines gitmeli
        app.DtrEnable = false;
        await DeviceTestUtil.WaitUntil(() => host.AppliedLines.LastOrDefault() == SerialLines.Rts);
        app.RtsEnable = false;
        await DeviceTestUtil.WaitUntil(() => host.AppliedLines.LastOrDefault() == SerialLines.None);

        // Veri: uygulama → cihaz (0xFF kaçışı çözülmüş olmalı)
        byte[] up = [0x41, 0xFF, 0x00, 0x42, 0xFF, 0xFF, 0x43];
        app.Write(up, 0, up.Length);
        await DeviceTestUtil.WaitUntil(() => host.Received.Length >= up.Length);
        Assert.Equal(up, host.Received);

        // Veri: cihaz → uygulama
        byte[] down = [0x10, 0xFF, 0x20, 0x00];
        host.Emit(down);
        var got = new byte[down.Length];
        for (int off = 0; off < got.Length;) off += app.Read(got, off, got.Length - off);
        Assert.Equal(down, got);

        // Cihazın CTS/DSR'si → uygulamanın CTS/DSR'si (bizim RTS/DTR'miz)
        host.RaiseLines(SerialLines.Cts | SerialLines.Dsr);
        await DeviceTestUtil.WaitUntil(() => app.CtsHolding && app.DsrHolding);
        host.RaiseLines(SerialLines.None);
        await DeviceTestUtil.WaitUntil(() => !app.CtsHolding && !app.DsrHolding);

        output.WriteLine("Host AppliedConfigs: " + string.Join(" | ", host.AppliedConfigs));
        output.WriteLine("Host AppliedLines: " + string.Join(" | ", host.AppliedLines));

        app.Close();
        cts.Cancel();
        try { await Task.WhenAll(ctrlRun, hostRun); } catch (OperationCanceledException) { }
    }

    private static bool Has<T>(List<T> list, Func<T, bool> pred) { lock (list) return list.Any(pred); }
}
