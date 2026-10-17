using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tme.Core.Devices;

/// <summary>
/// com0com "escape modu" (IOCTL_SERIAL_LSRMST_INSERT + com0com uzantısı) akışını çözer. Sanal çiftin bizdeki ucunda (CNCBn)
/// açılınca sürücü, karşı uçtaki uygulamanın SetCommState (baud: RBR, hat: RLC) ve RTS/DTR (MST: CTS/DSR olarak)
/// değişikliklerini veri akışına kaçış dizileri olarak ekler. Ayrıştırıcı durumludur: diziler okuma sınırında bölünebilir.
/// </summary>
public sealed class Com0comEscapeParser(byte escapeChar)
{
    public const byte LsrMstEscape = 0x00, LsrMstLsrData = 0x01, LsrMstLsrNoData = 0x02, LsrMstMst = 0x03;
    public const byte InsertRbr = 16, InsertRlc = 17;

    public abstract record Event;
    public sealed record BaudEvent(uint Baud) : Event;
    /// <summary>com0com C0CE_INSERT_RLC sırası (cncext.h): WordLength, Parity (0 N,1 O,2 E,3 M,4 S), StopBits (0=1,1=1.5,2=2).</summary>
    public sealed record LineControlEvent(byte WordLength, byte Parity, byte StopBits) : Event;
    /// <summary>Modem durum yazmacı: CTS 0x10, DSR 0x20, RI 0x40, DCD 0x80.</summary>
    public sealed record ModemStatusEvent(byte Msr) : Event;

    public byte EscapeChar { get; } = escapeChar;
    private int _state; // 0 normal, 1 kaçıştan sonra, 2 parametre topluyor
    private byte _code;
    private readonly byte[] _param = new byte[4];
    private int _need, _have;

    public void Feed(ReadOnlySpan<byte> input, List<byte> data, List<Event> events)
    {
        foreach (byte b in input)
        {
            switch (_state)
            {
                case 0:
                    if (b == EscapeChar) _state = 1; else data.Add(b);
                    break;
                case 1:
                    _code = b;
                    _need = b switch
                    {
                        LsrMstEscape => 0, LsrMstLsrData => 2, LsrMstLsrNoData => 1, LsrMstMst => 1,
                        InsertRbr => 4, InsertRlc => 3, _ => 0,
                    };
                    _have = 0;
                    if (b == LsrMstEscape) { data.Add(EscapeChar); _state = 0; }
                    else if (_need == 0) _state = 0; // bilinmeyen kod: yok say
                    else _state = 2;
                    break;
                case 2:
                    _param[_have++] = b;
                    if (_have < _need) break;
                    _state = 0;
                    switch (_code)
                    {
                        case LsrMstLsrData: data.Add(_param[1]); break;
                        case LsrMstMst: events.Add(new ModemStatusEvent(_param[0])); break;
                        case InsertRbr: events.Add(new BaudEvent(BinaryPrimitives.ReadUInt32LittleEndian(_param))); break;
                        case InsertRlc: events.Add(new LineControlEvent(_param[0], _param[1], _param[2])); break;
                    }
                    break;
            }
        }
    }

    public static string ParityName(byte p) => p switch { 1 => "Odd", 2 => "Even", 3 => "Mark", 4 => "Space", _ => "None" };
    public static string StopBitsName(byte s) => s switch { 1 => "OnePointFive", 2 => "Two", _ => "One" };
}

/// <summary>
/// Controller tarafı sanal COM ucu: com0com çiftinin bizdeki ucunu (\\.\CNCBn) açar. Yerel uygulama karşı ucu
/// (COMx) açar; ayar ve hat değişiklikleri escape modu ile izlenir, uzak CTS/DSR bizim RTS/DTR'mize yansıtılır
/// (com0com varsayılan pin eşlemesi: RTS→CTS, DTR→DSR+DCD).
/// </summary>
public sealed class Com0comEndpoint : ISerialEndpoint
{
    private const byte Escape = 0xFF;
    private readonly SafeFileHandle _handle;
    private readonly FileStream _fs;
    private readonly Com0comEscapeParser _parser = new(Escape);
    private readonly List<byte> _pending = [];
    private int _pendingPos;
    private SerialConfig _config = new();
    private SerialLines _lastOut = (SerialLines)0xFF;
    private readonly List<Com0comEscapeParser.Event> _initialEvents = [];
    private readonly string _tag;

    public event Action<SerialConfig>? ConfigChanged;
    public event Action<SerialLines>? LinesChanged;

