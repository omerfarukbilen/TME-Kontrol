using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tests.Net;

public class WsTransportTests
{
    private static readonly TimeSpan T = TimeSpan.FromSeconds(30);

    private static HostAuthOptions Opts(string password, AuthThrottle? throttle = null,
        Func<AuthContext, CancellationToken, Task<AuthDecision>>? authorize = null) => new()
        {
            HostId = "123456789",
            Salt = new byte[16],
            Iterations = 1000,
            GetCredentials = () => new[] { new HostCredential(password, false) },
            Authorize = authorize,
            Throttle = throttle ?? new AuthThrottle { FailureDelay = TimeSpan.Zero },
        };

    /// <summary>Listener: her bağlantıda host el sıkışmasını çalıştırır, sonucu kuyruğa koyar.</summary>
    private sealed class HostHarness : IAsyncDisposable
    {
        public WsHostListener Listener { get; } = new();
        public ConcurrentQueue<string> Addresses { get; } = new();
        public System.Threading.Channels.Channel<Task<SecureChannel>> Results { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<Task<SecureChannel>>();

        public HostHarness(Func<HostAuthOptions> opts)
        {
            Listener.ConnectionAccepted = (raw, remote) =>
            {
                Addresses.Enqueue(remote);
                var t = SecureChannel.AcceptAsServerAsync(raw, opts(), default);
                Results.Writer.TryWrite(t);
                return t.ContinueWith(_ => { });
            };
            Listener.Start(0);
        }

        public string Url => $"ws://127.0.0.1:{Listener.Port}/";
        public async Task<SecureChannel> NextAsync() => await (await Results.Reader.ReadAsync().AsTask().WaitAsync(T)).WaitAsync(T);
        public ValueTask DisposeAsync() => Listener.DisposeAsync();
    }

    [Fact]
    public async Task Handshake_Over_Ws_And_Mux_Stream_5MB()
    {
        await using var h = new HostHarness(() => Opts("pw"));
        var raw = await WsConnector.ConnectAsync(h.Url);
        var clientCh = await SecureChannel.ConnectAsClientAsync(raw, "pw", null, default).WaitAsync(T);
        var serverCh = await h.NextAsync();
        Assert.Equal("123456789", clientCh.RemoteHostId);
        Assert.True(h.Addresses.TryPeek(out var addr));
        Assert.Equal("127.0.0.1", addr);

        var host = new Mux(serverCh, isHost: true);
        var controller = new Mux(clientCh, isHost: false);
        host.Start();
        controller.Start();
        await using (host)
        await using (controller)
        {
            host.StreamAcceptHandler = (_, _) => Task.FromResult<Stream>(new EchoStream());
            var s = await controller.OpenStreamAsync(StreamTarget.Tcp("x", 1));
            var data = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);
            var back = new byte[data.Length];
            var write = Task.Run(async () => { await s.WriteAsync(data); await s.FlushAsync(); });
            var read = Task.Run(async () =>
            {
                int off = 0;
                while (off < back.Length)
                {
                    int n = await s.ReadAsync(back.AsMemory(off));
                    if (n == 0) break;
                    off += n;
                }
                return off;
            });
            await write.WaitAsync(T);
            Assert.Equal(data.Length, await read.WaitAsync(T));
            Assert.True(data.AsSpan().SequenceEqual(back));
        }
    }

    [Fact]
    public async Task Wrong_Password_Is_Rejected()
    {
        await using var h = new HostHarness(() => Opts("dogru"));
        var raw = await WsConnector.ConnectAsync(h.Url);
        var ex = await Assert.ThrowsAsync<AuthenticationFailedException>(
            () => SecureChannel.ConnectAsClientAsync(raw, "yanlis", null, default).WaitAsync(T));
        Assert.Equal(AuthFailReason.BadPassword, ex.Reason);
        await Assert.ThrowsAnyAsync<Exception>(() => h.NextAsync());
        await raw.DisposeAsync();
    }

