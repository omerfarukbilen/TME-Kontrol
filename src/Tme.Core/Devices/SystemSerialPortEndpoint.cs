using System.ComponentModel;
using System.IO.Ports;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Tme.Core.Tunnels;

namespace Tme.Core.Devices;

/// <summary>
/// Host tarafı gerçek COM portu ucu (doğrudan Win32). Ayar ve RTS/DTR/BREAK uygular, CTS/DSR/DCD bildirir.
/// <para>
/// Neden System.IO.Ports.SerialPort değil: onun DtrEnable ayarlayıcısı her çağrıda SetCommState de yapar ve
/// BreakState her çağrıda Set/ClearCommBreak gönderir. USB-CDC kartlarda (Uno 16U2 vb.) SetCommState sürücüde
/// SET_LINE_CODING isteğine dönüşür; 16U2 her birinde USART'ı kapatıp yeniden kurar. Uzak avrdude'un reset darbesi
/// (DTR+RTS aktif → pasif) bu yüzden host'ta, avrdude'un yerelde yaptığından (yalnız EscapeCommFunction) farklı ve
/// bootloader penceresinin içine düşen ek USB istekleri üretiyordu. Burada hat değişikliği yalnız DEĞİŞEN pin için
/// EscapeCommFunction'dır; SetCommState yalnız açılışta ve ayar gerçekten değişince çağrılır.
/// </para>
/// </summary>
public sealed class SystemSerialPortEndpoint : ISerialEndpoint
{
    private readonly SafeFileHandle _h;
    private readonly FileStream _fs;
    private readonly string _tag;
    private readonly object _lock = new();
    private readonly Thread _pinThread;
    private SerialConfig _config;
    private SerialLines _out; // şu an etkin çıkışlar (DTR/RTS/BREAK)
    private SerialLines _lastInputs = (SerialLines)0xFF;
    private volatile bool _closing;

    public event Action<SerialConfig>? ConfigChanged { add { } remove { } }
    public event Action<SerialLines>? LinesChanged;

