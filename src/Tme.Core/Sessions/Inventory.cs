using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Tme.Core.Screen;

namespace Tme.Core.Sessions;

// UI-API.md Inventory tipleri
public sealed record MachineInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("os")] string Os,
    [property: JsonPropertyName("user")] string User,
    [property: JsonPropertyName("uptimeSec")] long UptimeSec,
    [property: JsonPropertyName("cpu")] string Cpu,
    [property: JsonPropertyName("ramMb")] long RamMb);

public sealed record AdapterInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("mac")] string Mac,
    [property: JsonPropertyName("ipv4")] string[] Ipv4,
    [property: JsonPropertyName("speedMbps")] long SpeedMbps,
    [property: JsonPropertyName("up")] bool Up,
    [property: JsonPropertyName("kind")] string Kind);

public sealed record ListeningPort(
    [property: JsonPropertyName("proto")] string Proto,
    [property: JsonPropertyName("address")] string Address,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("process")] string Process);

public sealed record SerialPortInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description);

public sealed record Neighbor(
    [property: JsonPropertyName("ip")] string Ip,
    [property: JsonPropertyName("mac")] string Mac);

public sealed record InventoryData(
    [property: JsonPropertyName("machine")] MachineInfo Machine,
    [property: JsonPropertyName("monitors")] IReadOnlyList<MonitorInfo> Monitors,
    [property: JsonPropertyName("adapters")] IReadOnlyList<AdapterInfo> Adapters,
    [property: JsonPropertyName("listening")] IReadOnlyList<ListeningPort> Listening,
    [property: JsonPropertyName("serialPorts")] IReadOnlyList<SerialPortInfo> SerialPorts,
    [property: JsonPropertyName("usb")] IReadOnlyList<object> Usb,
    [property: JsonPropertyName("neighbors")] IReadOnlyList<Neighbor> Neighbors);

/// <summary>Host makinenin envanterini toplar. Her bölüm hata durumunda boş döner.</summary>
public static class InventoryCollector
{
    public static async Task<InventoryData> CollectAsync()
    {
        var machine = GetMachine();
        var monitors = Safe(MonitorEnumerator.GetMonitors, new List<MonitorInfo>());
        var adapters = Safe(GetAdapters, new List<AdapterInfo>());
        var listening = Safe(GetListening, new List<ListeningPort>());
        var serial = Safe(GetSerial, new List<SerialPortInfo>());
        var neighbors = await SafeAsync(GetNeighborsAsync, new List<Neighbor>()).ConfigureAwait(false);
        return new InventoryData(machine, monitors, adapters, listening, serial, new List<object>(), neighbors);
    }

    private static MachineInfo GetMachine()
    {
        string cpu = "";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpu = k?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "";
        }
        catch { }
        long ramMb = 0;
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem)) ramMb = (long)(mem.ullTotalPhys / (1024 * 1024));
        }
        catch { }
        return new MachineInfo(Environment.MachineName, RuntimeInformation.OSDescription,
            Environment.UserName, Environment.TickCount64 / 1000, cpu, ramMb);
    }

    private static List<AdapterInfo> GetAdapters()
    {
        var list = new List<AdapterInfo>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var ipv4 = ni.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).ToArray();
            long speed = 0; try { speed = ni.Speed / 1_000_000; } catch { }
            list.Add(new AdapterInfo(ni.Name, ni.Description,
                string.Join(":", ni.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2"))),
                ipv4, speed, ni.OperationalStatus == OperationalStatus.Up, ni.NetworkInterfaceType.ToString()));
        }
        return list;
    }

    private static List<ListeningPort> GetListening()
    {
        var props = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties();
        var list = new List<ListeningPort>();
        foreach (var ep in props.GetActiveTcpListeners())
            list.Add(new ListeningPort("tcp", ep.Address.ToString(), ep.Port, 0, ""));
        foreach (var ep in props.GetActiveUdpListeners())
            list.Add(new ListeningPort("udp", ep.Address.ToString(), ep.Port, 0, ""));
        return list.OrderBy(p => p.Proto).ThenBy(p => p.Port).ToList();
    }

    private static List<SerialPortInfo> GetSerial()
    {
        var names = System.IO.Ports.SerialPort.GetPortNames().Distinct().OrderBy(x => x).ToList();
        var descs = new Dictionary<string, string>();
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (k is not null)
                foreach (var v in k.GetValueNames())
                {
                    var com = k.GetValue(v)?.ToString();
                    if (com is not null) descs[com] = v;
                }
        }
        catch { }
        return names.Select(n => new SerialPortInfo(n, descs.TryGetValue(n, out var d) ? d : n)).ToList();
    }

    private static async Task<List<Neighbor>> GetNeighborsAsync()
    {
        var list = new List<Neighbor>();
        var psi = new ProcessStartInfo("arp", "-a") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var proc = Process.Start(psi);
        if (proc is null) return list;
        string output = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && System.Net.IPAddress.TryParse(parts[0], out _) && parts[1].Contains('-'))
                list.Add(new Neighbor(parts[0], parts[1]));
        }
        return list;
    }

    private static T Safe<T>(Func<T> f, T fallback) { try { return f(); } catch { return fallback; } }
    private static async Task<T> SafeAsync<T>(Func<Task<T>> f, T fallback) { try { return await f().ConfigureAwait(false); } catch { return fallback; } }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
