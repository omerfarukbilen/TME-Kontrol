using System.Text.Json;

namespace Tme.Core.Protocol;

/// <summary>
/// Mux'un tünel katmanına sunduğu yüzey (Ajan A uygular, Ajan C kullanır).
/// </summary>
public interface IStreamMux
{
    /// <summary>Karşı tarafta hedefe bağlanan çift yönlü, akış kontrollü bir stream açar. Red durumunda <see cref="StreamOpenException"/>.</summary>
    Task<Stream> OpenStreamAsync(StreamTarget target, CancellationToken ct = default);

    /// <summary>
    /// Karşı taraf stream açmak istediğinde çağrılır (host tarafı). Hedefe bağlanmış uç nokta stream'ini döndürür;
    /// reddetmek için istisna fırlatır (mesajı karşı tarafa iletilir). Mux, dönen stream ile mux stream'i arasında
    /// <see cref="StreamPump"/> ile veri pompalar ve bitince ikisini de kapatır. null ise tüm istekler reddedilir.
    /// </summary>
    Func<StreamTarget, CancellationToken, Task<Stream>>? StreamAcceptHandler { get; set; }
}

/// <summary>Kontrol kanalına JSON gönderme/alma yüzeyi.</summary>
public interface IControlChannel
{
    ValueTask SendControlAsync(object message, CancellationToken ct = default);
    event Action<JsonElement>? ControlReceived;
}

public static class StreamPump
{
    /// <summary>İki stream arasında iki yönlü kopyalar; biri bitince/hata verince ikisini de kapatır.</summary>
    public static async Task PumpAsync(Stream a, Stream b, Action<long>? onAtoB = null, Action<long>? onBtoA = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Copy(Stream src, Stream dst, Action<long>? count)
        {
            var buf = new byte[Wire.MaxStreamDataChunk];
            try
            {
                int n;
                while ((n = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                    await dst.FlushAsync(cts.Token).ConfigureAwait(false);
                    count?.Invoke(n);
                }
            }
            catch (Exception) when (cts.IsCancellationRequested || true) { }
            finally { cts.Cancel(); }
        }
        try { await Task.WhenAll(Copy(a, b, onAtoB), Copy(b, a, onBtoA)).ConfigureAwait(false); }
        finally
        {
            try { await a.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await b.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
