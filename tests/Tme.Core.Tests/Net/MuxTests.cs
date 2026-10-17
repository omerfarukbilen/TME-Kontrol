using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tests.Net;

public class MuxTests
{
    private static async Task<(Mux Host, Mux Controller)> PairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var opts = new HostAuthOptions
        {
            HostId = "123456789",
            Salt = new byte[16],
            Iterations = 1000,
            GetCredentials = () => new[] { new HostCredential("pw", false) },
        };

        var clientTcp = new TcpClient();
        var connect = clientTcp.ConnectAsync(IPAddress.Loopback, port);
        var serverTcp = await listener.AcceptTcpClientAsync();
        await connect;
        listener.Stop();

        var serverChanTask = SecureChannel.AcceptAsServerAsync(
            new RemoteEndpointStream(serverTcp.GetStream(), "127.0.0.1:1"), opts, default);
        var clientChanTask = SecureChannel.ConnectAsClientAsync(clientTcp.GetStream(), "pw", null, default);
        await Task.WhenAll(serverChanTask, clientChanTask);

        var host = new Mux(serverChanTask.Result, isHost: true);
        var controller = new Mux(clientChanTask.Result, isHost: false);
        host.Start();
        controller.Start();
        return (host, controller);
    }

    [Fact]
    public async Task Bye_Always_Reaches_Peer_With_Flush_On_Close()
    {
        // Kapanışta bye kuyrukta kalmamalı: FlushAsync sonrası dispose, iki yönde trafik varken bile.
        for (int round = 0; round < 40; round++)
        {
            var (host, controller) = await PairAsync();
            await using (controller)
            {
                var bye = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                controller.ControlReceived += el =>
                {
                    if (el.GetProperty("type").GetString() == "bye") bye.TrySetResult(el.GetProperty("reason").GetString()!);
                };
                // ControllerSession bye nedenini Closed anında okur: bye, kapanıştan (EOF) önce gelmiş olmalı.
                var closedAfterBye = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                controller.Closed += _ => closedAfterBye.TrySetResult(bye.Task.IsCompleted);
                using var stop = new CancellationTokenSource();
                var frame = new byte[16 * 1024];
                var flood = Task.Run(async () =>
                {
                    try
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            if (host.PendingNormalBytes < 512 * 1024)
                                await host.SendAsync(MsgType.VideoFrame, 0, frame, Priority.Normal);
                            await controller.SendAsync(MsgType.Input, 0, new byte[8], Priority.High);
                            await Task.Yield();
                        }
                    }
                    catch (ObjectDisposedException) { } // host kapandı
                });
                await Task.Delay(20);

                await host.SendControlAsync(new { type = "bye", reason = "kicked" });
                bool flushed = await host.FlushAsync(Mux.CloseFlushTimeout);
                await host.DisposeAsync();
                stop.Cancel();
                await flood;

                Assert.True(flushed, $"tur {round}: kuyruk boşalmadı");
                Assert.Equal("kicked", await bye.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.True(await closedAfterBye.Task.WaitAsync(TimeSpan.FromSeconds(5)), $"tur {round}: kapanış bye'dan önce");
            }
        }
    }

    [Fact]
    public async Task Flush_Returns_False_After_Close()
    {
        var (host, controller) = await PairAsync();
        await controller.DisposeAsync();
        await host.DisposeAsync();
        Assert.False(await host.FlushAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task Control_Json_RoundTrip()
    {
        var (host, controller) = await PairAsync();
        await using (host)
        await using (controller)
        {
            var tcs = new TaskCompletionSource<string>();
            host.ControlReceived += el => tcs.TrySetResult(el.GetProperty("type").GetString()!);
            await controller.SendControlAsync(new { type = "hello", name = "PC" });
            var type = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("hello", type);
        }
    }

    [Fact]
    public async Task Stream_Echo_LargeData()
    {
        var (host, controller) = await PairAsync();
        await using (host)
        await using (controller)
        {
            // Host tarafı: açılan stream'i bir echo belleğine bağla
            host.StreamAcceptHandler = (_, _) => Task.FromResult<Stream>(new EchoStream());

            var s = await controller.OpenStreamAsync(StreamTarget.Tcp("x", 1));
            var data = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);
            var readBack = new byte[data.Length];

            var writeTask = Task.Run(async () =>
            {
                await s.WriteAsync(data);
                await s.FlushAsync();
            });
            var readTask = Task.Run(async () =>
            {
                int off = 0;
                while (off < readBack.Length)
                {
                    int n = await s.ReadAsync(readBack.AsMemory(off));
                    if (n == 0) break;
                    off += n;
                }
                return off;
            });

            await writeTask.WaitAsync(TimeSpan.FromSeconds(30));
            int total = await readTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(data.Length, total);
            Assert.True(data.AsSpan().SequenceEqual(readBack));
        }
    }

    [Fact]
    public async Task Many_Concurrent_Streams()
    {
        var (host, controller) = await PairAsync();
        await using (host)
        await using (controller)
        {
            host.StreamAcceptHandler = (_, _) => Task.FromResult<Stream>(new EchoStream());

            var tasks = Enumerable.Range(0, 20).Select(async i =>
            {
                var s = await controller.OpenStreamAsync(StreamTarget.Tcp("x", i));
                var payload = RandomNumberGenerator.GetBytes(64 * 1024);
                await s.WriteAsync(payload);
                var back = new byte[payload.Length];
                int off = 0;
                while (off < back.Length)
                {
                    int n = await s.ReadAsync(back.AsMemory(off));
                    if (n == 0) break;
                    off += n;
                }
                await s.DisposeAsync();
                return payload.AsSpan().SequenceEqual(back);
            });
            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.All(results, Assert.True);
        }
    }
}

/// <summary>Yazılanı aynen geri okutan bellek içi echo stream (pipe).</summary>
internal sealed class EchoStream : Stream
{
    private readonly System.Threading.Channels.Channel<byte[]> _ch =
        System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
    private byte[]? _cur;
    private int _pos;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set { } }
    public override void Flush() { }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_cur is null || _pos >= _cur.Length)
        {
            if (!await _ch.Reader.WaitToReadAsync(ct)) return 0;
            _ch.Reader.TryRead(out _cur);
            _pos = 0;
        }
        int n = Math.Min(buffer.Length, _cur!.Length - _pos);
        _cur.AsSpan(_pos, n).CopyTo(buffer.Span);
        _pos += n;
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        _ch.Writer.TryWrite(buffer.ToArray());
        return ValueTask.CompletedTask;
    }

    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().Result;
    public override void Write(byte[] b, int o, int c) => WriteAsync(b.AsMemory(o, c)).AsTask().Wait();
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) { }
    protected override void Dispose(bool disposing) { _ch.Writer.TryComplete(); base.Dispose(disposing); }
}
