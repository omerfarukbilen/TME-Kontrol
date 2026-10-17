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
    private volatile string? _byeReason;

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string Via { get; }
    public TunnelManager Tunnels { get; }
    /// <summary>Ethernet köprüsü + seri/USB cihazlar (ether.* / device.* komutları).</summary>
    public ControllerPeripherals Peripherals { get; }

    /// <summary>Ham VideoFrame payload'ı (docs/PROTOKOL.md §5, JPEG karo).</summary>
    public event Action<ReadOnlyMemory<byte>>? VideoFrameReceived;
    /// <summary>Her video mesajı (VideoFrame veya VideoH264) türüyle; /view soketine tür baytıyla iletilir.</summary>
    public event Action<MsgType, ReadOnlyMemory<byte>>? VideoReceived;

    /// <summary>Controller'ın çözebildiği codec'ler (hello'da bildirilir). Tme.App: ["h264","jpeg"].</summary>
    public static readonly string[] DefaultCodecs = ["h264", "jpeg"];
    public event Action<JsonElement>? ControlReceived;
    public event Action<string>? Closed;

    public ControllerSession(SecureChannel channel, string via)
    {
        _mux = new Mux(channel, isHost: false);
        Via = via;
        Tunnels = new TunnelManager(_mux);
        Peripherals = new ControllerPeripherals(SessionId, _mux, _mux);
    }

    /// <param name="codecs">null ise hello codec listesi içermez (host v1 gibi JPEG karo yollar).</param>
    public void Start(string displayName, IReadOnlyList<string>? codecs = null)
    {
        _mux.MessageReceived += (type, payload) =>
        {
            if (type is not (MsgType.VideoFrame or MsgType.VideoH264)) return;
            // Mux alım tamponu havuza döner; olay işleyicileri (async WebSocket gönderimi) için kopyala.
            var copy = payload.ToArray();
            if (type == MsgType.VideoFrame) VideoFrameReceived?.Invoke(copy);
            VideoReceived?.Invoke(type, copy);
        };
        _mux.ControlReceived += el =>
        {
            // bye, kapanıştan (EOF) önce aynı alım döngüsünde gelir; nedeni kapanış metni için sakla.
            if (el.TryGetProperty("type", out var t) && t.GetString() == "bye")
                _byeReason = el.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
            ControlReceived?.Invoke(el);
        };
        _mux.Closed += ex => Closed?.Invoke(CloseReasons.Describe(_byeReason, ex));
        _mux.Start();
        _ = codecs is null
            ? _mux.SendControlAsync(new { type = "hello", name = displayName, app = "TME-Kontrol/1.0" })
            : _mux.SendControlAsync(new { type = "hello", name = displayName, app = "TME-Kontrol/1.0", codecs });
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
    public ValueTask SetQuality(int jpeg, int maxFps, double scale, int? maxKbps = null) => maxKbps is null
        ? _mux.SendControlAsync(new { type = "quality", jpeg, maxFps, scale })
        : _mux.SendControlAsync(new { type = "quality", jpeg, maxFps, scale, maxKbps });
    /// <summary>Çözücü değişti/başarısız: host'tan bu listeye göre codec seçmesini iste.</summary>
    public ValueTask SetCodecs(IReadOnlyList<string> codecs) => _mux.SendControlAsync(new { type = "codec", codecs });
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

    private int _disposed;

    /// <summary>Oturumu kapatır (birden çok çağrı güvenli): bye, çevre birimleri (sanal COM uçları dahil), tüneller, kanal.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await _mux.SendControlAsync(new { type = "bye", reason = CloseReasons.User });
            // Kuyruktaki bye kanala yazılmadan soket kapanmasın.
            await _mux.FlushAsync(Mux.CloseFlushTimeout).ConfigureAwait(false);
        }
        catch { }
        try { await Peripherals.DisposeAsync().ConfigureAwait(false); } catch { }
        await Tunnels.DisposeAsync().ConfigureAwait(false);
        await _mux.DisposeAsync().ConfigureAwait(false);
    }
}
