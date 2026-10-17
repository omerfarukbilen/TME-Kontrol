using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace Tme.Core.Sessions;

/// <summary>
/// Hızlı tünel adları (…trycloudflare.com) cloudflared adresi yazdıktan birkaç saniye sonra DNS'te görünür. Bu arada
/// yapılan bir sorgu NXDOMAIN alır ve Windows bunu dakikalarca önbellekte tutar; o bilgisayardan davet adresine bir süre
/// ulaşılamaz. Çözüm: (1) kontrol eden taraf adresi, ad genel DNS'te çözülene dek göstermez (<see cref="WaitPublicAsync"/>);
/// (2) TME Destek, işletim sistemi "böyle bir ad yok" derse adı DNS-over-HTTPS ile çözer (<see cref="CreateHandler"/>).
/// DoH yalnız 1.1.1.1 / 1.0.0.1 (Cloudflare, IP adresiyle; sertifika IP için geçerli) üzerinden yapılır.
/// </summary>
public static class InviteDns
{
    private static readonly string[] DohServers = { "https://1.1.1.1/dns-query", "https://1.0.0.1/dns-query" };
    private static readonly HttpClient Doh = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(4) }) { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>Adı DoH ile çözer (A, sonra AAAA). Çözülemezse boş liste.</summary>
    public static async Task<IReadOnlyList<IPAddress>> ResolveDohAsync(string host, CancellationToken ct)
        => (await QueryAsync(host, ct).ConfigureAwait(false)).Addresses;

    /// <returns>Adresler + en az bir DoH sunucusunun yanıt verip vermediği.</returns>
    private static async Task<(List<IPAddress> Addresses, bool Reached)> QueryAsync(string host, CancellationToken ct)
    {
        var list = new List<IPAddress>();
        bool reached = false;
        foreach (var type in new[] { "A", "AAAA" })
        {
            foreach (var server in DohServers)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{server}?name={Uri.EscapeDataString(host)}&type={type}");
                    req.Headers.Accept.ParseAdd("application/dns-json");
                    using var resp = await Doh.SendAsync(req, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;
                    reached = true;
                    var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct).ConfigureAwait(false);
                    if (doc.TryGetProperty("Answer", out var ans) && ans.ValueKind == JsonValueKind.Array)
                        foreach (var a in ans.EnumerateArray())
                            if (a.TryGetProperty("data", out var d) && IPAddress.TryParse(d.GetString(), out var ip)) list.Add(ip);
                    break; // bu tür için sunucu yanıt verdi
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* sıradaki sunucu */ }
            }
            if (list.Count > 0) break;
        }
        return (list, reached);
    }

    /// <summary>
    /// Ad genel DNS'te (DoH) çözülene dek bekler; en çok <paramref name="max"/>. DoH'a hiç ulaşılamıyorsa
    /// (ağ engeli) beklemeden true döner — bu durumda doğrulama yapılamaz, akış yine sürer.
    /// </summary>
    public static async Task<bool> WaitPublicAsync(string host, TimeSpan max, CancellationToken ct)
    {
        var until = DateTime.UtcNow + max;
        while (true)
        {
            var (addrs, reached) = await QueryAsync(host, ct).ConfigureAwait(false);
            if (addrs.Count > 0 || !reached) return true;
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// WebSocket bağlantısı için ileti işleyici: önce işletim sistemi DNS'i, "böyle bir ad yok" olursa DoH.
    /// TLS sunucu adı (SNI) ve sertifika doğrulaması değişmez; yalnız IP'nin nereden bulunduğu değişir.
    /// </summary>
    public static HttpMessageInvoker CreateHandler() => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (ctx, ct) =>
        {
            var ep = ctx.DnsEndPoint;
            IPAddress[] addrs;
            try { addrs = await Dns.GetHostAddressesAsync(ep.Host, ct).ConfigureAwait(false); }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
            {
                addrs = (await ResolveDohAsync(ep.Host, ct).ConfigureAwait(false)).ToArray();
                if (addrs.Length == 0) throw;
            }
            Exception? last = null;
            foreach (var ip in addrs.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await s.ConnectAsync(new IPEndPoint(ip, ep.Port), ct).ConfigureAwait(false);
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { last = ex; s.Dispose(); }
            }
            throw last ?? new SocketException((int)SocketError.HostNotFound);
        },
    }, disposeHandler: true);
}
