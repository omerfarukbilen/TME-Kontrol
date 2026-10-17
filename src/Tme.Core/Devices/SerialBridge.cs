using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Tme.Core.Devices;

/// <summary>Seri hat ayarları (SetCommState karşılığı).</summary>
public sealed record SerialConfig
{
    [JsonPropertyName("baud")] public int Baud { get; init; } = 9600;
    [JsonPropertyName("dataBits")] public int DataBits { get; init; } = 8;
    /// <summary>None | Odd | Even | Mark | Space</summary>
    [JsonPropertyName("parity")] public string Parity { get; init; } = "None";
    /// <summary>One | OnePointFive | Two</summary>
    [JsonPropertyName("stopBits")] public string StopBits { get; init; } = "One";
    /// <summary>None | XOnXOff | RequestToSend | RequestToSendXOnXOff</summary>
    [JsonPropertyName("handshake")] public string Handshake { get; init; } = "None";

    public override string ToString() => $"{Baud} {DataBits}{(Parity.Length > 0 ? Parity[0] : 'N')}{StopBits}";
}

/// <summary>
/// Modem hatları. Çıkışlar (uygulama → cihaz): Rts, Dtr, Break. Girişler (cihaz → uygulama): Cts, Dsr, Ri, Dcd.
/// </summary>
[Flags]
public enum SerialLines : byte
{
    None = 0,
    Rts = 0x01, Dtr = 0x02, Break = 0x04,
    Cts = 0x10, Dsr = 0x20, Ri = 0x40, Dcd = 0x80,
    Outputs = Rts | Dtr | Break,
    Inputs = Cts | Dsr | Ri | Dcd,
}

/// <summary>
/// Köprünün bir ucu: host'ta gerçek COM portu, controller'da sanal COM çiftinin bizdeki ucu (testte sahte uç).
/// Simetrik sözleşme: uç kendi tarafında olan değişiklikleri olayla bildirir, karşı taraftan gelenleri Apply ile uygular.
/// </summary>
public interface ISerialEndpoint : IAsyncDisposable
{
    /// <summary>Uçtan veri okur (0 = uç kapandı).</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    /// <summary>Controller ucu: yerel uygulama baud/parite/stop ayarını değiştirdi.</summary>
    event Action<SerialConfig>? ConfigChanged;
    /// <summary>Controller ucu: uygulamanın çıkış hatları (RTS/DTR/BREAK); host ucu: cihazın giriş hatları (CTS/DSR/RI/DCD).</summary>
    event Action<SerialLines>? LinesChanged;

    /// <summary>Host ucu: ayarı gerçek porta uygular. Controller ucunda yok sayılır.</summary>
    void ApplyConfig(SerialConfig config);
    /// <summary>Host ucu: RTS/DTR/BREAK uygular; controller ucu: CTS/DSR'yi uygulamaya yansıtır.</summary>
    void ApplyLines(SerialLines lines);
}

/// <summary>
/// "serial-bridge" stream'inin içindeki bant içi çerçeveleme: <c>type:u8 · len:u16 · payload</c>.
/// Ayar/hat mesajları veriyle aynı sırada gider (baud değişikliği önceki/sonraki baytlarla karışmaz).
/// </summary>
public static class SerialFrame
{
    public const byte Data = 0x01, Config = 0x02, Lines = 0x03, Error = 0x04;
    public const int MaxPayload = 16 * 1024;

    public static byte[] Encode(byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(payload));
        var buf = new byte[3 + payload.Length];
        buf[0] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1), (ushort)payload.Length);
        payload.CopyTo(buf.AsSpan(3));
        return buf;
    }

    public static byte[] EncodeConfig(SerialConfig c) => Encode(Config, JsonSerializer.SerializeToUtf8Bytes(c));
    public static byte[] EncodeLines(SerialLines l) => Encode(Lines, [(byte)l]);
    public static byte[] EncodeError(string message) => Encode(Error, System.Text.Encoding.UTF8.GetBytes(message));
    public static SerialConfig DecodeConfig(ReadOnlySpan<byte> p) => JsonSerializer.Deserialize<SerialConfig>(p) ?? new SerialConfig();

    /// <summary>Bir çerçeve okur; akış bittiyse null.</summary>
    public static async Task<(byte Type, byte[] Payload)?> ReadAsync(Stream s, CancellationToken ct)
    {
        var hdr = new byte[3];
        if (!await ReadExactAsync(s, hdr, ct).ConfigureAwait(false)) return null;
        int len = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(1));
        var payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(s, payload, ct).ConfigureAwait(false))
            throw new EndOfStreamException("Seri çerçeve yarıda kesildi.");
        return (hdr[0], payload);
    }

    internal static async Task<bool> ReadExactAsync(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = await s.ReadAsync(buf[off..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (off == 0) return false;
                throw new EndOfStreamException();
            }
            off += n;
        }
        return true;
    }
}