    [Fact]
    public async Task Throttle_Key_Comes_From_Forwarded_Header()
    {
        var throttle = new AuthThrottle { MaxFailures = 2, FailureDelay = TimeSpan.Zero };
        var seen = new ConcurrentQueue<string>();
        await using var h = new HostHarness(() => Opts("pw", throttle,
            (ctx, _) => { seen.Enqueue(ctx.RemoteEndPoint); return Task.FromResult(AuthDecision.Accept); }));

        async Task<AuthFailReason?> Attempt(string pw, Action<ClientWebSocketOptions> cfg)
        {
            var raw = await WsConnector.ConnectAsync(h.Url, default, cfg);
            try
            {
                var ch = await SecureChannel.ConnectAsClientAsync(raw, pw, null, default).WaitAsync(T);
                await ch.DisposeAsync();
                return null;
            }
            catch (AuthenticationFailedException e) { await raw.DisposeAsync(); return e.Reason; }
        }

        Action<ClientWebSocketOptions> a = o => o.SetRequestHeader("X-Forwarded-For", "198.51.100.9, 203.0.113.7");
        Action<ClientWebSocketOptions> b = o => o.SetRequestHeader("X-Forwarded-For", "203.0.113.8");
        Action<ClientWebSocketOptions> cf = o =>
        {
            o.SetRequestHeader("CF-Connecting-IP", "192.0.2.44");
            o.SetRequestHeader("X-Forwarded-For", "203.0.113.7");
        };

        Assert.Equal(AuthFailReason.BadPassword, await Attempt("x", a));
        Assert.Equal(AuthFailReason.Locked, await Attempt("x", a));
        Assert.Equal(AuthFailReason.Locked, await Attempt("pw", a)); // doğru parola da kilitli
        Assert.True(throttle.IsLocked("203.0.113.7"));
        Assert.False(throttle.IsLocked("127.0.0.1"));

        Assert.Null(await Attempt("pw", b)); // başka istemci etkilenmez
        Assert.Null(await Attempt("pw", cf)); // CF-Connecting-IP önceliklidir
        Assert.Equal(new[] { "203.0.113.8", "192.0.2.44" }, seen.ToArray());
        Assert.Contains("203.0.113.7", h.Addresses);
    }

    [Fact]
    public void ResolveClientAddress_Trusts_Headers_Only_From_Loopback()
    {
        var headers = new Dictionary<string, string> { ["X-Forwarded-For"] = "203.0.113.7", ["CF-Connecting-IP"] = "bozuk" };
        string? H(string n) => headers.TryGetValue(n, out var v) ? v : null;

        Assert.Equal("203.0.113.7", WsHostListener.ResolveClientAddress(new IPEndPoint(IPAddress.Loopback, 5000), H));
        Assert.Equal("10.1.2.3", WsHostListener.ResolveClientAddress(new IPEndPoint(IPAddress.Parse("10.1.2.3"), 5000), H));
        Assert.Equal("127.0.0.1", WsHostListener.ResolveClientAddress(new IPEndPoint(IPAddress.Loopback, 5000), _ => null));
        Assert.Equal("127.0.0.1", WsHostListener.ResolveClientAddress(new IPEndPoint(IPAddress.Loopback, 5000), _ => "a, b"));
    }

    [Fact]
    public void ThrottleKey_Ignores_Source_Port()
    {
        Assert.Equal("10.0.0.1", SecureChannel.ThrottleKey("10.0.0.1:1111"));
        Assert.Equal("10.0.0.1", SecureChannel.ThrottleKey("10.0.0.1:2222"));
        Assert.Equal("::1", SecureChannel.ThrottleKey("[::1]:5000"));
        Assert.Equal("10.0.0.1", SecureChannel.ThrottleKey("[::ffff:10.0.0.1]:5000"));
        Assert.Equal("203.0.113.7", SecureChannel.ThrottleKey("203.0.113.7"));
        // Relay: etiket controller IP'sini taşıyorsa o IP, taşımıyorsa (eski relay) ortak anahtar.
        Assert.Equal("203.0.113.9", SecureChannel.ThrottleKey("relay/203.0.113.9"));
        Assert.Equal("2001:db8::1", SecureChannel.ThrottleKey("relay/2001:db8::1"));
        Assert.Equal("10.0.0.1", SecureChannel.ThrottleKey("relay/::ffff:10.0.0.1"));
        Assert.Equal(AuthThrottle.SharedRelayKey, SecureChannel.ThrottleKey("relay"));
        Assert.Equal(AuthThrottle.SharedRelayKey, SecureChannel.ThrottleKey("relay/abcd"));
        Assert.Equal(AuthThrottle.SharedRelayKey, SecureChannel.ThrottleKey("relay/12345678")); // sayısal biçim IP sayılmaz
    }

    /// <summary>Ham WebSocket ↔ WebSocketStream: istemci ham, sunucu tarafı akış.</summary>
    private static async Task<(WsHostListener L, ClientWebSocket Client, Stream Server)> RawPairAsync()
    {
        var l = new WsHostListener();
        var tcs = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource();
        l.ConnectionAccepted = async (s, _) => { tcs.TrySetResult(s); await done.Task; };
        l.Start(0);
        var c = new ClientWebSocket();
        await c.ConnectAsync(new Uri($"ws://127.0.0.1:{l.Port}/"), default);
        var server = await tcs.Task.WaitAsync(T);
        return (l, c, server);
    }

