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
    /// <param name="invoker">İsteğe bağlı HTTP işleyicisi (ör. özel ad çözümlü — davet bağlantısı, InviteDns).</param>
    public static async Task<Stream> ConnectAsync(string url, CancellationToken ct = default,
        Action<ClientWebSocketOptions>? configure = null, HttpMessageInvoker? invoker = null)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
            throw new FormatException("Geçersiz WebSocket adresi (ws:// veya wss:// bekleniyor).");
        if (uri.Scheme == "ws" && !uri.IsLoopback)
            throw new FormatException("Düz ws:// yalnız yerel adreslerde kullanılabilir; wss:// kullanın.");

        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        configure?.Invoke(ws.Options);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (invoker is null) await ws.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);
            else await ws.ConnectAsync(uri, invoker, timeout.Token).ConfigureAwait(false);
        }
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
