using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Tme.Core.Ether;

/// <summary>
/// Uzak (host) taraf: Npcap (wpcap.dll) ile fiziksel NIC'leri listeler ve seçileni promiscuous açar.
/// Wi-Fi adaptörleri köprülenemez (kablosuz istemci çerçeve enjeksiyonunu desteklemez) → bridgeable=false.
/// Npcap kurulu değilse <see cref="DriverState"/> <c>missing</c> döndürür; çökme yok.
/// </summary>
public sealed class NpcapNics : INicProvider
{
    public const string InstallHint = "https://npcap.com/#download";
    private const int PcapIfWireless = 0x00000008;

    public IReadOnlyList<NicInfo> List()
    {
        try { return ListInternal(); }
        catch { return Array.Empty<NicInfo>(); }
    }

    public IFrameChannel Open(string nicId)
    {
        var errbuf = new byte[256];
        // snaplen 65536, promiscuous=1, to_ms=1 (küçük çerçeveler biriktirilmesin)
        IntPtr p = pcap_open_live(nicId, 65536, 1, 1, errbuf);
        if (p == IntPtr.Zero)
            throw new IOException("NIC açılamadı: " + CStr(errbuf));
        return new NpcapHandle(p, nicId);
    }

    public DriverInfo DriverState()
    {
        try
        {
            string? ver = SafeVersion();
            // Listelenebiliyorsa sürücü çalışıyor.
            _ = ListInternal();
            return new DriverInfo { Id = "npcap", Name = "Npcap", Side = "remote", Status = DriverStatus.Ok, Version = ver };
        }
        catch (DllNotFoundException)
        {
            return new DriverInfo { Id = "npcap", Name = "Npcap", Side = "remote",
                Status = DriverStatus.Missing, Detail = "Npcap kurulu değil (uzak tarafta kurulmalı).", InstallUrl = InstallHint };
        }
        catch (Exception ex)
        {
            return new DriverInfo { Id = "npcap", Name = "Npcap", Side = "remote",
                Status = DriverStatus.Error, Detail = ex.Message, InstallUrl = InstallHint };
        }
    }

    private static string? SafeVersion()
    {
        try { return Marshal.PtrToStringAnsi(pcap_lib_version()); } catch { return null; }
    }

    private static List<NicInfo> ListInternal()
    {
        var result = new List<NicInfo>();
        IntPtr alldevs;
        var errbuf = new byte[256];
        if (pcap_findalldevs_ex("rpcap://", IntPtr.Zero, out alldevs, errbuf) != 0)
            throw new IOException("NIC listesi alınamadı: " + CStr(errbuf));
        if (alldevs == IntPtr.Zero) return result;

        // İşletim sistemi arayüzlerinden zengin bilgi (MAC, IPv4, hız, kablosuz) için GUID eşlemesi.
        var byGuid = NetworkInterface.GetAllNetworkInterfaces()
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        try
        {
            IntPtr cur = alldevs;
            while (cur != IntPtr.Zero)
            {
                var dev = Marshal.PtrToStructure<pcap_if>(cur);
                string name = Marshal.PtrToStringAnsi(dev.name) ?? "";
                string desc = Marshal.PtrToStringAnsi(dev.description) ?? name;
                bool pcapWireless = (dev.flags & PcapIfWireless) != 0;

                var ni = MatchInterface(name, byGuid);
                bool wireless = pcapWireless || ni?.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                bool loopback = ni?.NetworkInterfaceType == NetworkInterfaceType.Loopback;

                if (!loopback && !string.IsNullOrEmpty(name))
                {
                    result.Add(new NicInfo
                    {
                        Id = name,
                        Name = ni?.Name ?? desc,
                        Description = desc,
                        Mac = ni is null ? "" : FormatMac(ni.GetPhysicalAddress()),
                        Ipv4 = ni is null ? Array.Empty<string>() : ni.GetIPProperties().UnicastAddresses
                            .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            .Select(a => a.Address.ToString()).ToArray(),
                        SpeedMbps = ni is null || ni.Speed <= 0 ? 0 : (int)Math.Min(int.MaxValue, ni.Speed / 1_000_000),
                        Up = ni?.OperationalStatus == OperationalStatus.Up,
                        Bridgeable = !wireless,
                        Reason = wireless ? "Wi-Fi adaptörleri köprülenemez (kablosuz istemci çerçeve enjeksiyonunu desteklemez)." : null,
                    });
                }
                cur = dev.next;
            }
        }
        finally { pcap_freealldevs(alldevs); }
        return result;
    }

