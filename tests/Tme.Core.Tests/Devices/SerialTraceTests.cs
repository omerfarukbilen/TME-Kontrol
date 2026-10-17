using Microsoft.Win32;
using Tme.Core.Devices;
using Xunit.Abstractions;

namespace Tme.Core.Tests.Devices;

/// <summary>Boş com0com çifti CNCA0/CNCB0 kuruluysa koşar (kullanıcının COM20/CNCB1 çiftine dokunmaz).</summary>
public sealed class FreePairFactAttribute : FactAttribute
{
    public FreePairFactAttribute()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        var names = k?.GetValueNames().Select(n => k.GetValue(n) as string).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names is null || !names.Contains("CNCA0") || !names.Contains("CNCB0")) Skip = "com0com çifti CNCA0/CNCB0 kurulu değil.";
    }
}

/// <summary>SerialTrace küresel (static) olduğu ve CNCA0/CNCB0 tek çift olduğu için bu sınıflar sırayla koşar.</summary>
[CollectionDefinition("SeriPort", DisableParallelization = true)]
public sealed class SeriPortCollection;

[Collection("SeriPort")]
public class SerialTraceTests(ITestOutputHelper output)
{
    private static string TempLog() => Path.Combine(Path.GetTempPath(), $"tme-trace-{Guid.NewGuid():N}.log");

    [Fact]
    public void Path_Resolution_Env_For_Both_OnFile_Only_For_Host()
    {
        var lad = Path.Combine(Path.GetTempPath(), $"tme-lad-{Guid.NewGuid():N}");
        try
        {
            Func<string, string?> noEnv = _ => null;
            Assert.Null(SerialTrace.ResolvePath(false, noEnv, lad));
            Assert.Null(SerialTrace.ResolvePath(true, noEnv, lad));

            Func<string, string?> env = n => n == SerialTrace.EnvVar ? "\"D:\\x\\iz.log\" " : null;
            Assert.Equal(@"D:\x\iz.log", SerialTrace.ResolvePath(false, env, lad));
            Assert.Equal(@"D:\x\iz.log", SerialTrace.ResolvePath(true, env, lad));

            Directory.CreateDirectory(Path.Combine(lad, "TME-Kontrol"));
            File.WriteAllText(Path.Combine(lad, "TME-Kontrol", SerialTrace.OnFileName), "");
            Assert.Equal(Path.Combine(lad, "TME-Kontrol", SerialTrace.LogFileName), SerialTrace.ResolvePath(true, noEnv, lad));
            Assert.Null(SerialTrace.ResolvePath(false, noEnv, lad)); // kontrol eden yalnız ortam değişkeniyle
            Assert.Equal(@"D:\x\iz.log", SerialTrace.ResolvePath(true, env, lad)); // ortam değişkeni önce gelir
        }
        finally { try { Directory.Delete(lad, true); } catch { } }
    }

    [Fact]
    public void Hex_Shows_First_64_Bytes_And_Total()
    {
        var data = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var hex = SerialTrace.Hex(data);
        Assert.StartsWith("00 01 02", hex);
        Assert.Contains(" 3F …", hex);
        Assert.DoesNotContain("40", hex);
        Assert.Equal("FF 00", SerialTrace.Hex([0xFF, 0x00]));

        var path = TempLog();
        try
        {
            SerialTrace.Start(path).Data("host COM5", "port→köprü", data);
            SerialTrace.Stop();
            Assert.Null(SerialTrace.Current);
            Assert.Contains("host COM5 port→köprü n=100 00 01", File.ReadAllText(path));
        }
        finally { SerialTrace.Stop(); File.Delete(path); }
    }

