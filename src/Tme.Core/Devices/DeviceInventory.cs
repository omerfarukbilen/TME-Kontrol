using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Tme.Core.Devices;

/// <summary>Cihaz kaynağı (gerçekte SetupAPI; testte sahte).</summary>
public interface IDeviceSource
{
    IReadOnlyList<HostDevice> Enumerate();
}

/// <summary>
/// Host: COM + USB cihazlarını listeler ve değişiklikleri (takma/çıkarma) yoklayarak <see cref="Changed"/> olayı üretir.
/// Port açarak "kullanımda mı" yoklaması YAPMAZ (DTR'yi oynatıp kartları sıfırlayabilir); kullanımda bilgisi
/// köprü durumundan ve usbipd'den gelir.
/// </summary>
public sealed class DeviceInventory : IDisposable
{
    private readonly IDeviceSource _source;
    private readonly TimeSpan _interval;
    private readonly object _lock = new();
    private IReadOnlyList<HostDevice> _current = [];
    private string _signature = "";
    private System.Threading.Timer? _timer;

    public DeviceInventory(IDeviceSource? source = null, TimeSpan? pollInterval = null)
    {
        _source = source ?? new SetupApiDeviceSource();
        _interval = pollInterval ?? TimeSpan.FromSeconds(2);
    }

    public IReadOnlyList<HostDevice> Current { get { lock (_lock) return _current; } }
    public event Action<IReadOnlyList<HostDevice>>? Changed;

    public void Start()
    {
        Refresh();
        _timer ??= new System.Threading.Timer(_ => { try { Refresh(); } catch { } }, null, _interval, _interval);
    }

    /// <summary>Yeniden listeler; değiştiyse true ve <see cref="Changed"/>.</summary>
    public bool Refresh()
    {
        IReadOnlyList<HostDevice> list;
        try { list = _source.Enumerate(); }
        catch { list = []; }
        var sig = string.Join("|", list.Select(d => $"{d.DeviceId}/{d.Name}/{d.Present}/{d.InUse}/{d.SerialPort}"));
        lock (_lock)
        {
            if (sig == _signature) return false;
            _signature = sig;
            _current = list;
        }
        Changed?.Invoke(list);
        return true;
    }

    public void Dispose() => _timer?.Dispose();
}

/// <summary>SetupAPI ile COM (Ports sınıfı) ve USB cihazları. Yalnız okur.</summary>
public sealed class SetupApiDeviceSource : IDeviceSource
{
    private static readonly Guid PortsClass = new("4D36E978-E325-11CE-BFC1-08002BE10318");
    private static readonly Regex VidPid = new(@"VID_([0-9A-F]{4}).PID_([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Location = new(@"Port_#(\d+)\.Hub_#(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IReadOnlyList<HostDevice> Enumerate()
    {
        var com = new List<HostDevice>();
        foreach (var d in Devices(PortsClass, null, Native.DIGCF_PRESENT))
        {
            var port = d.PortName;
            if (port is null || !port.StartsWith("COM", StringComparison.OrdinalIgnoreCase)) continue;
            if (d.HardwareIds.Any(h => h.Contains("com0com", StringComparison.OrdinalIgnoreCase))) continue; // sanal çiftler
            var (vid, pid) = ParseVidPid(d.HardwareIds);
            var name = d.FriendlyName ?? d.Description ?? port;
            com.Add(new HostDevice
            {
                DeviceId = HostDevice.SerialId(port), Kind = "serial", Name = name, Port = port.ToUpperInvariant(),
                Vid = vid, Pid = pid, Description = vid is null ? port : $"{port} · {vid}:{pid}",
            });
        }

        var usb = new List<HostDevice>();
        foreach (var d in Devices(null, "USB", Native.DIGCF_PRESENT | Native.DIGCF_ALLCLASSES))
        {
            var hw = d.HardwareIds.FirstOrDefault() ?? "";
            if (!hw.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase) || hw.Contains("&MI_", StringComparison.OrdinalIgnoreCase)) continue;
            if (d.CompatibleIds.Any(c => c.StartsWith(@"USB\Class_09", StringComparison.OrdinalIgnoreCase))) continue; // hub
            var (vid, pid) = ParseVidPid(d.HardwareIds);
            var m = Location.Match(d.Location ?? "");
            var busId = m.Success ? $"{int.Parse(m.Groups[2].Value)}-{int.Parse(m.Groups[1].Value)}" : d.InstanceId;
            var serial = com.FirstOrDefault(c => c.Vid == vid && c.Pid == pid)?.Port;
            usb.Add(new HostDevice
            {
                DeviceId = HostDevice.UsbId(busId), Kind = "usb", Name = d.FriendlyName ?? d.Description ?? hw, BusId = busId,
                Vid = vid, Pid = pid, Description = $"busid {busId} · {vid}:{pid}", SerialPort = serial,
            });
        }
        return com.OrderBy(c => c.Port, StringComparer.OrdinalIgnoreCase).Concat(usb.OrderBy(u => u.BusId)).ToList();
    }

