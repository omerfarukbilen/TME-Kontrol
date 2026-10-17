using System.Buffers.Binary;
using System.Text.Json;
using Tme.Core.Input;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Tunnels;

namespace Tme.Core.Sessions;

/// <summary>Controller tarafı oturum. Arayüzün sürdüğü yüzey: video olayları, kontrol, girdi, tüneller.</summary>
public sealed class ControllerSession : IAsyncDisposable
{
    private readonly Mux _mux;

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string Via { get; }
    public TunnelManager Tunnels { get; }

    /// <summary>Ham VideoFrame payload'ı (docs/PROTOKOL.md §5) — /view soketine aynen iletilir.</summary>
    public event Action<ReadOnlyMemory<byte>>? VideoFrameReceived;
    public event Action<JsonElement>? ControlReceived;
    public event Action<string>? Closed;

    public ControllerSession(SecureChannel channel, string via)
    {
        _mux = new Mux(channel, isHost: false);
        Via = via;
        Tunnels = new TunnelManager(_mux);
    }

    public void Start(string displayName)
    {
        _mux.MessageReceived += (type, payload) =>
        {
            if (type == MsgType.VideoFrame) VideoFrameReceived?.Invoke(payload);
        };
        _mux.ControlReceived += el => ControlReceived?.Invoke(el);
        _mux.Closed += ex => Closed?.Invoke(ex?.Message ?? "kapandı");
        _mux.Start();
        _ = _mux.SendControlAsync(new { type = "hello", name = displayName, app = "TME-Kontrol/1.0" });
    }

    // ---- UI → host ----
    public ValueTask SendInputAsync(byte[] inputPayload) => _mux.SendAsync(MsgType.Input, 0, inputPayload, Priority.High);

    public ValueTask SendAck(uint frameNo)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(p, frameNo);
        return _mux.SendAsync(MsgType.VideoAck, 0, p, Priority.High);
    }

    public ValueTask SelectMonitor(int index) => _mux.SendControlAsync(new { type = "selectMonitor", index });
    public ValueTask SetQuality(int jpeg, int maxFps, double scale) => _mux.SendControlAsync(new { type = "quality", jpeg, maxFps, scale });
    public ValueTask RequestKeyframe() => _mux.SendControlAsync(new { type = "keyframe" });
    public ValueTask RequestInventory() => _mux.SendControlAsync(new { type = "inventory" });
    public ValueTask SendClipboard(string text) => _mux.SendControlAsync(new { type = "clipboard", text });

    public ValueTask SendText(string text) => SendInputAsync(InputCodec.Text(text));
    public ValueTask SendCad() => SendInputAsync(InputCodec.SecureAttention());

    /// <summary>Tarayıcı key olayını (code) tarama koduna çevirip gönderir.</summary>
    public ValueTask SendKey(string code, bool down)
    {
        if (!ScanCodeMap.TryGet(code, out var scan)) return ValueTask.CompletedTask;
        return SendInputAsync(InputCodec.Key(scan, down));
    }

    public ValueTask SendMouseMove(ushort x, ushort y) => SendInputAsync(InputCodec.MouseMove(x, y));
    public ValueTask SendMouseButton(byte button, bool down) => SendInputAsync(InputCodec.MouseButton(button, down));
    public ValueTask SendWheel(short dx, short dy) => SendInputAsync(InputCodec.Wheel(dx, dy));
    public ValueTask ReleaseAll() => SendInputAsync(InputCodec.ReleaseAll());

    public double RttMs => _mux.RttMs;

    public async ValueTask DisposeAsync()
    {
        try { await _mux.SendControlAsync(new { type = "bye" }); } catch { }
        await Tunnels.DisposeAsync().ConfigureAwait(false);
        await _mux.DisposeAsync().ConfigureAwait(false);
    }
}