    [Fact]
    public async Task Bridge_Traces_Sent_And_Applied_Config_Lines_And_Failures()
    {
        var path = TempLog();
        SerialTrace.Start(path);
        try
        {
            var app = new FakeSerialEndpoint();
            var dev = new FailingConfigEndpoint();
            var errors = new List<string>();
            var (a, b) = DuplexPipe.CreatePair();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var r1 = SerialBridge.RunAsync(a, app, null, m => { lock (errors) errors.Add(m); }, cts.Token, "ctrl T");
            var r2 = SerialBridge.RunAsync(b, dev, null, null, cts.Token, "host T");

            app.RaiseConfig(new SerialConfig { Baud = 115200 });
            app.RaiseLines(SerialLines.Dtr | SerialLines.Rts);
            await DeviceTestUtil.WaitUntil(() => dev.Lines.Count == 1);
            await DeviceTestUtil.WaitUntil(() => { lock (errors) return errors.Count == 1; });

            cts.Cancel();
            try { await Task.WhenAll(r1, r2); } catch (OperationCanceledException) { }
        }
        finally { SerialTrace.Stop(); }
        var log = File.ReadAllText(path);
        File.Delete(path);
        output.WriteLine(log);
        Assert.Contains("ctrl T → karşıya config baud=115200", log);
        Assert.Contains("host T ← config baud=115200 data=8 parity=None stop=One hs=None UYGULANAMADI: desteklenmiyor", log);
        Assert.Contains("ctrl T → karşıya lines Rts, Dtr", log);
        Assert.Contains("host T ← lines Rts, Dtr uygulandı", log);
        Assert.Contains("ctrl T ← karşıdan hata: Ayar uygulanamadı: desteklenmiyor", log);
    }

    /// <summary>
    /// Gerçek Win32 host ucu (CNCA0) ↔ com0com ↔ escape modundaki CNCB0 (port ayarlarını/hatlarını gözler).
    /// Açılışta DTR/RTS pasif; hat değişikliği yalnız değişen pin için EscapeCommFunction (SetCommState YOK);
    /// aynı ayar/hat yeniden uygulanmaz; veri iki yönde; CTS/DSR girişleri bildirilir; iz kaydı her şeyi yazar.
    /// </summary>
    [FreePairFact]
    public async Task Host_Port_Applies_Only_Changed_Pins_And_Traces()
    {
        var path = TempLog();
        SerialTrace.Start(path);
        var configs = new List<SerialConfig>();
        var lines = new List<SerialLines>();
        var hostInputs = new List<SerialLines>();
        var fromHost = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await using var peer = new Com0comEndpoint(@"\\.\CNCB0");
            peer.ConfigChanged += c => { lock (configs) configs.Add(c); };
            peer.LinesChanged += l => { lock (lines) lines.Add(l); };
            var peerRead = Task.Run(async () =>
            {
                var buf = new byte[256];
                int n;
                try { while ((n = await peer.ReadAsync(buf, cts.Token)) > 0) lock (fromHost) fromHost.Write(buf, 0, n); }
                catch (OperationCanceledException) { }
            });

            var cfg = new SerialConfig { Baud = 38400 };
            var host = new SystemSerialPortEndpoint("CNCA0", cfg);
            host.LinesChanged += l => { lock (hostInputs) hostInputs.Add(l); };
            try
            {
                await Task.Delay(300);
                lock (lines) Assert.DoesNotContain(lines, l => (l & (SerialLines.Dtr | SerialLines.Rts)) != 0); // açılış pasif

                host.ApplyConfig(cfg); // aynı → atlanır
                host.ApplyConfig(cfg with { Baud = 57600 });
                await DeviceTestUtil.WaitUntil(() => { lock (configs) return configs.LastOrDefault()?.Baud == 57600; });

                SerialTrace.Current!.Event("test", "MARK hat-başı");
                // avrdude'un reset darbesi: DTR, DTR+RTS, (100 µs), RTS, yok
                host.ApplyLines(SerialLines.Dtr);
                await WaitLast(lines, SerialLines.Dtr);
                host.ApplyLines(SerialLines.Dtr | SerialLines.Rts);
                await WaitLast(lines, SerialLines.Dtr | SerialLines.Rts);
                host.ApplyLines(SerialLines.Dtr | SerialLines.Rts); // aynı → atlanır
                host.ApplyLines(SerialLines.Rts);
                await WaitLast(lines, SerialLines.Rts);
                host.ApplyLines(SerialLines.None);
                await WaitLast(lines, SerialLines.None);
                SerialTrace.Current!.Event("test", "MARK hat-sonu");

                byte[] up = [0x30, 0x20, 0xFF, 0x00, 0x14, 0x10, 0xFF];
                await host.WriteAsync(up, cts.Token);
                await DeviceTestUtil.WaitUntil(() => { lock (fromHost) return fromHost.Length >= up.Length; });
                lock (fromHost) Assert.Equal(up, fromHost.ToArray());

                byte[] down = [0x14, 0x10, 0x00, 0xFF];
                await peer.WriteAsync(down, cts.Token);
                var got = new byte[down.Length];
                for (int off = 0; off < got.Length;) off += await host.ReadAsync(got.AsMemory(off), cts.Token);
                Assert.Equal(down, got);

                peer.ApplyLines(SerialLines.Cts | SerialLines.Dsr);
                await DeviceTestUtil.WaitUntil(() => { lock (hostInputs) return hostInputs.LastOrDefault() is var l && l.HasFlag(SerialLines.Cts) && l.HasFlag(SerialLines.Dsr); });
                peer.ApplyLines(SerialLines.None);
                await DeviceTestUtil.WaitUntil(() => { lock (hostInputs) return hostInputs.LastOrDefault() == SerialLines.None; });
            }
            finally { await host.DisposeAsync(); }
            cts.Cancel();
            await peerRead;
        }
        finally { SerialTrace.Stop(); }