    private static (string?, string?) ParseVidPid(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            var m = VidPid.Match(id);
            if (m.Success) return (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.ToUpperInvariant());
        }
        return (null, null);
    }

    private sealed record DevInfo(string InstanceId, string? FriendlyName, string? Description, string[] HardwareIds,
        string[] CompatibleIds, string? Location, string? PortName);

    private static List<DevInfo> Devices(Guid? cls, string? enumerator, uint flags)
    {
        var list = new List<DevInfo>();
        var g = cls ?? Guid.Empty;
        IntPtr set = cls is null
            ? Native.SetupDiGetClassDevs(IntPtr.Zero, enumerator, IntPtr.Zero, flags)
            : Native.SetupDiGetClassDevs(ref g, enumerator, IntPtr.Zero, flags);
        if (set == new IntPtr(-1)) return list;
        try
        {
            var data = new Native.SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<Native.SP_DEVINFO_DATA>() };
            for (uint i = 0; Native.SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                var sb = new StringBuilder(512);
                string inst = Native.SetupDiGetDeviceInstanceId(set, ref data, sb, sb.Capacity, out _) ? sb.ToString() : "";
                list.Add(new DevInfo(inst,
                    PropString(set, ref data, Native.SPDRP_FRIENDLYNAME), PropString(set, ref data, Native.SPDRP_DEVICEDESC),
                    PropMulti(set, ref data, Native.SPDRP_HARDWAREID), PropMulti(set, ref data, Native.SPDRP_COMPATIBLEIDS),
                    PropString(set, ref data, Native.SPDRP_LOCATION_INFORMATION), cls is null ? null : PortName(set, ref data)));
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    private static byte[]? Prop(IntPtr set, ref Native.SP_DEVINFO_DATA d, uint prop)
    {
        var buf = new byte[2048];
        return Native.SetupDiGetDeviceRegistryProperty(set, ref d, prop, out _, buf, buf.Length, out int req)
            ? buf.AsSpan(0, req).ToArray() : null;
    }

    private static string? PropString(IntPtr set, ref Native.SP_DEVINFO_DATA d, uint prop)
        => Prop(set, ref d, prop) is { } b ? Encoding.Unicode.GetString(b).TrimEnd('\0') : null;

    private static string[] PropMulti(IntPtr set, ref Native.SP_DEVINFO_DATA d, uint prop)
        => Prop(set, ref d, prop) is { } b ? Encoding.Unicode.GetString(b).Split('\0', StringSplitOptions.RemoveEmptyEntries) : [];

    private static string? PortName(IntPtr set, ref Native.SP_DEVINFO_DATA d)
    {
        IntPtr hkey = Native.SetupDiOpenDevRegKey(set, ref d, Native.DICS_FLAG_GLOBAL, 0, Native.DIREG_DEV, Native.KEY_READ);
        if (hkey == new IntPtr(-1) || hkey == IntPtr.Zero) return null;
        using var key = RegistryKey.FromHandle(new SafeRegistryHandle(hkey, true));
        return key.GetValue("PortName") as string;
    }

    private static class Native
    {
        public const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
        public const uint SPDRP_DEVICEDESC = 0x0, SPDRP_HARDWAREID = 0x1, SPDRP_COMPATIBLEIDS = 0x2,
            SPDRP_FRIENDLYNAME = 0xC, SPDRP_LOCATION_INFORMATION = 0xD;
        public const uint DICS_FLAG_GLOBAL = 1, DIREG_DEV = 1, KEY_READ = 0x20019;

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid cls, string? enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(IntPtr cls, string? enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint prop,
            out uint regType, byte[] buffer, int size, out int required);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref SP_DEVINFO_DATA data, uint scope, uint profile, uint keyType, uint access);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    }
}