/// <summary>Bir bağlantı stream'i ile bir seri uç arasında çift yönlü köprü (host ve controller ortak).</summary>
public static class SerialBridge
{
    /// <param name="link">Mux stream'i (ya da DuplexPipe ucu).</param>
    /// <param name="endpoint">Yerel uç.</param>
    /// <param name="initial">Bağlanırken karşıya gönderilecek ilk ayar (controller) — host için null.</param>
    /// <param name="onRemoteError">Karşıdan gelen Error çerçevesi.</param>
    /// <param name="traceTag">İz kaydı etiketi (ör. "host COM5"); iz kapalıyken kullanılmaz.</param>
    public static async Task RunAsync(Stream link, ISerialEndpoint endpoint, SerialConfig? initial,
        Action<string>? onRemoteError, CancellationToken ct, string? traceTag = null)
    {
        string tag = traceTag ?? "köprü";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var outq = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256) { SingleReader = true });
        void Enqueue(byte[] f) => _ = outq.Writer.WriteAsync(f, cts.Token).AsTask().ContinueWith(_ => { }, TaskScheduler.Default);

        void OnConfig(SerialConfig c)
        {
            SerialTrace.Current?.Event(tag, $"→ karşıya config {SystemSerialPortEndpoint.Describe(c)}");
            Enqueue(SerialFrame.EncodeConfig(c));
        }
        void OnLines(SerialLines l)
        {
            SerialTrace.Current?.Event(tag, $"→ karşıya lines {l}");
            Enqueue(SerialFrame.EncodeLines(l));
        }
        endpoint.ConfigChanged += OnConfig;
        endpoint.LinesChanged += OnLines;
        SerialTrace.Current?.Event(tag, "köprü başladı" + (initial is null ? "" : $", ilk config {SystemSerialPortEndpoint.Describe(initial)}"));
        if (initial is not null) await outq.Writer.WriteAsync(SerialFrame.EncodeConfig(initial), cts.Token).ConfigureAwait(false);

        async Task Sender()
        {
            await foreach (var f in outq.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
            {
                await link.WriteAsync(f, cts.Token).ConfigureAwait(false);
                await link.FlushAsync(cts.Token).ConfigureAwait(false);
            }
        }

        async Task Up() // uç → bağlantı
        {
            var buf = new byte[4096];
            int n;
            while ((n = await endpoint.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                await outq.Writer.WriteAsync(SerialFrame.Encode(SerialFrame.Data, buf.AsSpan(0, n)), cts.Token).ConfigureAwait(false);
        }

        async Task Down() // bağlantı → uç
        {
            while (await SerialFrame.ReadAsync(link, cts.Token).ConfigureAwait(false) is { } f)
            {
                switch (f.Type)
                {
                    case SerialFrame.Data:
                        await endpoint.WriteAsync(f.Payload, cts.Token).ConfigureAwait(false);
                        break;
                    case SerialFrame.Config:
                        SerialConfig? cfg = null;
                        try
                        {
                            cfg = SerialFrame.DecodeConfig(f.Payload);
                            endpoint.ApplyConfig(cfg);
                            SerialTrace.Current?.Event(tag, $"← config {SystemSerialPortEndpoint.Describe(cfg)} uygulandı");
                        }
                        catch (Exception ex)
                        {
                            SerialTrace.Current?.Event(tag, $"← config {(cfg is null ? "?" : SystemSerialPortEndpoint.Describe(cfg))} UYGULANAMADI: {ex.Message}");
                            Enqueue(SerialFrame.EncodeError("Ayar uygulanamadı: " + ex.Message));
                        }
                        break;
                    case SerialFrame.Lines:
                        if (f.Payload.Length > 0)
                        {
                            var lines = (SerialLines)f.Payload[0];
                            try
                            {
                                endpoint.ApplyLines(lines);
                                SerialTrace.Current?.Event(tag, $"← lines {lines} uygulandı");
                            }
                            catch (Exception ex)
                            {
                                SerialTrace.Current?.Event(tag, $"← lines {lines} UYGULANAMADI: {ex.Message}");
                                Enqueue(SerialFrame.EncodeError("Hat uygulanamadı: " + ex.Message));
                            }
                        }
                        break;
                    case SerialFrame.Error:
                        var msg = System.Text.Encoding.UTF8.GetString(f.Payload);
                        SerialTrace.Current?.Event(tag, "← karşıdan hata: " + msg);
                        onRemoteError?.Invoke(msg);
                        break;
                }
            }
        }

        var tasks = new[] { Sender(), Up(), Down() };
        try
        {
            var first = await Task.WhenAny(tasks).ConfigureAwait(false);
            if (SerialTrace.Current is { } tr)
            {
                string which = first == tasks[0] ? "gönderici" : first == tasks[1] ? "uç→bağlantı" : "bağlantı→uç";
                if (first.Exception?.GetBaseException() is { } ex) tr.Error(tag, "köprü bitti (" + which + ")", ex);
                else tr.Event(tag, $"köprü bitti ({which}, {(first.IsCanceled ? "iptal" : "akış sonu")})");
            }
        }
        finally
        {
            cts.Cancel();
            endpoint.ConfigChanged -= OnConfig;
            endpoint.LinesChanged -= OnLines;
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
        }
    }
}
