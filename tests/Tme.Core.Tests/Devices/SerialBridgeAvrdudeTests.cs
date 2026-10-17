using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Tme.Core.Devices;
using Tme.Core.Tunnels;
using Xunit.Abstractions;

namespace Tme.Core.Tests.Devices;

/// <summary>
/// Boş com0com çifti CNCA0/CNCB0 ve Arduino avrdude'u varsa koşar; yoksa atlanır.
/// Kullanıcının gerçek oturumundaki COM20/CNCB1 çiftine dokunmaz.
/// </summary>
public sealed class FreePairAvrdudeFactAttribute : FactAttribute
{
    public FreePairAvrdudeFactAttribute()
    {
        if (!PairPresent()) Skip = "com0com çifti CNCA0/CNCB0 kurulu değil.";
        else if (SerialBridgeAvrdudeTests.FindAvrdude() is null) Skip = "Arduino avrdude bulunamadı.";
    }

    private static bool PairPresent()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        if (k is null) return false;
        var names = k.GetValueNames().Select(n => k.GetValue(n) as string).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("CNCA0") && names.Contains("CNCB0");
    }
}

/// <summary>
/// Uçtan uca Uno yüklemesi: avrdude ↔ \\.\CNCA0 ↔ com0com ↔ Com0comEndpoint(\\.\CNCB0) ↔ SerialBridge ↔ Mux (TCP)
/// ↔ gecikme (internet RTT taklidi) ↔ SerialBridgeHost ↔ sahte Uno (Optiboot zamanlaması ile).
/// </summary>
[Collection("SeriPort")]
public class SerialBridgeAvrdudeTests(ITestOutputHelper output)
{
    private const string AppPath = @"\\.\CNCA0", PeerPath = @"\\.\CNCB0";

