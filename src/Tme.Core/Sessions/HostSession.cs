using System.Text.Json;
using Tme.Core.Devices;
using Tme.Core.Ether;
using Tme.Core.Input;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Screen;

namespace Tme.Core.Sessions;

/// <summary>Kabul edilmiş bir controller için host tarafı oturum. Ekran yayını, girdi, tünel ve kontrol.</summary>
public sealed class HostSession : IAsyncDisposable
{
    private readonly Mux _mux;
    private readonly Perms _perms;
    private readonly ScreenStreamer _streamer;
    private readonly InputInjector _input;
    private readonly HostPeripherals _periph;
    private int _monitorIndex;

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string RemoteAddress { get; }
    public string RemoteName { get; private set; } = "";
    public Perms Perms => _perms;
    public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;
    public event Action<HostSession, string>? Closed;
    /// <summary>Aktif Ethernet köprüsü / uzaktan kullanılan cihaz değişti (host ekranı göstergesi).</summary>
    public event Action<HostSession>? PeripheralsChanged;

    /// <summary>Şu an köprülenen NIC'ler (gösterge).</summary>
    public IReadOnlyList<ActiveEtherBridge> ActiveEther => _periph.ActiveEther;
    /// <summary>Şu an uzaktan kullanılan seri/USB cihazlar (gösterge).</summary>
    public IReadOnlyList<ActiveDevice> ActiveDevices => _periph.ActiveDevices;

    public HostSession(SecureChannel channel, Perms perms, string remoteAddress)
    {
        _mux = new Mux(channel, isHost: true);
        _perms = perms;
        _remoteAddress = remoteAddress;
        RemoteAddress = remoteAddress;
        _streamer = new ScreenStreamer(_mux);
        var monitors = MonitorEnumerator.GetMonitors();
        _monitorIndex = monitors.FindIndex(m => m.Primary);
        _input = new InputInjector(monitors.ElementAtOrDefault(Math.Max(0, _monitorIndex)) ?? monitors[0]);
        // İzinler kullanıcının onayladığı (sabit) _perms'ten; Npcap yalnız ether izni varsa ve istendiğinde kullanılır.
        _periph = new HostPeripherals(_mux, _mux, _perms, new NpcapNics());
        _periph.ActiveChanged += () => PeripheralsChanged?.Invoke(this);
    }

    private readonly string _remoteAddress;

    public void Start()
    {
        _mux.ControlReceived += OnControl;
        _mux.MessageReceived += OnMessage;
        _mux.Closed += ex => Closed?.Invoke(this, ex?.Message ?? "kapandı");
        _periph.Start();
        _streamer.MonitorsChanged += OnMonitorsChanged;
        _mux.Start();
        _streamer.SetEnabled(_perms.View);
        _streamer.Start();
        _ = SendWelcome();
    }

    private async Task SendWelcome()
    {
        var monitors = MonitorEnumerator.GetMonitors();
        await _mux.SendControlAsync(new
        {
            type = "welcome",
            name = Environment.MachineName,
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            permissions = _perms,
            monitors,
            monitorIndex = _monitorIndex,
        }).ConfigureAwait(false);
    }

    private void OnMonitorsChanged(IReadOnlyList<MonitorInfo> monitors)
        => _ = _mux.SendControlAsync(new { type = "monitors", monitors });

    private void OnControl(JsonElement msg)
    {
        if (!msg.TryGetProperty("type", out var t)) return;
        switch (t.GetString())
        {
            case "hello":
                RemoteName = msg.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                // codec pazarlığı: liste yoksa v1 controller → yalnız JPEG karo
                _streamer.SetCodecs(ReadCodecs(msg) ?? ["jpeg"]);
                break;
            case "codec":
                if (ReadCodecs(msg) is { } codecs) _streamer.SetCodecs(codecs);
                break;
            case "selectMonitor":
                if (_perms.View && msg.TryGetProperty("index", out var i))
                {
                    _monitorIndex = i.GetInt32();
                    _streamer.SetMonitor(_monitorIndex);
                    var mons = MonitorEnumerator.GetMonitors();
                    if (_monitorIndex >= 0 && _monitorIndex < mons.Count) _input.SetMonitor(mons[_monitorIndex]);
                }
                break;
            case "quality":
                _streamer.SetQuality(
                    msg.TryGetProperty("jpeg", out var q) ? q.GetInt32() : 70,
                    msg.TryGetProperty("maxFps", out var f) ? f.GetInt32() : 30,
                    msg.TryGetProperty("scale", out var s) ? s.GetDouble() : 1.0,
                    msg.TryGetProperty("maxKbps", out var kb) && kb.ValueKind == JsonValueKind.Number ? kb.GetInt32() : null);
                break;
            case "keyframe":
                _streamer.ForceKeyframe();
                break;
            case "inventory":
                _ = SendInventory();
                break;
            case "clipboard":
                // v1: panoyu yalnızca ileten taraf; host panoya yazma isteğe bağlı
                break;
            case "bye":
                Closed?.Invoke(this, "karşı taraf ayrıldı");
                break;
        }
    }

    private static string[]? ReadCodecs(JsonElement msg)
    {
        if (!msg.TryGetProperty("codecs", out var c) || c.ValueKind != JsonValueKind.Array) return null;
        var list = c.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray();
        return list.Length > 0 ? list : null;
    }

    private async Task SendInventory()
    {
        var data = await InventoryCollector.CollectAsync().ConfigureAwait(false);
        await _mux.SendControlAsync(new { type = "inventory", data }).ConfigureAwait(false);
    }

    private void OnMessage(MsgType type, ReadOnlyMemory<byte> payload)
    {
        if (type == MsgType.Input)
        {
            if (!_perms.Input) return;
            try { _input.Apply(payload.Span); } catch { }
        }
        else if (type == MsgType.VideoAck)
        {
            uint frameNo = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.Span);
            _streamer.OnAck(frameNo);
        }
    }

    /// <summary>Karşı tarafa nedenli bye gönderip oturumu kapatır (reason: <see cref="CloseReasons"/> kodu).</summary>
    public async ValueTask CloseAsync(string reason)
    {
        try
        {
            await _mux.SendControlAsync(new { type = "bye", reason }).ConfigureAwait(false);
            // Mux gönderimi kuyruklu: kapatmadan önce bye dahil kuyruktakiler kanala yazılsın.
            await _mux.FlushAsync(Mux.CloseFlushTimeout).ConfigureAwait(false);
        }
        catch { }
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _periph.DisposeAsync().ConfigureAwait(false); } catch { }
        _streamer.Dispose();
        await _mux.DisposeAsync().ConfigureAwait(false);
    }
}