    /// <param name="devicePath">Ör. \\.\CNCB0</param>
    public Com0comEndpoint(string devicePath)
    {
        _tag = "ctrl " + devicePath.Replace(@"\\.\", "");
        _handle = Native.CreateFile(devicePath, Native.GENERIC_READ | Native.GENERIC_WRITE, 0, IntPtr.Zero,
            Native.OPEN_EXISTING, Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (_handle.IsInvalid)
        {
            var err = new Win32Exception();
            SerialTrace.Current?.Event(_tag, $"open BAŞARISIZ win32={err.NativeErrorCode}");
            throw new IOException($"{devicePath} açılamadı: {err.Message}");
        }
        try
        {
            var to = new Native.COMMTIMEOUTS
            {
                ReadIntervalTimeout = uint.MaxValue, ReadTotalTimeoutMultiplier = uint.MaxValue,
                ReadTotalTimeoutConstant = uint.MaxValue - 1,
            };
            if (!Native.SetCommTimeouts(_handle, ref to)) throw new Win32Exception();
            EnableEscapeMode();
            _fs = new FileStream(_handle, FileAccess.ReadWrite, 0, isAsync: true);
        }
        catch (Exception ex)
        {
            SerialTrace.Current?.Error(_tag, "open", ex);
            _handle.Dispose();
            throw;
        }
        SerialTrace.Current?.Event(_tag, "open tamam (escape modu)");
    }

    private void EnableEscapeMode()
    {
        // giriş (com0com include/cncext.h): escapeChar(1) · "c0c\0"(4) · seçenekler:u32
        const uint opts = Native.C0CE_INSERT_ENABLE_LSR | Native.C0CE_INSERT_ENABLE_MST | Native.C0CE_INSERT_ENABLE_RBR
                          | Native.C0CE_INSERT_ENABLE_RLC | Native.C0CE_INSERT_IOCTL_GET;
        var inBuf = new byte[9];
        inBuf[0] = Escape;
        "c0c\0"u8.CopyTo(inBuf.AsSpan(1));
        BinaryPrimitives.WriteUInt32LittleEndian(inBuf.AsSpan(5), opts);
        // IOCTL_GET: sürücü güncel durumu kaçış dizileri olarak döndürür (LSR 3 + MST 3 + RBR 6 + RLC 5 bayt);
        // tampon bundan küçükse STATUS_BUFFER_TOO_SMALL.
        var outBuf = new byte[3 + 3 + 6 + 5];
        if (!Native.DeviceIoControlSync(_handle, Native.IOCTL_SERIAL_LSRMST_INSERT, inBuf, outBuf, out int returned))
            throw new IOException("Sanal COM escape modu açılamadı (com0com sürümü eski olabilir): " + new Win32Exception().Message);
        var initial = new List<Com0comEscapeParser.Event>();
        _parser.Feed(outBuf.AsSpan(0, returned), _pending, initial);
        _initialEvents.AddRange(InitialStateEvents(initial));
        SerialTrace.Current?.Event(_tag, $"açılış durumu (IOCTL_GET): {string.Join(", ", initial)}; iletilecek: {_initialEvents.Count}");
    }

    /// <summary>
    /// Açılış durumundan (IOCTL_GET) uzağa gidecek olaylar. com0com RBR'yi yalnız baud DEĞİŞİNCE eklediği için açılış
    /// durumu iletilmelidir; tek istisna 1200: hiç açılmamış com0com ucunun varsayılanıdır ve uzaktaki Leonardo/Micro'da
    /// (DTR kapalıyken 1200) bootloader'ı tetikler. Bilinen bedel: uygulama portu tam da 1200'de açarsa uzağa gitmez.
    /// </summary>
    internal static IEnumerable<Com0comEscapeParser.Event> InitialStateEvents(IEnumerable<Com0comEscapeParser.Event> events) =>
        events.Where(e => e is not Com0comEscapeParser.BaudEvent { Baud: 1200 });

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_initialEvents.Count > 0) // açılıştaki durum: aboneler bağlandıktan sonra bildirilir
        {
            foreach (var e in _initialEvents) OnEvent(e);
            _initialEvents.Clear();
        }
        var raw = new byte[4096];
        while (_pendingPos >= _pending.Count)
        {
            _pending.Clear();
            _pendingPos = 0;
            int n;
            try { n = await _fs.ReadAsync(raw, ct).ConfigureAwait(false); }
            catch (Exception ex) when (_handle.IsClosed)
            {
                SerialTrace.Current?.Event(_tag, $"okuma bitti (kapanış): {ex.GetType().Name}");
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SerialTrace.Current?.Error(_tag, "okuma", ex);
                throw;
            }
            var events = new List<Com0comEscapeParser.Event>();
            _parser.Feed(raw.AsSpan(0, n), _pending, events);
            foreach (var e in events) OnEvent(e);
        }
        int take = Math.Min(buffer.Length, _pending.Count - _pendingPos);
        for (int i = 0; i < take; i++) buffer.Span[i] = _pending[_pendingPos + i];
        _pendingPos += take;
        SerialTrace.Current?.Data(_tag, "app→köprü", buffer.Span[..take]);
        return take;
    }

