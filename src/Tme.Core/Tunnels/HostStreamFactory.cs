using System.Net.Sockets;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tunnels;

/// <summary>
/// Host tarafı: controller'ın açtığı stream hedeflerine gerçek bağlantı kurar.
/// Mux.StreamAcceptHandler olarak takılır. İzin denetimi dışarıdan verilir.
/// </summary>
public sealed class HostStreamFactory
{
    /// <summary>Ağ tünellerine (tcp/udp) izin var mı?</summary>
    public Func<bool> AllowTunnel { get; init; } = () => true;
    /// <summary>Seri porta izin var mı?</summary>
    public Func<bool> AllowSerial { get; init; } = () => true;

    public async Task<Stream> CreateAsync(StreamTarget target, CancellationToken ct)
    {
        switch (target.Kind)
        {
            case "tcp":
            {
                if (!AllowTunnel()) throw new UnauthorizedAccessException("Ağ tüneli izni yok.");
                var client = new TcpClient();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await client.ConnectAsync(target.Host!, target.Port, timeout.Token).ConfigureAwait(false);
                    client.NoDelay = true;
                    return new TcpOwningStream(client);
                }
                catch (Exception ex) when (ex is not UnauthorizedAccessException)
                {
                    client.Dispose();
                    throw new IOException($"{target.Host}:{target.Port} bağlanılamadı: {ex.Message}");
                }
            }
            case "udp":
            {
                if (!AllowTunnel()) throw new UnauthorizedAccessException("Ağ tüneli izni yok.");
                var udp = new UdpClient();
                try { udp.Connect(target.Host!, target.Port); }
                catch (Exception ex) { udp.Dispose(); throw new IOException($"UDP {target.Host}:{target.Port}: {ex.Message}"); }
                return new DatagramFramingStream(udp);
            }
            case "serial":
            {
                if (!AllowSerial()) throw new UnauthorizedAccessException("Seri port izni yok.");
                return new SerialStream(target);
            }
            default:
                throw new NotSupportedException($"Bilinmeyen hedef türü: {target.Kind}");
        }
    }
}

/// <summary>TcpClient sahipliğini taşıyan NetworkStream sarmalayıcı.</summary>
internal sealed class TcpOwningStream(TcpClient client) : Stream
{
    private readonly NetworkStream _ns = client.GetStream();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set { } }
    public override void Flush() => _ns.Flush();
    public override Task FlushAsync(CancellationToken ct) => _ns.FlushAsync(ct);
    public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => _ns.ReadAsync(b, ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => _ns.WriteAsync(b, ct);
    public override int Read(byte[] b, int o, int c) => _ns.Read(b, o, c);
    public override void Write(byte[] b, int o, int c) => _ns.Write(b, o, c);
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) client.Dispose(); base.Dispose(disposing); }
}