    public static string? FindAvrdude()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Arduino15\packages\arduino\tools\avrdude");
        if (!Directory.Exists(root)) return null;
        return Directory.GetDirectories(root).OrderByDescending(d => d)
            .Select(d => Path.Combine(d, "bin", "avrdude.exe")).FirstOrDefault(File.Exists);
    }

    [Fact]
    public void Initial_State_Drops_Only_1200_Baud()
    {
        var ev = Com0comEndpoint.InitialStateEvents(
        [
            new Com0comEscapeParser.ModemStatusEvent(0x00),
            new Com0comEscapeParser.BaudEvent(1200),
            new Com0comEscapeParser.LineControlEvent(8, 0, 0),
        ]).ToList();
        Assert.DoesNotContain(ev, e => e is Com0comEscapeParser.BaudEvent);
        Assert.Equal(2, ev.Count);

        // 1200 dışındaki açılış baud'u iletilmeli: com0com RBR'yi yalnız değişince ekler.
        Assert.Single(Com0comEndpoint.InitialStateEvents([new Com0comEscapeParser.BaudEvent(115200)]));
    }

    [FreePairAvrdudeFact]
    public async Task Avrdude_Uploads_And_Verifies_Through_Bridge_With_Latency()
    {
        var avrdude = FindAvrdude()!;
        var conf = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(avrdude)!)!, "etc", "avrdude.conf");
        var program = new byte[1000];
        new Random(1234).NextBytes(program);
        var hex = Path.Combine(Path.GetTempPath(), $"tme-avr-{Guid.NewGuid():N}.hex");
        File.WriteAllText(hex, IntelHex(program));

        // Hiç açılmamış com0com ucunun varsayılanı: 1200 baud. Açılışta bu uzağa gitmemeli.
        Native.SetCommState(AppPath, 1200);
        // Zincir iz kaydı açıkken de geçmeli (tanılama zamanlamayı bozmamalı).
        var tracePath = Path.Combine(Path.GetTempPath(), $"tme-avr-trace-{Guid.NewGuid():N}.log");
        SerialTrace.Start(tracePath);

        var (host, controller) = await DeviceTestUtil.MuxPairAsync();
        await using (host)
        await using (controller)
        {
            FakeUnoEndpoint? uno = null;
            var serialHost = new SerialBridgeHost(() => true, (_, c) => uno = new FakeUnoEndpoint(c));
            host.StreamAcceptHandler = new HostStreamFactory
            {
                AllowSerial = () => true,
                DeviceHandler = async (t, ct) => DelayRelay(await serialHost.AcceptAsync(t, ct), 40), // ~80 ms RTT
            }.CreateAsync;

            var local = new Com0comEndpoint(PeerPath);
            var client = await SerialBridgeClient.ConnectAsync(controller, "COM5", local);
            try
            {
                var log = new StringBuilder();
                var psi = new ProcessStartInfo(avrdude,
                    $"-C \"{conf}\" -patmega328p -carduino -P {AppPath} -b115200 -D -Uflash:w:\"{hex}\":i")
                { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
                using var p = Process.Start(psi)!;
                p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (log) log.AppendLine(e.Data); };
                p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (log) log.AppendLine(e.Data); };
                p.BeginErrorReadLine(); p.BeginOutputReadLine();
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                {
                    try { await p.WaitForExitAsync(cts.Token); }
                    catch (OperationCanceledException) { p.Kill(); throw; }
                }
                output.WriteLine(log.ToString());
                output.WriteLine("Host ayarları: " + string.Join(" | ", uno!.AppliedConfigs));
                output.WriteLine($"Uno: reset={uno.Boot.Resets} sync={uno.Boot.Syncs} yazılan sayfa={uno.Boot.PagesWritten} okunan={uno.Boot.PagesRead} kayıp={uno.Boot.Lost}");

                Assert.Equal(0, p.ExitCode);
                Assert.Contains("1000 bytes of flash verified", log.ToString());
                Assert.Equal(program, uno.Boot.Flash.AsSpan(0, program.Length).ToArray());
                Assert.DoesNotContain(uno.AppliedConfigs, c => c.Baud == 1200);
                Assert.Equal(115200, uno.AppliedConfigs.Last().Baud);
            }
            finally
            {
                await client.DisposeAsync();
                File.Delete(hex);
                SerialTrace.Stop();
            }
        }
        var trace = File.ReadAllLines(tracePath);
        File.Delete(tracePath);
        output.WriteLine($"İz: {trace.Length} satır; ilk 40:");
        foreach (var l in trace.Take(40)) output.WriteLine(l);
        Assert.Contains(trace, l => l.Contains(" host COM5 ← lines") && l.Contains("Dtr") && l.Contains("uygulandı"));
        Assert.Contains(trace, l => l.Contains(" ctrl CNCB0 app→köprü n=") && l.Contains("30 20"));
        Assert.Contains(trace, l => l.Contains(" ctrl CNCB0 köprü→app n=") && l.Contains("14 10"));
    }

    private static string IntelHex(byte[] data)
    {
        var sb = new StringBuilder();
        for (int off = 0; off < data.Length; off += 16)
        {
            int n = Math.Min(16, data.Length - off);
            var rec = new List<byte> { (byte)n, (byte)(off >> 8), (byte)off, 0 };
            rec.AddRange(data.AsSpan(off, n).ToArray());
            rec.Add((byte)(-rec.Sum(b => b) & 0xFF));
            sb.Append(':').AppendLine(Convert.ToHexString(rec.ToArray()));
        }
        return sb.AppendLine(":00000001FF").ToString();
    }

    /// <summary>Host'un mux ucunu iki yönde sabit gecikmeli bir boruya bağlar (sıra korunur).</summary>
    private static Stream DelayRelay(Stream inner, int oneWayMs)
    {
        var (outer, mine) = DuplexPipe.CreatePair(4096);
        _ = Pump(mine, inner, oneWayMs);
        _ = Pump(inner, mine, oneWayMs);
        return outer;

        static async Task Pump(Stream from, Stream to, int ms)
        {
            var q = Channel.CreateUnbounded<(long Due, byte[] Data)>();
            var sw = Stopwatch.StartNew();
            var writer = Task.Run(async () =>
            {
                try
                {
                    await foreach (var (due, d) in q.Reader.ReadAllAsync())
                    {
                        var wait = due - sw.ElapsedMilliseconds;
                        if (wait > 0) await Task.Delay((int)wait);
                        await to.WriteAsync(d);
                    }
                }
                catch { }
            });
            try
            {
                var buf = new byte[65536];
                int n;
                while ((n = await from.ReadAsync(buf)) > 0) q.Writer.TryWrite((sw.ElapsedMilliseconds + ms, buf[..n]));
            }
            catch { }
            q.Writer.TryComplete();
            await writer;
            to.Dispose();
        }
    }

    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string n, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);

        [StructLayout(LayoutKind.Sequential)]
        private struct DCB
        {
            public int DCBlength; public uint BaudRate; public uint Flags; public ushort wReserved, XonLim, XoffLim;
            public byte ByteSize, Parity, StopBits; public sbyte XonChar, XoffChar, ErrorChar, EofChar, EvtChar; public ushort wReserved1;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetCommState(SafeFileHandle h, ref DCB d);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetCommState(SafeFileHandle h, ref DCB d);

        public static void SetCommState(string path, uint baud)
        {
            using var h = CreateFile(path, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) throw new IOException($"{path} açılamadı: {Marshal.GetLastWin32Error()}");
            var d = new DCB { DCBlength = Marshal.SizeOf<DCB>() };
            if (!GetCommState(h, ref d)) throw new IOException("GetCommState");
            d.BaudRate = baud;
            if (!SetCommState(h, ref d)) throw new IOException("SetCommState");
        }
    }
}