    private void OnEvent(Com0comEscapeParser.Event e)
    {
        SerialTrace.Current?.Event(_tag, $"app olayı {e}");
        switch (e)
        {
            case Com0comEscapeParser.BaudEvent b when b.Baud > 0 && b.Baud != _config.Baud:
                _config = _config with { Baud = (int)b.Baud };
                ConfigChanged?.Invoke(_config);
                break;
            case Com0comEscapeParser.LineControlEvent lc:
                var c = _config with
                {
                    DataBits = lc.WordLength is >= 5 and <= 8 ? lc.WordLength : 8,
                    Parity = Com0comEscapeParser.ParityName(lc.Parity),
                    StopBits = Com0comEscapeParser.StopBitsName(lc.StopBits),
                };
                if (c != _config) { _config = c; ConfigChanged?.Invoke(_config); }
                break;
            case Com0comEscapeParser.ModemStatusEvent m:
                // Bizim CTS = uygulamanın RTS'i, bizim DSR = uygulamanın DTR'i.
                var l = SerialLines.None;
                if ((m.Msr & 0x10) != 0) l |= SerialLines.Rts;
                if ((m.Msr & 0x20) != 0) l |= SerialLines.Dtr;
                if (l != _lastOut) { _lastOut = l; LinesChanged?.Invoke(l); }
                break;
        }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        SerialTrace.Current?.Data(_tag, "köprü→app", data.Span);
        return _fs.WriteAsync(data, ct);
    }

    public void ApplyConfig(SerialConfig config) { } // ayar uygulamanın tarafında; burada yok sayılır

    public void ApplyLines(SerialLines lines)
    {
        bool a = Native.EscapeCommFunction(_handle, lines.HasFlag(SerialLines.Cts) ? Native.SETRTS : Native.CLRRTS);
        bool b = Native.EscapeCommFunction(_handle, lines.HasFlag(SerialLines.Dsr) ? Native.SETDTR : Native.CLRDTR);
        SerialTrace.Current?.Event(_tag, $"uzak giriş hatları {lines} → app CTS={(lines.HasFlag(SerialLines.Cts) ? 1 : 0)} " +
            $"DSR={(lines.HasFlag(SerialLines.Dsr) ? 1 : 0)} ({(a && b ? "ok" : "BAŞARISIZ")})");
    }

    private int _disposed;

    /// <summary>Uç tutamacını kapatır (birden çok çağrı güvenli). Bekleyen okuma/yazma iptal olur; uç yeniden açılabilir.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _fs.DisposeAsync().ConfigureAwait(false); } catch { }
        _handle.Dispose();
        SerialTrace.Current?.Event(_tag, "close");
    }

    private static class Native
    {
        public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
        public const uint IOCTL_SERIAL_LSRMST_INSERT = 0x001B007C;
        // com0com include/cncext.h (2.2.2.0)
        public const uint C0CE_INSERT_IOCTL_GET = 0x01000000, C0CE_INSERT_ENABLE_LSR = 0x01, C0CE_INSERT_ENABLE_MST = 0x02,
            C0CE_INSERT_ENABLE_RBR = 0x0100, C0CE_INSERT_ENABLE_RLC = 0x0200;
        public const uint SETRTS = 3, CLRRTS = 4, SETDTR = 5, CLRDTR = 6;
        private const int ERROR_IO_PENDING = 997;

        [StructLayout(LayoutKind.Sequential)]
        public struct COMMTIMEOUTS
        {
            public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier, ReadTotalTimeoutConstant,
                WriteTotalTimeoutMultiplier, WriteTotalTimeoutConstant;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCommTimeouts(SafeFileHandle h, ref COMMTIMEOUTS t);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EscapeCommFunction(SafeFileHandle h, uint func);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern unsafe bool DeviceIoControl(SafeFileHandle h, uint code, byte* inBuf, int inLen, byte* outBuf,
            int outLen, out int returned, NativeOverlapped* ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern unsafe bool GetOverlappedResult(SafeFileHandle h, NativeOverlapped* ov, out int transferred, bool wait);

        /// <summary>Overlapped açılmış tutamaçta eşzamanlı DeviceIoControl.</summary>
        public static unsafe bool DeviceIoControlSync(SafeFileHandle h, uint code, byte[] inBuf, byte[] outBuf, out int returned)
        {
            using var ev = new ManualResetEvent(false);
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            fixed (byte* pi = inBuf)
            fixed (byte* po = outBuf)
            {
                if (DeviceIoControl(h, code, pi, inBuf.Length, po, outBuf.Length, out returned, &ov)) return true;
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                return GetOverlappedResult(h, &ov, out returned, true);
            }
        }
    }
}
