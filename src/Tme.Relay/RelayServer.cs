using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Tme.Relay;

/// <summary>
/// NAT arkasındaki host'ları controller'lara bağlayan aracı. İçeriği okumaz; yalnızca ham şifreli
/// baytları aktarır (uçtan uca şifreleme host ile controller arasındadır). docs/PROTOKOL.md §1.
/// </summary>
public sealed class RelayServer
{
    private const int MaxLine = 4096;
    private static readonly TimeSpan PreambleTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AcceptTimeout = TimeSpan.FromSeconds(15);

    private readonly int _port;
    private readonly ConcurrentDictionary<string, HostReg> _hosts = new();
    private readonly ConcurrentDictionary<string, Pending> _pending = new();

    private sealed record HostReg(SemaphoreSlim WriteLock, NetworkStream Control);
    private sealed record Pending(TaskCompletionSource<TcpClient> DataReady);

    private readonly TaskCompletionSource<int> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RelayServer(int port) => _port = port;

    /// <summary>Dinlemeye başlayınca bağlanılan port (0 verildiyse efemer port için).</summary>
    public Task<int> Ready => _ready.Task;

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.IPv6Any, _port);
        listener.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, false);
        listener.Start();
        int boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ready.TrySetResult(boundPort);
        Log($"Relay {boundPort} portunda dinliyor.");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = HandleAsync(client, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        bool ownsClient = true;
        try
        {
            using var preambleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            preambleCts.CancelAfter(PreambleTimeout);
            var line = await ReadLineAsync(stream, preambleCts.Token).ConfigureAwait(false);
            var msg = JsonSerializer.Deserialize<JsonElement>(line);
            string op = msg.GetProperty("op").GetString() ?? "";

            switch (op)
            {
                case "register": await HandleRegister(msg, client, stream, ct).ConfigureAwait(false); break;
                case "connect": await HandleConnect(msg, client, stream, ct).ConfigureAwait(false); break;
                case "accept": ownsClient = await HandleAccept(msg, client, stream, ct).ConfigureAwait(false); break;
                default: await WriteJson(stream, new { ok = false, err = "bad_op" }, ct).ConfigureAwait(false); break;
            }
        }
        catch (Exception ex) { Log($"Bağlantı hatası: {ex.Message}"); }
        finally { if (ownsClient) client.Dispose(); }
    }

    private async Task HandleRegister(JsonElement msg, TcpClient client, NetworkStream stream, CancellationToken ct)
    {
        string id = msg.GetProperty("id").GetString() ?? "";
        if (id.Length != 9)
        {
            await WriteJson(stream, new { ok = false, err = "bad_id" }, ct).ConfigureAwait(false);
            client.Dispose();
            return;
        }
        var reg = new HostReg(new SemaphoreSlim(1, 1), stream);
        if (!_hosts.TryAdd(id, reg))
        {
            await WriteJson(stream, new { ok = false, err = "id_in_use" }, ct).ConfigureAwait(false);
            client.Dispose();
            return;
        }
        await WriteJson(stream, new { ok = true }, ct).ConfigureAwait(false);
        Log($"Host kaydoldu: {id}");

        // Kontrol hattını canlı tut: ping/pong, kopunca kaydı sil.
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await ReadLineAsync(stream, ct).ConfigureAwait(false);
                var m = JsonSerializer.Deserialize<JsonElement>(line);
                if (m.TryGetProperty("op", out var o) && o.GetString() == "ping")
                    await WriteJsonLocked(reg, new { op = "pong" }, ct).ConfigureAwait(false);
            }
        }
        catch { }
        finally { _hosts.TryRemove(id, out _); Log($"Host ayrıldı: {id}"); }
    }

    private async Task HandleConnect(JsonElement msg, TcpClient controllerClient, NetworkStream controller, CancellationToken ct)
    {
        string id = msg.GetProperty("id").GetString() ?? "";
        if (!_hosts.TryGetValue(id, out var host))
        {
            await WriteJson(controller, new { ok = false, err = "offline" }, ct).ConfigureAwait(false);
            return;
        }
        string token = Convert.ToHexString(RandomBytes(16)).ToLowerInvariant();
        var pending = new Pending(new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously));
        _pending[token] = pending;
        TcpClient? dataClient = null;
        try
        {
            // ip: host'un kaba kuvvet sınırlaması için controller'ın gerçek adresi (§1; eski host'lar alanı yok sayar).
            string? ip = ClientIp(controllerClient);
            await WriteJsonLocked(host, ip is null ? new { op = "incoming", token } : (object)new { op = "incoming", token, ip }, ct).ConfigureAwait(false);
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(AcceptTimeout);
            try { dataClient = await pending.DataReady.Task.WaitAsync(waitCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                await WriteJson(controller, new { ok = false, err = "timeout" }, ct).ConfigureAwait(false);
                return;
            }
            await WriteJson(controller, new { ok = true }, ct).ConfigureAwait(false);
            Log($"Köprü kuruldu: {id} ({token[..8]})");
            await PumpAsync(controller, dataClient.GetStream()).ConfigureAwait(false);
        }
        finally { _pending.TryRemove(token, out _); dataClient?.Dispose(); }
    }

    /// <summary>Veri bağlantısını connect tarafına devreder. true dönerse çağıran client'ı dispose ETMEZ.</summary>
    private async Task<bool> HandleAccept(JsonElement msg, TcpClient dataClient, NetworkStream data, CancellationToken ct)
    {
        string token = msg.GetProperty("token").GetString() ?? "";
        if (!_pending.TryGetValue(token, out var pending))
        {
            await WriteJson(data, new { ok = false, err = "unknown_token" }, ct).ConfigureAwait(false);
            return true;
        }
        await WriteJson(data, new { ok = true }, ct).ConfigureAwait(false);
        return !pending.DataReady.TrySetResult(dataClient); // başarıyla devredildiyse sahipliği bırak
    }

    private static async Task PumpAsync(NetworkStream a, NetworkStream b)
    {
        using var cts = new CancellationTokenSource();
        async Task Copy(NetworkStream src, NetworkStream dst)
        {
            var buf = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                int n;
                while ((n = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
            }
            catch { }
            finally { ArrayPool<byte>.Shared.Return(buf); cts.Cancel(); }
        }
        await Task.WhenAll(Copy(a, b), Copy(b, a)).ConfigureAwait(false);
    }

    // ---- Satır tabanlı JSON yardımcıları ----
    private static async Task<string> ReadLineAsync(NetworkStream s, CancellationToken ct)
    {
        var sb = new List<byte>(128);
        var one = new byte[1];
        while (sb.Count < MaxLine)
        {
            int n = await s.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(sb.ToArray());
            sb.Add(one[0]);
        }
        throw new InvalidDataException("Satır çok uzun.");
    }

    private static async Task WriteJson(NetworkStream s, object o, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(o);
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
        await s.WriteAsync(new byte[] { (byte)'\n' }, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonLocked(HostReg reg, object o, CancellationToken ct)
    {
        await reg.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try { await WriteJson(reg.Control, o, ct).ConfigureAwait(false); }
        finally { reg.WriteLock.Release(); }
    }

    /// <summary>Controller soketinin uzak IP'si (IPv4-mapped → IPv4, port yok).</summary>
    internal static string? ClientIp(TcpClient c)
    {
        try
        {
            if (c.Client.RemoteEndPoint is not IPEndPoint ep) return null;
            var a = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
            return a.ToString();
        }
        catch { return null; }
    }

    private static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        Random.Shared.NextBytes(b);
        return b;
    }

    private static void Log(string m) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {m}");
}