    private static NetworkInterface? MatchInterface(string pcapName, Dictionary<string, NetworkInterface> byGuid)
    {
        // pcap adı: "\Device\NPF_{GUID}" → GUID'i çıkar.
        int i = pcapName.IndexOf('{');
        int j = pcapName.IndexOf('}');
        if (i >= 0 && j > i)
        {
            string guid = pcapName.Substring(i, j - i + 1);
            if (byGuid.TryGetValue(guid, out var ni)) return ni;
        }
        return null;
    }

    private static string FormatMac(PhysicalAddress mac)
    {
        var b = mac.GetAddressBytes();
        return b.Length == 6 ? string.Join(":", b.Select(x => x.ToString("x2"))) : "";
    }

    private static string CStr(byte[] buf)
    {
        int n = Array.IndexOf(buf, (byte)0);
        return System.Text.Encoding.ASCII.GetString(buf, 0, n < 0 ? buf.Length : n);
    }

    // ---- wpcap.dll P/Invoke ----
    [StructLayout(LayoutKind.Sequential)]
    private struct pcap_if
    {
        public IntPtr next;
        public IntPtr name;
        public IntPtr description;
        public IntPtr addresses;
        public uint flags;
    }

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int pcap_findalldevs_ex(string source, IntPtr auth, out IntPtr alldevs, byte[] errbuf);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void pcap_freealldevs(IntPtr alldevs);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern IntPtr pcap_open_live(string device, int snaplen, int promisc, int to_ms, byte[] errbuf);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr pcap_lib_version();

    /// <summary>Tek bir açık Npcap tutamacı: ayrı iş parçacığında yakalar, enjeksiyonu serileştirir.</summary>
    private sealed class NpcapHandle : IFrameChannel
    {
        private readonly IntPtr _pcap;
        private readonly Channel<byte[]> _frames = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(4096) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        private readonly CancellationTokenSource _cts = new();
        private readonly object _sendLock = new();
        private readonly Thread _captureThread;
        private int _disposed;

        public NpcapHandle(IntPtr pcap, string _)
        {
            _pcap = pcap;
            _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "npcap-capture" };
            _captureThread.Start();
        }

        private void CaptureLoop()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int r = pcap_next_ex(_pcap, out IntPtr hdr, out IntPtr data);
                    if (r == 1 && hdr != IntPtr.Zero && data != IntPtr.Zero)
                    {
                        // pcap_pkthdr: timeval(8) · caplen:u32(8) · len:u32(12)
                        int caplen = Marshal.ReadInt32(hdr, 8);
                        if (caplen is > 0 and <= 65536)
                        {
                            var frame = new byte[caplen];
                            Marshal.Copy(data, frame, 0, caplen);
                            _frames.Writer.TryWrite(frame);
                        }
                    }
                    else if (r < 0) break; // hata/eof
                }
            }
            catch { }
            finally { _frames.Writer.TryComplete(); }
        }

        public async ValueTask<byte[]?> ReadFrameAsync(CancellationToken ct)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
                if (!await _frames.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false)) return null;
                return _frames.Reader.TryRead(out var f) ? f : Array.Empty<byte>();
            }
            catch (OperationCanceledException) { return null; }
        }

        public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            var arr = frame.ToArray();
            lock (_sendLock) pcap_sendpacket(_pcap, arr, arr.Length);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            _cts.Cancel();
            try { pcap_breakloop(_pcap); } catch { }
            try { _captureThread.Join(500); } catch { }
            try { pcap_close(_pcap); } catch { }
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }

        [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int pcap_next_ex(IntPtr p, out IntPtr pktHeader, out IntPtr pktData);

        [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int pcap_sendpacket(IntPtr p, byte[] buf, int size);

        [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void pcap_breakloop(IntPtr p);

        [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void pcap_close(IntPtr p);
    }
}
