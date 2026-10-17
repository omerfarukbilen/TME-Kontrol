using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Tme.Core.Ether;

/// <summary>
/// Yerel TAP-Windows6 (tap0901, OpenVPN'in imzalı sürücüsü) sanal adaptörü. Çerçeveleri overlapped I/O ile okur/yazar.
/// Sürücü yoksa <see cref="Detect"/> <c>missing</c> döndürür; donanıma dokunulmaz (çökme yok).
/// Adaptör kurulumu/yeniden adlandırma bu sınıfın dışındadır; yalnızca durum tespiti + açma.
/// </summary>
public sealed class TapAdapter : IFrameChannel
{
    // TAP_WIN_IOCTL_SET_MEDIA_STATUS = CTL_CODE(FILE_DEVICE_UNKNOWN=0x22, 6, METHOD_BUFFERED=0, FILE_ANY_ACCESS)
    private const uint TapIoctlSetMediaStatus = (0x22u << 16) | (6u << 2);
    private const string TapComponentId = "tap0901";
    private const string PreferredName = "TME Uzak Ağ";
    private const string NetClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    private const string NetworkConnKey = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    public const string InstallHint = "https://build.openvpn.net/downloads/releases/ (tap-windows6)";

    private readonly SafeFileHandle _handle;
    private readonly FileStream _stream;
    private readonly byte[] _readBuf = new byte[1522];

    public string AdapterName { get; }
    public string Guid { get; }

    private TapAdapter(SafeFileHandle handle, string name, string guid)
    {
        _handle = handle;
        AdapterName = name;
        Guid = guid;
        _stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 1, isAsync: true);
        // Medya durumunu "bağlı" yap (aksi halde çerçeve akmaz).
        var on = new byte[4] { 1, 0, 0, 0 };
        if (!DeviceIoControl(handle, TapIoctlSetMediaStatus, on, 4, on, 4, out _, IntPtr.Zero))
            throw new IOException("TAP medya durumu ayarlanamadı: " + Marshal.GetLastWin32Error());
    }

    /// <summary>TAP adaptörünü açar (gerçek donanım). Yoksa/erişilemezse istisna.</summary>
    public static TapAdapter Open()
    {
        var found = FindAdapter() ?? throw new IOException("TAP-Windows6 adaptörü bulunamadı. Sürücü kurulu değil.");
        string path = $@"\\.\Global\{found.Guid}.tap";
        var handle = CreateFile(path,
            0x80000000 | 0x40000000 /*GENERIC_READ|WRITE*/, 0,
            IntPtr.Zero, 3 /*OPEN_EXISTING*/,
            0x40000000 | 0x80 /*FILE_FLAG_OVERLAPPED | FILE_ATTRIBUTE_SYSTEM*/, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"TAP açılamadı ({path}): {Marshal.GetLastWin32Error()}");
        return new TapAdapter(handle, found.Name, found.Guid);
    }

    /// <summary>Donanıma dokunmadan sürücü durumunu bildirir.</summary>
    public static DriverInfo Detect()
    {
        try
        {
            var found = FindAdapter();
            if (found is null)
                return new DriverInfo { Id = "tap", Name = "TAP-Windows6 · TME Uzak Ağ", Side = "local",
                    Status = DriverStatus.Missing, Detail = "TAP-Windows6 sanal adaptörü kurulu değil.", InstallUrl = InstallHint };
            return new DriverInfo { Id = "tap", Name = $"TAP-Windows6 · {found.Name}", Side = "local",
                Status = DriverStatus.Ok, Version = found.Version, Detail = found.Guid };
        }
        catch (Exception ex)
        {
            return new DriverInfo { Id = "tap", Name = "TAP-Windows6 · TME Uzak Ağ", Side = "local",
                Status = DriverStatus.Error, Detail = ex.Message, InstallUrl = InstallHint };
        }
    }

    private sealed record Adapter(string Guid, string Name, string? Version);

    /// <summary>Kayıt defterinden tap0901 adaptörünü bulur; "TME Uzak Ağ" varsa onu tercih eder.</summary>
    private static Adapter? FindAdapter()
    {
        using var classKey = Registry.LocalMachine.OpenSubKey(NetClassKey);
        if (classKey is null) return null;

        Adapter? first = null, preferred = null;
        foreach (var sub in classKey.GetSubKeyNames())
        {
            if (!int.TryParse(sub, out _)) continue; // 0000, 0001, ...
            using var k = classKey.OpenSubKey(sub);
            if (k is null) continue;
            if (!string.Equals(k.GetValue("ComponentId") as string, TapComponentId, StringComparison.OrdinalIgnoreCase)) continue;
            if (k.GetValue("NetCfgInstanceId") is not string guid) continue;
            string ver = (k.GetValue("DriverVersion") as string) ?? "";
            string name = ConnectionName(guid) ?? guid;
            var a = new Adapter(guid, name, string.IsNullOrEmpty(ver) ? null : ver);
            first ??= a;
            if (string.Equals(name, PreferredName, StringComparison.OrdinalIgnoreCase)) preferred = a;
        }
        return preferred ?? first;
    }

    private static string? ConnectionName(string guid)
    {
        using var conn = Registry.LocalMachine.OpenSubKey($@"{NetworkConnKey}\{guid}\Connection");
        return conn?.GetValue("Name") as string;
    }

    public async ValueTask<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        int n = await _stream.ReadAsync(_readBuf, ct).ConfigureAwait(false);
        if (n <= 0) return null;
        return _readBuf.AsSpan(0, n).ToArray();
    }

    public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        => _stream.WriteAsync(frame, ct);

    public ValueTask DisposeAsync()
    {
        try { _stream.Dispose(); } catch { }
        try { _handle.Dispose(); } catch { }
        return ValueTask.CompletedTask;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, out uint returned, IntPtr overlapped);
}