    private static async Task<int> ReadFullyAsync(Stream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(off));
            if (n == 0) break;
            off += n;
        }
        return off;
    }

    [Fact]
    public async Task Large_And_Fragmented_Messages_Become_Byte_Stream()
    {
        var (l, c, server) = await RawPairAsync();
        await using (l)
        await using (server)
        using (c)
        {
            var big = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
            var frag = RandomNumberGenerator.GetBytes(100_000);

            var send = Task.Run(async () =>
            {
                await c.SendAsync(big, WebSocketMessageType.Binary, true, default);    // tek büyük mesaj
                await c.SendAsync(Array.Empty<byte>(), WebSocketMessageType.Binary, true, default); // boş mesaj ≠ EOF
                for (int off = 0; off < frag.Length; off += 7_001)                    // tek mesaj, çok parça
                {
                    int n = Math.Min(7_001, frag.Length - off);
                    await c.SendAsync(frag.AsMemory(off, n), WebSocketMessageType.Binary, off + n == frag.Length, default);
                }
            });
            var got = new byte[big.Length + frag.Length];
            Assert.Equal(got.Length, await ReadFullyAsync(server, got).WaitAsync(T));
            await send.WaitAsync(T);
            Assert.True(got.AsSpan(0, big.Length).SequenceEqual(big));
            Assert.True(got.AsSpan(big.Length).SequenceEqual(frag));

            // Ters yön: büyük yazma MaxSendMessage'lık mesajlara bölünür.
            var outData = RandomNumberGenerator.GetBytes(1_000_000);
            var write = server.WriteAsync(outData).AsTask();
            var recv = new MemoryStream();
            var rb = new byte[100_000];
            int messages = 0;
            while (recv.Length < outData.Length)
            {
                var r = await c.ReceiveAsync(rb.AsMemory(), default).AsTask().WaitAsync(T);
                Assert.Equal(WebSocketMessageType.Binary, r.MessageType);
                Assert.True(r.Count <= WebSocketStream.MaxSendMessage);
                recv.Write(rb, 0, r.Count);
                if (r.EndOfMessage) messages++;
            }
            await write.WaitAsync(T);
            Assert.True(outData.AsSpan().SequenceEqual(recv.ToArray()));
            Assert.True(messages >= outData.Length / WebSocketStream.MaxSendMessage);
        }
    }

    [Fact]
    public async Task Text_Message_Is_Rejected()
    {
        var (l, c, server) = await RawPairAsync();
        await using (l)
        await using (server)
        using (c)
        {
            await c.SendAsync("selam"u8.ToArray(), WebSocketMessageType.Text, true, default);
            await Assert.ThrowsAsync<InvalidDataException>(() => server.ReadAsync(new byte[16]).AsTask().WaitAsync(T));
        }
    }

    [Fact]
    public async Task Close_Handshake_Both_Directions()
    {
        // İstemci (ham) kapatır → sunucu akışı 0 döner ve kapanışı yanıtlar.
        var (l, c, server) = await RawPairAsync();
        await using (l)
        {
            var closing = c.CloseAsync(WebSocketCloseStatus.NormalClosure, "bitti", default);
            Assert.Equal(0, await server.ReadAsync(new byte[16]).AsTask().WaitAsync(T));
            await closing.WaitAsync(T);
            Assert.Equal(WebSocketState.Closed, c.State);
            Assert.Equal(0, await server.ReadAsync(new byte[16]).AsTask().WaitAsync(T)); // EOF kalıcı
            await server.DisposeAsync();
            c.Dispose();
        }

        // Sunucu akışı dispose → ham istemci Close alır, akış sonu.
        var (l2, c2, server2) = await RawPairAsync();
        await using (l2)
        using (c2)
        {
            var dispose = server2.DisposeAsync().AsTask();
            var r = await c2.ReceiveAsync(new byte[16].AsMemory(), default).AsTask().WaitAsync(T);
            Assert.Equal(WebSocketMessageType.Close, r.MessageType);
            Assert.Equal(WebSocketCloseStatus.NormalClosure, c2.CloseStatus);
            await c2.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
            await dispose.WaitAsync(T);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => server2.WriteAsync(new byte[1]).AsTask());
        }

        // WsConnector akışı dispose → sunucu akışı 0 döner.
        var l3 = new WsHostListener();
        var tcs = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        l3.ConnectionAccepted = (s, _) => { tcs.TrySetResult(s); return Task.CompletedTask; };
        l3.Start(0);
        await using (l3)
        {
            var client = await WsConnector.ConnectAsync($"ws://127.0.0.1:{l3.Port}/");
            var srv = await tcs.Task.WaitAsync(T);
            var pending = srv.ReadAsync(new byte[16]).AsTask();
            await client.DisposeAsync();
            Assert.Equal(0, await pending.WaitAsync(T));
            await srv.DisposeAsync();
        }
    }

    [Fact]
    public async Task Connector_Rejects_Bad_Url_And_Non_Ws_Endpoint()
    {
        await Assert.ThrowsAsync<FormatException>(() => WsConnector.ConnectAsync("http://127.0.0.1:1/"));
        await using var l = new WsHostListener();
        l.Start(0);
        // Dinleyici yalnız WebSocket kabul eder; düz HTTP 426.
        using var http = new HttpClient();
        var resp = await http.GetAsync($"http://127.0.0.1:{l.Port}/");
        Assert.Equal((HttpStatusCode)426, resp.StatusCode);
        // Kapalı port → IOException
        int port = l.Port;
        await l.StopAsync();
        await Assert.ThrowsAsync<IOException>(() => WsConnector.ConnectAsync($"ws://127.0.0.1:{port}/"));
    }
}
