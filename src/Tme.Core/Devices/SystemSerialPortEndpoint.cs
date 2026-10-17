using System.IO.Ports;
using Tme.Core.Tunnels;

namespace Tme.Core.Devices;

/// <summary>Host tarafı gerçek COM portu ucu (System.IO.Ports). Ayar ve RTS/DTR/BREAK uygular, CTS/DSR/DCD/RI bildirir.</summary>
public sealed class SystemSerialPortEndpoint : ISerialEndpoint
{
    private readonly SerialPort _port;
    private readonly Stream _base;
    private SerialLines _lastInputs = (SerialLines)0xFF;

    public event Action<SerialConfig>? ConfigChanged { add { } remove { } }
    public event Action<SerialLines>? LinesChanged;

    public SystemSerialPortEndpoint(string portName, SerialConfig cfg)
    {
        _port = new SerialPort(portName)
        {
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = SerialPort.InfiniteTimeout,
        };
        Configure(cfg);
        // Uzak uygulama hatları açana kadar pasif: DTR/RTS kapalı (Arduino gibi kartları gereksiz sıfırlamamak için).
        _port.DtrEnable = false;
        _port.RtsEnable = false;
        _port.Open(); // UnauthorizedAccessException → kullanımda
        _base = _port.BaseStream;
        _port.PinChanged += (_, _) => ReportInputs();
        _ = Task.Run(async () => { await Task.Delay(50).ConfigureAwait(false); ReportInputs(); });
    }

    private void Configure(SerialConfig cfg)
    {
        _port.BaudRate = cfg.Baud;
        _port.DataBits = cfg.DataBits;
        _port.Parity = SerialStream.ParseParity(cfg.Parity);
        _port.StopBits = SerialStream.ParseStopBits(cfg.StopBits);
        _port.Handshake = SerialStream.ParseHandshake(cfg.Handshake);
    }

    private void ReportInputs()
    {
        SerialLines l = SerialLines.None;
        try
        {
            if (!_port.IsOpen) return;
            if (_port.CtsHolding) l |= SerialLines.Cts;
            if (_port.DsrHolding) l |= SerialLines.Dsr;
            if (_port.CDHolding) l |= SerialLines.Dcd;
        }
        catch { return; }
        if (l == _lastInputs) return;
        _lastInputs = l;
        LinesChanged?.Invoke(l);
    }

    public void ApplyConfig(SerialConfig config) => Configure(config);

    public void ApplyLines(SerialLines lines)
    {
        bool rtsHandshake = _port.Handshake is Handshake.RequestToSend or Handshake.RequestToSendXOnXOff;
        if (!rtsHandshake) _port.RtsEnable = lines.HasFlag(SerialLines.Rts);
        _port.DtrEnable = lines.HasFlag(SerialLines.Dtr);
        _port.BreakState = lines.HasFlag(SerialLines.Break);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        try { return await _base.ReadAsync(buffer, ct).ConfigureAwait(false); }
        catch (Exception) when (!_port.IsOpen) { return 0; }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => _base.WriteAsync(data, ct);

    public ValueTask DisposeAsync()
    {
        try { _port.Dispose(); } catch { }
        return ValueTask.CompletedTask;
    }
}
