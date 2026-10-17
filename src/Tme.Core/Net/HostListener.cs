using System.Net;
using System.Net.Sockets;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

/// <summary>Gelen doğrudan TCP bağlantılarını dinler. Her bağlantı için el sıkışmayı çağıran sorumludur.</summary>
public sealed class HostListener : IAsyncDisposable
{
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    /// <summary>Yeni bağlantı: (ham akış, "ip:port"). Sorumlu akışı tüketir/kapatır.</summary>
    public Func<Stream, string, Task>? ConnectionAccepted { get; set; }

    public bool IsListening => _listener is not null;
    public int Port { get; private set; }

    public void Start(int port = Wire.DefaultHostPort)
    {
        if (_listener is not null) return;
        try
        {
            _listener = new TcpListener(IPAddress.IPv6Any, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, false);
            _listener.Start();
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            _listener = null;
            throw new IOException($"{port} portu başka bir uygulama tarafından kullanılıyor.");
        }
        Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoop(_cts.Token));
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        var listener = _listener!;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            client.Client.TryNoDelay();
            string remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
            var handler = ConnectionAccepted;
            if (handler is null) { client.Dispose(); continue; }

            // Soketin ömrü oturum ömrüne eşittir: akışı sahiplenen NetworkStream'e devret.
            var stream = new NetworkStream(client.Client, ownsSocket: true);
            _ = Task.Run(async () =>
            {
                try { await handler(new RemoteEndpointStream(stream, remote), remote).ConfigureAwait(false); }
                catch { }
            }, ct);
        }
    }

    public async Task StopAsync()
    {
        if (_cts is not null) _cts.Cancel();
        _listener?.Stop();
        if (_acceptLoop is not null) { try { await _acceptLoop.ConfigureAwait(false); } catch { } }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

/// <summary>Doğrudan hedefe (IP/host[:port]) TCP bağlanır.</summary>
public static class DirectConnector
{
    public static async Task<Stream> ConnectAsync(string target, CancellationToken ct = default)
    {
        var (host, port) = ParseTarget(target);
        var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new IOException($"{target} adresine bağlanılamadı (zaman aşımı).");
        }
        catch (SocketException ex)
        {
            client.Dispose();
            throw new IOException($"{target} adresine bağlanılamadı: {ex.Message}");
        }
        client.Client.TryNoDelay();
        string remote = client.Client.RemoteEndPoint?.ToString() ?? target;
        return new RemoteEndpointStream(new NetworkStream(client.Client, ownsSocket: true), remote);
    }

    public static (string Host, int Port) ParseTarget(string target)
    {
        target = target.Trim();
        if (target.StartsWith('['))
        {
            int end = target.IndexOf(']');
            if (end < 0) throw new FormatException("Geçersiz IPv6 adresi.");
            string h = target[1..end];
            string rest = target[(end + 1)..];
            int p = rest.StartsWith(':') ? int.Parse(rest[1..]) : Wire.DefaultHostPort;
            return (h, p);
        }
        int colon = target.LastIndexOf(':');
        // Birden çok ':' varsa ham IPv6 kabul et (port yok)
        if (colon >= 0 && target.IndexOf(':') == colon)
            return (target[..colon], int.Parse(target[(colon + 1)..]));
        return (target, Wire.DefaultHostPort);
    }
}
