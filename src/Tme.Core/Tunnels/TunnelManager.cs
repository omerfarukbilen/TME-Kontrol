using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tunnels;

/// <summary>
/// Controller tarafı: yerel dinleyiciler açar, her yerel bağlantı için host'a mux stream'i açıp
/// veriyi pompalar. TCP, UDP, SOCKS5 ve seri (yerel TCP → uzak COM) destekler.
/// </summary>
public sealed class TunnelManager : IAsyncDisposable
{
    private readonly IStreamMux _mux;
    private readonly ConcurrentDictionary<string, RunningTunnel> _tunnels = new();

    public event Action<TunnelInfo>? Updated;
    public event Action<string>? Removed;

    public TunnelManager(IStreamMux mux) => _mux = mux;

    public IReadOnlyList<TunnelInfo> List() => _tunnels.Values.Select(t => t.Info).ToList();

    public TunnelInfo Create(TunnelSpec spec)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var info = new TunnelInfo
        {
            TunnelId = id, Kind = spec.Kind, LocalPort = spec.LocalPort, Name = spec.Name,
            RemoteHost = spec.RemoteHost, RemotePort = spec.RemotePort, SerialPort = spec.SerialPort,
            State = "listening",
        };
        var rt = new RunningTunnel(info);
        _tunnels[id] = rt;
        try
        {
            IPAddress bind = spec.BindAll ? IPAddress.Any : IPAddress.Loopback;
            if (spec.Kind == "udp") StartUdp(rt, spec, bind);
            else StartTcpLike(rt, spec, bind);
        }
        catch (Exception ex)
        {
            info.State = "error";
            info.Error = ex is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"{spec.LocalPort} portu kullanımda." : ex.Message;
        }
        Updated?.Invoke(info);
        return info;
    }

    public void Remove(string id)
    {
        if (_tunnels.TryRemove(id, out var rt))
        {
            rt.Cancel();
            Removed?.Invoke(id);
        }
    }

    // ---- TCP / SOCKS / Serial (yerel TCP dinleyici) ----
    private void StartTcpLike(RunningTunnel rt, TunnelSpec spec, IPAddress bind)
    {
        var listener = new TcpListener(bind, spec.LocalPort);
        listener.Start();
        rt.Listener = listener;
        rt.Info.LocalPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        rt.Run(async ct =>
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient local;
                try { local = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { continue; }
                local.NoDelay = true;
                _ = HandleTcpClient(rt, spec, local, ct);
            }
        });
    }

    private async Task HandleTcpClient(RunningTunnel rt, TunnelSpec spec, TcpClient local, CancellationToken ct)
    {
        rt.AddConn(+1); Updated?.Invoke(rt.Info);
        var localStream = local.GetStream();
        try
        {
            StreamTarget target;
            if (spec.Kind == "socks")
            {
                var t = await Socks5.NegotiateAsync(localStream, ct).ConfigureAwait(false);
                if (t is null) return;
                target = t;
            }
            else if (spec.Kind == "serial")
            {
                target = StreamTarget.Serial(spec.SerialPort!, spec.Baud, spec.DataBits, spec.Parity, spec.StopBits, spec.Handshake);
            }
            else // tcp
            {
                target = StreamTarget.Tcp(spec.RemoteHost!, spec.RemotePort);
            }

            Stream remote;
            try { remote = await _mux.OpenStreamAsync(target, ct).ConfigureAwait(false); }
            catch (StreamOpenException ex) { rt.SetError(ex.Message); Updated?.Invoke(rt.Info); return; }

            await StreamPump.PumpAsync(localStream, remote,
                onAtoB: n => { rt.AddUp(n); }, onBtoA: n => { rt.AddDown(n); }, ct: ct).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            local.Dispose();
            rt.AddConn(-1);
            Updated?.Invoke(rt.Info);
        }
    }

    // ---- UDP ----
    private void StartUdp(RunningTunnel rt, TunnelSpec spec, IPAddress bind)
    {
        var udp = new UdpClient(new IPEndPoint(bind, spec.LocalPort));
        rt.Udp = udp;
        rt.Info.LocalPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var sources = new ConcurrentDictionary<string, UdpSource>();
        rt.Run(async ct =>
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult res;
                try { res = await udp.ReceiveAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch { continue; }

                var key = res.RemoteEndPoint.ToString();
                var src = sources.GetOrAdd(key, _ => CreateUdpSource(rt, spec, udp, res.RemoteEndPoint, ct));
                await src.SendToRemote(res.Buffer).ConfigureAwait(false);
            }
        });
    }

    private UdpSource CreateUdpSource(RunningTunnel rt, TunnelSpec spec, UdpClient udp, IPEndPoint localSource, CancellationToken ct)
    {
        var src = new UdpSource();
        rt.AddConn(+1); Updated?.Invoke(rt.Info);
        src.Task = Task.Run(async () =>
        {
            try
            {
                var remote = await _mux.OpenStreamAsync(StreamTarget.Udp(spec.RemoteHost!, spec.RemotePort), ct).ConfigureAwait(false);
                src.Remote = remote;
                // remote → local: len:u16 çerçeveli datagramları çöz ve yerel kaynağa gönder
                var buf = new byte[2];
                while (!ct.IsCancellationRequested)
                {
                    await ReadExact(remote, buf, 2, ct).ConfigureAwait(false);
                    int len = buf[0] | (buf[1] << 8);
                    var data = new byte[len];
                    await ReadExact(remote, data, len, ct).ConfigureAwait(false);
                    await udp.SendAsync(data, localSource, ct).ConfigureAwait(false);
                    rt.AddDown(len);
                }
            }
            catch { }
        }, ct);
        return src;
    }

    private static async Task ReadExact(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(read, count - read), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _tunnels.Keys.ToList()) Remove(id);
        await Task.CompletedTask;
    }

    private sealed class UdpSource
    {
        public Stream? Remote;
        public Task? Task;
        private readonly SemaphoreSlim _lock = new(1, 1);
        public async Task SendToRemote(byte[] datagram)
        {
            if (Remote is null) return;
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                var framed = new byte[2 + datagram.Length];
                framed[0] = (byte)(datagram.Length & 0xFF);
                framed[1] = (byte)(datagram.Length >> 8);
                datagram.CopyTo(framed, 2);
                await Remote.WriteAsync(framed).ConfigureAwait(false);
            }
            catch { }
            finally { _lock.Release(); }
        }
    }

    private sealed class RunningTunnel
    {
        public TunnelInfo Info { get; }
        public TcpListener? Listener;
        public UdpClient? Udp;
        private readonly CancellationTokenSource _cts = new();
        private long _up, _down;

        public RunningTunnel(TunnelInfo info) => Info = info;

        public void Run(Func<CancellationToken, Task> loop) => _ = Task.Run(() => loop(_cts.Token));

        public void AddUp(long n) { Info.BytesUp = Interlocked.Add(ref _up, n); }
        public void AddDown(long n) { Info.BytesDown = Interlocked.Add(ref _down, n); }
        public void AddConn(int d) { lock (this) Info.Connections = Math.Max(0, Info.Connections + d); }
        public void SetError(string msg) { Info.State = "error"; Info.Error = msg; }

        public void Cancel()
        {
            Info.State = "closed";
            _cts.Cancel();
            try { Listener?.Stop(); } catch { }
            try { Udp?.Dispose(); } catch { }
            _cts.Dispose();
        }
    }
}
