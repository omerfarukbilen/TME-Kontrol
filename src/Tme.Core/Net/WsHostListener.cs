using System.Net;
using System.Net.Sockets;

namespace Tme.Core.Net;

/// <summary>
/// Yalnız 127.0.0.1 üzerinde WebSocket bağlantılarını kabul eder (yönetici izni gerektirmeyen
/// http://127.0.0.1:&lt;port&gt;/ ön eki). Dış dünyaya bir tünel (ör. cloudflared) ile açılması amaçlanır.
/// Her bağlantı, doğrudan TCP'deki gibi el sıkışmaya hazır ham akış olarak <see cref="ConnectionAccepted"/>'a verilir;
/// parola ve onay aynen gerekir. docs/PROTOKOL.md "WebSocket taşıma".
/// </summary>
public sealed class WsHostListener : IAsyncDisposable
{
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);

    private HttpListener? _http;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    /// <summary>Yeni bağlantı: (ham akış, istemci adresi). Sorumlu akışı tüketir/kapatır.</summary>
    public Func<Stream, string, Task>? ConnectionAccepted { get; set; }

    /// <summary>
    /// İsteğe bağlı yol süzgeci: WebSocket yükseltmesinden ÖNCE istek yolu (ör. "/r/&lt;kod&gt;") ile çağrılır;
    /// false → 404 ve bağlantı kabul edilmez. null → her yol kabul (bağlantı bağlantısı davranışı).
    /// </summary>
    public Func<string, bool>? AcceptPath { get; set; }

    public bool IsListening => _http is not null;
    public int Port { get; private set; }

    /// <summary>Dinlemeye başlar. port=0 → boş bir port seçilir (<see cref="Port"/>).</summary>
    public void Start(int port = 0)
    {
        if (_http is not null) return;
        for (int attempt = 0; ; attempt++)
        {
            int p = port != 0 ? port : FreeLoopbackPort();
            var http = new HttpListener();
            http.Prefixes.Add($"http://127.0.0.1:{p}/");
            try
            {
                http.Start();
                _http = http;
                Port = p;
                break;
            }
            catch (HttpListenerException ex)
            {
                http.Close();
                if (port == 0 && attempt < 5) continue; // rastgele port yarışı: yeniden dene
                throw new IOException($"{p} portunda WebSocket dinleyicisi açılamadı: {ex.Message}", ex);
            }
        }
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoop(_http, _cts.Token));
    }

    private static int FreeLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private async Task AcceptLoop(HttpListener http, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await http.GetContextAsync().ConfigureAwait(false); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (InvalidOperationException) { break; }
            _ = Task.Run(() => HandleContext(ctx), ct);
        }
    }

    private async Task HandleContext(HttpListenerContext ctx)
    {
        try
        {
            if (!ctx.Request.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 426; // Upgrade Required
                ctx.Response.Close();
                return;
            }
            var handler = ConnectionAccepted;
            if (handler is null) { ctx.Response.StatusCode = 503; ctx.Response.Close(); return; }
            var filter = AcceptPath;
            if (filter is not null && !filter(ctx.Request.Url?.AbsolutePath ?? ""))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            string remote = ResolveClientAddress(ctx.Request.RemoteEndPoint, name => ctx.Request.Headers[name]);
            var wsCtx = await ctx.AcceptWebSocketAsync(null, KeepAlive).ConfigureAwait(false);
            var stream = new WebSocketStream(wsCtx.WebSocket);
            await handler(new RemoteEndpointStream(stream, remote), remote).ConfigureAwait(false);
        }
        catch { try { ctx.Response.Abort(); } catch { } }
    }

    /// <summary>
    /// Kaba kuvvet sınırlaması için istemci adresi. Bağlantı loopback'ten geliyorsa (tünel) önce
    /// CF-Connecting-IP, sonra X-Forwarded-For'un en sağdaki geçerli IP'si (en yakın vekilin eklediği) kullanılır;
    /// aksi halde ya da başlık geçersizse soket adresi. Port içermez.
    /// </summary>
    public static string ResolveClientAddress(IPEndPoint? socket, Func<string, string?> header)
    {
        if (socket is not null && IPAddress.IsLoopback(socket.Address))
        {
            if (TryIp(header("CF-Connecting-IP"), out var cf)) return cf;
            var xff = header("X-Forwarded-For");
            if (!string.IsNullOrWhiteSpace(xff))
            {
                var parts = xff.Split(',');
                for (int i = parts.Length - 1; i >= 0; i--)
                    if (TryIp(parts[i], out var ip)) return ip;
            }
        }
        return socket is null ? "?" : Normalize(socket.Address);
    }

    private static bool TryIp(string? value, out string ip)
    {
        ip = "";
        if (string.IsNullOrWhiteSpace(value) || !IPAddress.TryParse(value.Trim(), out var a)) return false;
        ip = Normalize(a);
        return true;
    }

    private static string Normalize(IPAddress a) => (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();

    public async Task StopAsync()
    {
        _cts?.Cancel();
        try { _http?.Stop(); _http?.Close(); } catch { }
        if (_acceptLoop is not null) { try { await _acceptLoop.ConfigureAwait(false); } catch { } }
        _http = null;
        _acceptLoop = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
