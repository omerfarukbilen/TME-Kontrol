using System.Net.WebSockets;

namespace Tme.Core.Net;

/// <summary>
/// ws:// veya wss:// adresine bağlanıp el sıkışmaya hazır ham akış döndürür
/// (ardından <see cref="SecureChannel.ConnectAsClientAsync"/> bu akış üzerinde çalışır).
/// </summary>
public static class WsConnector
{
    public static bool IsWsUrl(string target)
        // nosemgrep: javascript.lang.security.detect-insecure-websocket.detect-insecure-websocket -- yalnız şema tanıma; dış adresler wss (TLS), ws:// yalnız 127.0.0.1 yerel dinleyici/testler içindir
        => target.TrimStart().StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
        || target.TrimStart().StartsWith("wss://", StringComparison.OrdinalIgnoreCase);

    /// <param name="configure">İsteğe bağlı: ek başlıklar vb. (ör. erişim vekili başlıkları).</param>
    public static async Task<Stream> ConnectAsync(string url, CancellationToken ct = default,
        Action<ClientWebSocketOptions>? configure = null)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
            throw new FormatException("Geçersiz WebSocket adresi (ws:// veya wss:// bekleniyor).");

        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        configure?.Invoke(ws.Options);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await ws.ConnectAsync(uri, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw new IOException($"{uri.Host} adresine bağlanılamadı (zaman aşımı).");
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException)
        {
            ws.Dispose();
            throw new IOException($"{uri.Host} adresine bağlanılamadı: {ex.Message}", ex);
        }
        catch { ws.Dispose(); throw; }
        return new RemoteEndpointStream(new WebSocketStream(ws), uri.Authority);
    }
}