    public SystemSerialPortEndpoint(string portName, SerialConfig cfg)
    {
        _tag = "host " + portName;
        var tr = SerialTrace.Current;
        string path = portName.StartsWith(@"\\.\", StringComparison.Ordinal) ? portName : @"\\.\" + portName;
        _h = Native.CreateFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE, 0, IntPtr.Zero, Native.OPEN_EXISTING,
            Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (_h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            tr?.Event(_tag, $"open BAŞARISIZ win32={err}");
            if (err == Native.ERROR_ACCESS_DENIED) throw new UnauthorizedAccessException($"{portName} kullanımda.");
            throw new IOException($"{portName} açılamadı: {new Win32Exception(err).Message}");
        }
        try
        {
            // Açılışta DTR/RTS pasif: uzak uygulama hatları açana kadar Arduino gibi kartlar sıfırlanmaz.
            _config = cfg;
            SetState(cfg, SerialLines.None, "open");
            Escape(Native.CLRDTR, "open CLRDTR");
            if (!IsRtsHandshake(cfg)) Escape(Native.CLRRTS, "open CLRRTS");
            var to = new Native.COMMTIMEOUTS // en az bir bayt gelince dön
            {
                ReadIntervalTimeout = uint.MaxValue, ReadTotalTimeoutMultiplier = uint.MaxValue,
                ReadTotalTimeoutConstant = uint.MaxValue - 1,
            };
            if (!Native.SetCommTimeouts(_h, ref to)) throw new Win32Exception();
            if (!Native.SetCommMask(_h, Native.EV_CTS | Native.EV_DSR | Native.EV_RLSD)) throw new Win32Exception();
            _fs = new FileStream(_h, FileAccess.ReadWrite, 0, isAsync: true);
        }
        catch (Exception ex)
        {
            tr?.Error(_tag, "open", ex);
            _h.Dispose();
            throw;
        }
        tr?.Event(_tag, $"open tamam {Describe(cfg)} DTR=0 RTS=0");
        _pinThread = new Thread(PinLoop) { IsBackground = true, Name = "TME seri pin " + portName };
        _pinThread.Start();
    }

    private static bool IsRtsHandshake(SerialConfig c) =>
        SerialStream.ParseHandshake(c.Handshake) is Handshake.RequestToSend or Handshake.RequestToSendXOnXOff;

    internal static string Describe(SerialConfig c) =>
        $"baud={c.Baud} data={c.DataBits} parity={c.Parity} stop={c.StopBits} hs={c.Handshake}";

    /// <summary>Ayar + mevcut çıkış hatlarıyla tutarlı DCB (SetCommState hatları değiştirmesin).</summary>
    internal static void BuildDcb(ref Native.DCB d, SerialConfig c, SerialLines outputs)
    {
        var parity = SerialStream.ParseParity(c.Parity);
        var hs = SerialStream.ParseHandshake(c.Handshake);
        bool rtsHs = hs is Handshake.RequestToSend or Handshake.RequestToSendXOnXOff;
        bool xon = hs is Handshake.XOnXOff or Handshake.RequestToSendXOnXOff;
        d.DCBlength = (uint)Marshal.SizeOf<Native.DCB>();
        d.BaudRate = (uint)c.Baud;
        d.ByteSize = (byte)c.DataBits;
        d.Parity = (byte)parity; // None 0, Odd 1, Even 2, Mark 3, Space 4 (DCB ile aynı)
        d.StopBits = SerialStream.ParseStopBits(c.StopBits) switch { StopBits.OnePointFive => 1, StopBits.Two => 2, _ => 0 };
        uint f = 1; // fBinary
        if (parity != Parity.None) f |= 1u << 1; // fParity
        if (rtsHs) f |= 1u << 2; // fOutxCtsFlow
        if (outputs.HasFlag(SerialLines.Dtr)) f |= 1u << 4; // fDtrControl = ENABLE, değilse DISABLE
        if (xon) f |= (1u << 8) | (1u << 9); // fOutX, fInX
        f |= (rtsHs ? 2u : outputs.HasFlag(SerialLines.Rts) ? 1u : 0u) << 12; // fRtsControl
        d.Flags = f; // fAbortOnError = 0: hata G/Ç'yi durdurmaz
        d.XonChar = 0x11; d.XoffChar = 0x13;
        d.ErrorChar = 0; d.EofChar = 0; d.EvtChar = 0;
    }

    private void SetState(SerialConfig c, SerialLines outputs, string why)
    {
        var d = new Native.DCB { DCBlength = (uint)Marshal.SizeOf<Native.DCB>() };
        if (!Native.GetCommState(_h, ref d)) throw new Win32Exception();
        BuildDcb(ref d, c, outputs);
        bool ok = Native.SetCommState(_h, ref d);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        SerialTrace.Current?.Event(_tag, $"SetCommState ({why}) {Describe(c)} dtrCtl={(outputs.HasFlag(SerialLines.Dtr) ? 1 : 0)} " +
            $"rtsCtl={(d.Flags >> 12) & 3} → {(ok ? "ok" : "BAŞARISIZ win32=" + err)}");
        if (!ok) throw new IOException($"Seri ayar uygulanamadı ({Describe(c)}): {new Win32Exception(err).Message}");
    }

    private void Escape(uint func, string what)
    {
        bool ok = Native.EscapeCommFunction(_h, func);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        SerialTrace.Current?.Event(_tag, $"EscapeCommFunction {what} → {(ok ? "ok" : "BAŞARISIZ win32=" + err)}");
        if (!ok) throw new IOException($"{what} uygulanamadı: {new Win32Exception(err).Message}");
    }

    public void ApplyConfig(SerialConfig config)
    {
        lock (_lock)
        {
            if (config == _config)
            {
                SerialTrace.Current?.Event(_tag, $"ApplyConfig aynı, atlandı ({Describe(config)})");
                return;
            }
            SetState(config, _out, "ApplyConfig");
            _config = config;
        }
    }

    public void ApplyLines(SerialLines lines)
    {
        lock (_lock)
        {
            var want = lines & SerialLines.Outputs;
            if (IsRtsHandshake(_config)) want = (want & ~SerialLines.Rts) | (_out & SerialLines.Rts); // RTS sürücüde
            var changed = want ^ _out;
            if (changed == SerialLines.None)
            {
                SerialTrace.Current?.Event(_tag, $"ApplyLines {lines} değişiklik yok, atlandı");
                return;
            }
            // Sıra avrdude'un serial_set_dtr_rts'iyle aynı: önce DTR, sonra RTS. Yalnız değişen pin.
            if (changed.HasFlag(SerialLines.Dtr))
            {
                bool on = want.HasFlag(SerialLines.Dtr);
                Escape(on ? Native.SETDTR : Native.CLRDTR, on ? "SETDTR" : "CLRDTR");
                _out ^= SerialLines.Dtr;
            }
            if (changed.HasFlag(SerialLines.Rts))
            {
                bool on = want.HasFlag(SerialLines.Rts);
                Escape(on ? Native.SETRTS : Native.CLRRTS, on ? "SETRTS" : "CLRRTS");
                _out ^= SerialLines.Rts;
            }
            if (changed.HasFlag(SerialLines.Break))
            {
                bool on = want.HasFlag(SerialLines.Break);
                bool ok = on ? Native.SetCommBreak(_h) : Native.ClearCommBreak(_h);
                int err = ok ? 0 : Marshal.GetLastWin32Error();
                SerialTrace.Current?.Event(_tag, $"{(on ? "SetCommBreak" : "ClearCommBreak")} → {(ok ? "ok" : "BAŞARISIZ win32=" + err)}");
                if (!ok) throw new IOException($"BREAK uygulanamadı: {new Win32Exception(err).Message}");
                _out ^= SerialLines.Break;
            }
        }
    }

    private void PinLoop()
    {
        try
        {
            Thread.Sleep(50); // abonelerin (SerialBridge) bağlanmasına fırsat: ilk durum bildirilir
            if (_closing) return;
            ReportInputs();
            using var ev = new ManualResetEvent(false);
            while (!_closing)
            {
                if (!WaitCommEvent(ev)) break;
                if (_closing) break;
                ReportInputs();
            }
        }
        catch (Exception ex) when (_closing || ex is ObjectDisposedException) { }
        catch (Exception ex) { SerialTrace.Current?.Error(_tag, "pin izleme", ex); }
    }

    private unsafe bool WaitCommEvent(ManualResetEvent ev)
    {
        ev.Reset();
        // Tutamaç async FileStream ile iş parçacığı havuzunun IOCP'sine bağlı: hEvent'in düşük biti 1 olunca
        // tamamlanma IOCP'ye kuyruklanmaz (yoksa havuz bu yığın OVERLAPPED'ını kendi yapısı sanıp çöker).
        var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() | 1 };
        uint mask = 0;
        if (Native.WaitCommEvent(_h, &mask, &ov)) return true;
        if (Marshal.GetLastWin32Error() != Native.ERROR_IO_PENDING) return false;
        // Dispose'da SetCommMask(0) bekleyen WaitCommEvent'i hemen tamamlar.
        return Native.GetOverlappedResult(_h, &ov, out _, true) && !_closing;
    }

