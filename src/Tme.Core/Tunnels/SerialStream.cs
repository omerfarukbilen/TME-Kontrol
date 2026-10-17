using System.IO.Ports;
using Tme.Core.Protocol;

namespace Tme.Core.Tunnels;

/// <summary>Bir seri portu (COM) çift yönlü akış olarak sunar. Host tarafında kullanılır.</summary>
public sealed class SerialStream : Stream
{
    private readonly SerialPort _port;
    private readonly Stream _base;

    public SerialStream(StreamTarget t)
    {
        var name = t.SerialPort ?? throw new InvalidDataException("Seri port adı yok.");
        _port = new SerialPort(name, t.Baud, ParseParity(t.Parity), t.DataBits, ParseStopBits(t.StopBits))
        {
            Handshake = ParseHandshake(t.Handshake),
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = SerialPort.InfiniteTimeout,
            DtrEnable = true,
            RtsEnable = true,
        };
        try { _port.Open(); }
        catch (Exception ex) { throw new IOException($"{name} açılamadı: {ex.Message}"); }
        _base = _port.BaseStream;
    }

    public static Parity ParseParity(string s) => Enum.TryParse<Parity>(s, true, out var p) ? p : Parity.None;
    public static StopBits ParseStopBits(string s) => Enum.TryParse<StopBits>(s, true, out var p) ? p : StopBits.One;
    public static Handshake ParseHandshake(string s) => Enum.TryParse<Handshake>(s, true, out var p) ? p : Handshake.None;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set { } }
    public override void Flush() => _base.Flush();
    public override Task FlushAsync(CancellationToken ct) => _base.FlushAsync(ct);
    public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => _base.ReadAsync(b, ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => _base.WriteAsync(b, ct);
    public override int Read(byte[] b, int o, int c) => _base.Read(b, o, c);
    public override void Write(byte[] b, int o, int c) => _base.Write(b, o, c);
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _port.Dispose(); } catch { } }
        base.Dispose(disposing);
    }
}