/// <summary>
/// ATmega328P + Optiboot taklidi (Uno). DTR yükselince reset; 65 ms başlangıç + 375 ms LED yanıp sönme (UART
/// okunmaz, 2 bayt FIFO, fazlası taşma ile kaybolur); 1 sn watchdog her geçerli baytta yenilenir; EOP (0x20)
/// hatasında bootloader biter. Yalnız 115200 8N1'de anlar. Tek bölüm: STK500v1 temel komutları, imza 1E 95 0F.
/// </summary>
internal sealed class FakeOptiboot
{
    private readonly Action<byte[]> _tx;
    private readonly object _l = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly List<byte> _rx = [], _fifo = [];
    private int _baud;
    private bool _dtr, _inBoot;
    private long _resetAt = long.MinValue / 2, _wdtDeadline;
    private int _addr;

    public readonly byte[] Flash = Enumerable.Repeat((byte)0xFF, 32768).ToArray();
    public int Resets, Syncs, PagesWritten, PagesRead, Lost;

    public FakeOptiboot(int baud, Action<byte[]> tx) { _baud = baud; _tx = tx; }

    public void SetBaud(int baud) { lock (_l) _baud = baud; }

    public void SetDtr(bool dtr)
    {
        lock (_l)
        {
            if (dtr && !_dtr) // DTR aktif → 100 nF üzerinden RESET darbesi
            {
                Resets++;
                _inBoot = true;
                _rx.Clear(); _fifo.Clear();
                _resetAt = _sw.ElapsedMilliseconds;
                _wdtDeadline = _resetAt + 440 + 1000;
                _ = Task.Run(async () => { await Task.Delay(450); Rx([]); }); // LED bitince FIFO'daki baytları işle
            }
            _dtr = dtr;
        }
    }

