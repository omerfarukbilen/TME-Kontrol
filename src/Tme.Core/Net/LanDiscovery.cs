using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

public readonly record struct DiscoveredPeer(string Id, string Name, string Address, int Port, DateTimeOffset LastSeen);

/// <summary>UDP yayınla yerel ağdaki host'ları duyurur/keşfeder. docs/MIMARI.md.</summary>
public sealed class LanDiscovery : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, DiscoveredPeer> _peers = new();
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _rx, _tx, _expire;

    public string? AnnounceId { get; set; }
    public string AnnounceName { get; set; } = Environment.MachineName;
    public int AnnouncePort { get; set; } = Wire.DefaultHostPort;
    public bool Announce { get; set; }

    public event Action<IReadOnlyList<DiscoveredPeer>>? PeersChanged;

    public void Start()
    {
        if (_udp is not null) return;
        _udp = new UdpClient();
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, Wire.DiscoveryPort));
        _udp.EnableBroadcast = true;
        _cts = new CancellationTokenSource();
        _rx = Task.Run(() => ReceiveLoop(_cts.Token));
        _tx = Task.Run(() => AnnounceLoop(_cts.Token));
        _expire = Task.Run(() => ExpireLoop(_cts.Token));
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult res;
            try { res = await _udp!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch { continue; }
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(res.Buffer);
                string id = el.GetProperty("id").GetString() ?? "";
                if (id.Length == 0 || id == AnnounceId) continue;
                var peer = new DiscoveredPeer(
                    id,
                    el.TryGetProperty("name", out var n) ? n.GetString() ?? id : id,
                    res.RemoteEndPoint.Address.ToString(),
                    el.TryGetProperty("port", out var p) ? p.GetInt32() : Wire.DefaultHostPort,
                    DateTimeOffset.UtcNow);
                _peers[id] = peer;
                RaiseChanged();
            }
            catch { }
        }
    }

    private async Task AnnounceLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Announce && AnnounceId is not null)
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    id = AnnounceId, name = AnnounceName, port = AnnouncePort, v = (int)Wire.Version,
                });
                foreach (var ep in BroadcastEndpoints())
                {
                    try { await _udp!.SendAsync(payload, ep, ct).ConfigureAwait(false); } catch { }
                }
            }
            try { await Task.Delay(3000, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    private async Task ExpireLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { break; }
            var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10);
            bool removed = false;
            foreach (var kv in _peers)
                if (kv.Value.LastSeen < cutoff && _peers.TryRemove(kv.Key, out _)) removed = true;
            if (removed) RaiseChanged();
        }
    }

    private static IEnumerable<IPEndPoint> BroadcastEndpoints()
    {
        yield return new IPEndPoint(IPAddress.Broadcast, Wire.DiscoveryPort);
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask?.GetAddressBytes();
                if (mask is null) continue;
                var bcast = new byte[4];
                for (int i = 0; i < 4; i++) bcast[i] = (byte)(ip[i] | ~mask[i]);
                yield return new IPEndPoint(new IPAddress(bcast), Wire.DiscoveryPort);
            }
        }
    }

    private void RaiseChanged() => PeersChanged?.Invoke(_peers.Values.OrderBy(p => p.Name).ToList());

    public IReadOnlyList<DiscoveredPeer> Peers => _peers.Values.OrderBy(p => p.Name).ToList();

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _udp?.Dispose();
        foreach (var t in new[] { _rx, _tx, _expire })
            if (t is not null) { try { await t.ConfigureAwait(false); } catch { } }
        _cts?.Dispose();
    }
}
