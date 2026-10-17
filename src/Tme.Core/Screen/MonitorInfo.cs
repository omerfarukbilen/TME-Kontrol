using System.Text.Json.Serialization;

namespace Tme.Core.Screen;

/// <summary>Bir monitörün yerleşimi (fiziksel piksel). UI-API.md Monitor tipiyle uyumlu.</summary>
public sealed record MonitorInfo(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("w")] int W,
    [property: JsonPropertyName("h")] int H,
    [property: JsonPropertyName("primary")] bool Primary);

public static class MonitorEnumerator
{
    /// <summary>Tüm monitörleri soldan sağa sıralı döndürür. Birincil ekran ilk index olmasa da Primary=true işaretlenir.</summary>
    public static List<MonitorInfo> GetMonitors()
    {
        var list = new List<(Native.RECT rect, string dev, bool primary)>();
        Native.MonitorEnumProc cb = (IntPtr hMon, IntPtr hdc, ref Native.RECT _, IntPtr _) =>
        {
            var mi = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(hMon, ref mi))
                list.Add((mi.rcMonitor, mi.szDevice, (mi.dwFlags & Native.MONITORINFOF_PRIMARY) != 0));
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);

        return list
            .OrderBy(m => m.rect.Left).ThenBy(m => m.rect.Top)
            .Select((m, i) => new MonitorInfo(i, m.dev, m.rect.Left, m.rect.Top,
                m.rect.Right - m.rect.Left, m.rect.Bottom - m.rect.Top, m.primary))
            .ToList();
    }
}