    public void Rx(ReadOnlySpan<byte> data)
    {
        byte[]? reply = null;
        lock (_l)
        {
            long now = _sw.ElapsedMilliseconds;
            if (_inBoot && now > _wdtDeadline) _inBoot = false;
            if (!_inBoot || _baud != 115200 || now < _resetAt + 65) { Lost += data.Length; return; }
            if (now < _resetAt + 440)
            {
                foreach (var b in data) { if (_fifo.Count < 2) _fifo.Add(b); else Lost++; }
                return;
            }
            _rx.AddRange(_fifo); _fifo.Clear();
            _rx.AddRange(data.ToArray());
            if (data.Length > 0) _wdtDeadline = now + 1000;
            var o = new List<byte>();
            while (_inBoot && TryCommand(o)) { }
            if (o.Count > 0) reply = o.ToArray();
        }
        if (reply is not null) _tx(reply);
    }

    private bool TryCommand(List<byte> o)
    {
        if (_rx.Count == 0) return false;
        int need = _rx[0] switch
        {
            0x41 => 3, 0x42 => 22, 0x45 => 7, 0x55 => 4, 0x56 => 6,
            0x64 => _rx.Count >= 3 ? 5 + ((_rx[1] << 8) | _rx[2]) : int.MaxValue,
            0x74 => 5,
            _ => 2, // 0x30 GET_SYNC, 0x50 ENTER, 0x51 LEAVE, 0x75 READ_SIGN …
        };
        if (_rx.Count < need) return false;
        var cmd = _rx.Take(need).ToArray();
        _rx.RemoveRange(0, need);
        if (cmd[^1] != 0x20) { _inBoot = false; _rx.Clear(); Lost += cmd.Length; return false; } // verifySpace → WDT → uygulama
        o.Add(0x14);
        switch (cmd[0])
        {
            case 0x30: Syncs++; break;
            case 0x41: o.Add(cmd[1] switch { 0x81 => 8, _ => 3 }); break;
            case 0x55: _addr = (cmd[1] | (cmd[2] << 8)) * 2; break;
            case 0x56: o.Add(0x00); break;
            case 0x64: Array.Copy(cmd, 4, Flash, _addr, (cmd[1] << 8) | cmd[2]); PagesWritten++; break;
            case 0x74: o.AddRange(Flash.AsSpan(_addr, (cmd[1] << 8) | cmd[2]).ToArray()); PagesRead++; break;
            case 0x75: o.AddRange([0x1E, 0x95, 0x0F]); break;
            case 0x51: _inBoot = false; break;
        }
        o.Add(0x10);
        return true;
    }
}

/// <summary>Host tarafında gerçek COM5 yerine sahte Uno.</summary>
internal sealed class FakeUnoEndpoint : ISerialEndpoint
{
    private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>();
    private byte[]? _cur;
    private int _pos;

    public FakeOptiboot Boot { get; }
    public List<SerialConfig> AppliedConfigs { get; } = [];

    public FakeUnoEndpoint(SerialConfig initial)
    {
        AppliedConfigs.Add(initial);
        Boot = new FakeOptiboot(initial.Baud, b => _out.Writer.TryWrite(b));
    }

    public event Action<SerialConfig>? ConfigChanged { add { } remove { } }
    public event Action<SerialLines>? LinesChanged { add { } remove { } }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (_cur is null || _pos >= _cur.Length)
        {
            if (!await _out.Reader.WaitToReadAsync(ct)) return 0;
            if (_out.Reader.TryRead(out _cur)) _pos = 0;
        }
        int n = Math.Min(buffer.Length, _cur.Length - _pos);
        _cur.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) { Boot.Rx(data.Span); return ValueTask.CompletedTask; }
    public void ApplyConfig(SerialConfig config) { lock (AppliedConfigs) AppliedConfigs.Add(config); Boot.SetBaud(config.Baud); }
    public void ApplyLines(SerialLines lines) => Boot.SetDtr(lines.HasFlag(SerialLines.Dtr));
    public ValueTask DisposeAsync() { _out.Writer.TryComplete(); return ValueTask.CompletedTask; }
}
