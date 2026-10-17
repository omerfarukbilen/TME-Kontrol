using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

public sealed class RelayException(string message) : IOException(message);

/// <summary>Relay satır-protokolü yardımcıları (docs/PROTOKOL.md §1).</summary>
internal static class RelayProto
{
    public const int MaxLine = 4096;

    public static async Task WriteJsonAsync(Stream s, object o, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(o);
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
        await s.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<JsonElement> ReadJsonAsync(Stream s, CancellationToken ct)
    {
        var sb = new List<byte>(128);
        var one = new byte[1];
        while (sb.Count < MaxLine)
        {
            int n = await s.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Relay bağlantısı kapandı.");
            if (one[0] == (byte)'\n') return JsonSerializer.Deserialize<JsonElement>(sb.ToArray());
            sb.Add(one[0]);
        }
        throw new InvalidDataException("Relay satırı çok uzun.");
    }

    /// <summary>Relay'in incoming.ip alanını doğrular/normalleştirir (IPv4-mapped → IPv4). Geçersizse null.
    /// Yalnız noktalı IPv4 ya da IPv6 kabul edilir ("1234" gibi sayısal biçimler değil).</summary>
    public static string? TryNormalizeIp(string? ip)
    {
        if (string.IsNullOrEmpty(ip) || ip.Length > 64 || (!ip.Contains('.') && !ip.Contains(':'))) return null;
        if (!System.Net.IPAddress.TryParse(ip, out var a)) return null;
        return (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();
    }

    /// <summary>Gelen relay bağlantısının uç nokta etiketi: "relay/&lt;ip&gt;" ya da IP yoksa "relay".</summary>
    public static string IncomingLabel(string? ip) => TryNormalizeIp(ip) is { } n ? "relay/" + n : "relay";

    public static (string Host, int Port) Parse(string relayAddress)
    {
        var (h, p) = DirectConnector.ParseTarget(relayAddress);
        return (h, p == Wire.DefaultHostPort && !relayAddress.Contains(':') ? Wire.DefaultRelayPort : p);
    }
}

/// <summary>Controller tarafı: relay üzerinden host'a bağlanıp el sıkışmaya hazır ham akış döndürür.</summary>
public static class RelayConnector
{
    public static async Task<Stream> ConnectAsync(string relayAddress, string hostId, CancellationToken ct = default)
    {
        var (host, port) = RelayProto.Parse(relayAddress);
        var client = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            client.NoDelay = true;
            var stream = client.GetStream();
            await RelayProto.WriteJsonAsync(stream, new { op = "connect", id = hostId, v = (int)Wire.Version }, ct).ConfigureAwait(false);

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(20));
            var resp = await RelayProto.ReadJsonAsync(stream, waitCts.Token).ConfigureAwait(false);
            if (!resp.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                string err = resp.TryGetProperty("err", out var e) ? e.GetString() ?? "" : "";
                client.Dispose();
                throw new RelayException(err switch
                {
                    "offline" => "Hedef çevrimdışı.",
                    "timeout" => "Hedef bağlantıyı zamanında kabul etmedi.",
                    _ => "Relay bağlantısı reddedildi.",
                });
            }
            return new RemoteEndpointStream(stream, $"relay/{hostId}");
        }
        catch (RelayException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new RelayException("Relay'e bağlanılamadı (zaman aşımı).");
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw new RelayException("Relay'e bağlanılamadı: " + ex.Message);
        }
    }
}

/// <summary>Host tarafı: relay'e kayıtlı kalır, gelen bağlantılar için yeni veri akışları üretir.</summary>
public sealed class RelayHostClient : IAsyncDisposable
{
    private readonly string _relayAddress;
    private readonly string _hostId;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public bool IsConnected { get; private set; }
    public event Action<bool>? ConnectionChanged;
    /// <summary>Gelen bağlantı: el sıkışmaya hazır ham akış (uç nokta etiketi "relay/&lt;controller IP&gt;" ya da "relay") + "relay".</summary>
    public Func<Stream, string, Task>? IncomingConnection { get; set; }

    public RelayHostClient(string relayAddress, string hostId)
    {
        _relayAddress = relayAddress;
        _hostId = hostId;
    }

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int backoff = 1000;
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                var (host, port) = RelayProto.Parse(_relayAddress);
                client = new TcpClient();
                await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
                client.NoDelay = true;
                var stream = client.GetStream();
                await RelayProto.WriteJsonAsync(stream, new { op = "register", id = _hostId, v = (int)Wire.Version }, ct).ConfigureAwait(false);
                var resp = await RelayProto.ReadJsonAsync(stream, ct).ConfigureAwait(false);
                if (!resp.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                {
                    SetConnected(false);
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    continue;
                }
                SetConnected(true);
                backoff = 1000;
                await ControlLoop(stream, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally { client?.Dispose(); SetConnected(false); }

            if (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch { break; }
                backoff = Math.Min(backoff * 2, 30000);
            }
        }
    }

    private async Task ControlLoop(NetworkStream control, CancellationToken ct)
    {
        var pingTimer = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(10000, ct).ConfigureAwait(false);
                try { await RelayProto.WriteJsonAsync(control, new { op = "ping" }, ct).ConfigureAwait(false); } catch { break; }
            }
        }, ct);

        while (!ct.IsCancellationRequested)
        {
            var msg = await RelayProto.ReadJsonAsync(control, ct).ConfigureAwait(false);
            if (!msg.TryGetProperty("op", out var opEl)) continue;
            if (opEl.GetString() == "incoming")
            {
                string token = msg.GetProperty("token").GetString() ?? "";
                // ip: controller'ın relay'e görünen adresi (yeni relay'ler gönderir; yoksa ortak sınırlama anahtarı).
                string? ip = msg.TryGetProperty("ip", out var ipEl) && ipEl.ValueKind == JsonValueKind.String ? ipEl.GetString() : null;
                _ = OpenDataConnection(token, ip, ct);
            }
        }
    }

    private async Task OpenDataConnection(string token, string? ip, CancellationToken ct)
    {
        TcpClient? data = null;
        try
        {
            var (host, port) = RelayProto.Parse(_relayAddress);
            data = new TcpClient();
            await data.ConnectAsync(host, port, ct).ConfigureAwait(false);
            data.NoDelay = true;
            var stream = data.GetStream();
            await RelayProto.WriteJsonAsync(stream, new { op = "accept", token, v = (int)Wire.Version }, ct).ConfigureAwait(false);
            var resp = await RelayProto.ReadJsonAsync(stream, ct).ConfigureAwait(false);
            if (!resp.TryGetProperty("ok", out var ok) || !ok.GetBoolean()) { data.Dispose(); return; }

            var handler = IncomingConnection;
            if (handler is null) { data.Dispose(); return; }
            // Soket ömrü oturum ömrüne eşit: sahipliği oturuma devret, burada dispose etme.
            var owned = new NetworkStream(data.Client, ownsSocket: true);
            data = null;
            await handler(new RemoteEndpointStream(owned, RelayProto.IncomingLabel(ip)), "relay").ConfigureAwait(false);
        }
        catch { data?.Dispose(); }
    }

    private void SetConnected(bool v)
    {
        if (IsConnected == v) return;
        IsConnected = v;
        ConnectionChanged?.Invoke(v);
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch { } }
        _cts?.Dispose();
    }
}