    private void ReportInputs()
    {
        if (!Native.GetCommModemStatus(_h, out uint ms)) return;
        // MS_CTS_ON 0x10, MS_DSR_ON 0x20, MS_RLSD_ON 0x80: SerialLines bitleriyle aynı.
        var l = (SerialLines)(ms & (uint)(SerialLines.Cts | SerialLines.Dsr | SerialLines.Dcd));
        if (l == _lastInputs) return;
        _lastInputs = l;
        SerialTrace.Current?.Event(_tag, $"giriş hatları {l}");
        LinesChanged?.Invoke(l);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        int n;
        try { n = await _fs.ReadAsync(buffer, ct).ConfigureAwait(false); }
        catch (Exception ex) when (_closing || _h.IsClosed)
        {
            SerialTrace.Current?.Event(_tag, $"okuma bitti (kapanış): {ex.GetType().Name}");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SerialTrace.Current?.Error(_tag, "port okuma", ex);
            throw;
        }
        SerialTrace.Current?.Data(_tag, "port→köprü", buffer.Span[..n]);
        return n;
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        SerialTrace.Current?.Data(_tag, "köprü→port", data.Span);
        try { await _fs.WriteAsync(data, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SerialTrace.Current?.Error(_tag, "port yazma", ex);
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_closing) return ValueTask.CompletedTask;
        _closing = true;
        try
        {
            Native.SetCommMask(_h, 0); // bekleyen WaitCommEvent'i uyandır
            lock (_lock)
                if (_out.HasFlag(SerialLines.Dtr)) Native.EscapeCommFunction(_h, Native.CLRDTR); // SerialPort.Close ile aynı
        }
        catch { }
        _pinThread.Join(1000);
        try { _fs.Dispose(); } catch { }
        _h.Dispose();
        SerialTrace.Current?.Event(_tag, "close");
        return ValueTask.CompletedTask;
    }

    internal static class Native
    {
        public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
        public const uint SETRTS = 3, CLRRTS = 4, SETDTR = 5, CLRDTR = 6;
        public const uint EV_CTS = 0x0008, EV_DSR = 0x0010, EV_RLSD = 0x0020;
        public const int ERROR_ACCESS_DENIED = 5, ERROR_IO_PENDING = 997;

        [StructLayout(LayoutKind.Sequential)]
        public struct DCB
        {
            public uint DCBlength, BaudRate, Flags;
            public ushort wReserved, XonLim, XoffLim;
            public byte ByteSize, Parity, StopBits;
            public byte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct COMMTIMEOUTS
        {
            public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier, ReadTotalTimeoutConstant,
                WriteTotalTimeoutMultiplier, WriteTotalTimeoutConstant;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCommState(SafeFileHandle h, ref DCB d);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCommState(SafeFileHandle h, ref DCB d);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCommTimeouts(SafeFileHandle h, ref COMMTIMEOUTS t);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EscapeCommFunction(SafeFileHandle h, uint func);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCommBreak(SafeFileHandle h);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ClearCommBreak(SafeFileHandle h);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCommMask(SafeFileHandle h, uint mask);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCommModemStatus(SafeFileHandle h, out uint status);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool WaitCommEvent(SafeFileHandle h, uint* mask, NativeOverlapped* ov);

        [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool GetOverlappedResult(SafeFileHandle h, NativeOverlapped* ov, out int transferred, bool wait);
    }
}