        var log = File.ReadAllLines(path);
        File.Delete(path);
        foreach (var l in log) output.WriteLine(l);
        var hostLog = log.Where(l => l.Contains(" host CNCA0 ")).ToList();
        Assert.Single(hostLog, l => l.Contains("SetCommState (open)") && l.Contains("baud=38400") && l.Contains("dtrCtl=0") && l.EndsWith("ok"));
        Assert.Single(hostLog, l => l.Contains("ApplyConfig aynı, atlandı"));
        Assert.Single(hostLog, l => l.Contains("SetCommState (ApplyConfig)") && l.Contains("baud=57600"));

        int start = Array.FindIndex(log, l => l.Contains("MARK hat-başı")), end = Array.FindIndex(log, l => l.Contains("MARK hat-sonu"));
        var lineOps = log[start..end].Where(l => l.Contains(" host CNCA0 ")).ToList();
        Assert.DoesNotContain(lineOps, l => l.Contains("SetCommState") || l.Contains("Break"));
        Assert.Equal(["SETDTR", "SETRTS", "CLRDTR", "CLRRTS"],
            lineOps.Where(l => l.Contains("EscapeCommFunction")).Select(l => l.Split("EscapeCommFunction ")[1].Split(' ')[0]).ToArray());
        Assert.Single(lineOps, l => l.Contains("değişiklik yok, atlandı"));

        Assert.Contains(hostLog, l => l.Contains("köprü→port n=7 30 20 FF 00 14 10 FF"));
        Assert.Contains(hostLog, l => l.Contains("port→köprü n=") && l.Contains("14 10"));
        Assert.Contains(log, l => l.Contains(" ctrl CNCB0 app→köprü n=") && l.Contains("30 20"));
        Assert.Contains(hostLog, l => l.Contains("giriş hatları") && l.Contains("Cts"));
        Assert.Contains(hostLog, l => l.EndsWith(" close"));
    }

    private static Task WaitLast(List<SerialLines> list, SerialLines want) =>
        DeviceTestUtil.WaitUntil(() => { lock (list) return list.Count > 0 && list[^1] == want; });

    private sealed class FailingConfigEndpoint : ISerialEndpoint
    {
        public List<SerialLines> Lines { get; } = [];
        public event Action<SerialConfig>? ConfigChanged { add { } remove { } }
        public event Action<SerialLines>? LinesChanged { add { } remove { } }
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => ValueTask.CompletedTask;
        public void ApplyConfig(SerialConfig config) => throw new IOException("desteklenmiyor");
        public void ApplyLines(SerialLines lines) => Lines.Add(lines);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
