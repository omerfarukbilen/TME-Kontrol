using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Tme.Core.Protocol;
using Tme.Core.Screen;
using Tme.Core.Sessions;
using Vortice.Direct3D11;
using Xunit.Abstractions;

namespace Tme.Core.Tests.Screen;

/// <summary>
/// Durağan ekran: sahte yakalayıcı hiç değişiklik bildirmez (DXGI'nin boş/kilitli ekrandaki "NoChange"i).
/// Yine de oturum başı, anahtar kare isteği, kalite/monitör değişiminde kare gelmeli; H.264'te seyrek canlılık karesi
/// ve vstats'ta idle bilgisi olmalı. Gerçek ekrana bağlı değildir.
/// </summary>
[Collection("Ekran")] // kodlayıcılar ve imleç izleyici paylaşılır; eşzamanlı ekran testleriyle karışmasın
public class StreamerIdleTests(ITestOutputHelper output)
{
    private static readonly MonitorInfo FakeMon = new(0, "FAKE", 0, 0, 640, 360, true);

    [Fact]
    public void H264_Idle_Screen_Gets_Forced_Keyframes_Heartbeat_And_Idle_Stats()
    {
        var sink = new RecordingSink();
        FakeGpuCapturer? cap = null;
        using var streamer = new ScreenStreamer(sink, m => cap = new FakeGpuCapturer(m), () => [FakeMon]);
        streamer.SetCodecs(["h264", "jpeg"]);
        streamer.Start();

        // Oturum başı: değişiklik hiç olmasa da IDR gelir.
        var first = sink.WaitFrame(MsgType.VideoH264, f => f.Key, 10_000);
        var info = sink.WaitControl("video", 1000);
        output.WriteLine("video: " + info.GetRawText());
        Assert.Equal("h264", info.GetProperty("codec").GetString());
        Assert.Equal("fake", info.GetProperty("capture").GetString());
        Assert.Equal(1, cap!.EnsureCalls);

        // İstek üzerine anahtar kare, kalite ve monitör değişimi: her biri yeni IDR.
        streamer.ForceKeyframe();
        sink.WaitFrame(MsgType.VideoH264, f => f.Key && f.Seq > first.Seq, 3000);
        var mark = sink.LastSeq;
        streamer.SetQuality(60, 30, 1.0, 4000);
        sink.WaitFrame(MsgType.VideoH264, f => f.Key && f.Seq > mark, 3000);
        mark = sink.LastSeq;
        streamer.SetMonitor(0);
        var lastKey = sink.WaitFrame(MsgType.VideoH264, f => f.Key && f.Seq > mark, 3000);

        // Durağan ekran: canlılık karesi (küçük P-kare) gelir ama akış durmaz da coşmaz.
        var sw = Stopwatch.StartNew();
        var hb = sink.WaitFrame(MsgType.VideoH264, f => !f.Key && f.Seq > lastKey.Seq, (int)ScreenStreamer.HeartbeatMs + 2000);
        output.WriteLine($"canlılık karesi {sw.ElapsedMilliseconds} ms sonra, {hb.Bytes} B (IDR {lastKey.Bytes} B)");
        Assert.True(hb.Bytes < Math.Max(2000, lastKey.Bytes / 4), "canlılık karesi büyük");
        int countAfterHb = sink.Frames(MsgType.VideoH264).Count(f => f.Seq > hb.Seq);
        Thread.Sleep(1000);
        Assert.True(sink.Frames(MsgType.VideoH264).Count(f => f.Seq > hb.Seq) - countAfterHb <= 1, "durağan ekranda kare akışı sürüyor");

        var idleStat = sink.WaitControl("vstats", 3000, e => e.GetProperty("idle").GetBoolean());
        output.WriteLine("vstats: " + idleStat.GetRawText());
        Assert.True(idleStat.GetProperty("idleMs").GetInt64() >= ScreenStreamer.IdleAfterMs);

        // Görüntü değişince kare gelir ve idle düşer.
        mark = sink.LastSeq;
        cap.PendingChange = true;
        sink.WaitFrame(MsgType.VideoH264, f => f.Seq > mark, 3000);
        sink.WaitControl("vstats", 3000, e => !e.GetProperty("idle").GetBoolean(), afterSeq: mark);
    }

    [Fact]
    public void Jpeg_Idle_Screen_Gets_Forced_Keyframes()
    {
        var sink = new RecordingSink();
        FakeGpuCapturer? cap = null;
        using var streamer = new ScreenStreamer(sink, m => cap = new FakeGpuCapturer(m), () => [FakeMon]);
        streamer.SetCodecs(["jpeg"]);
        streamer.Start();

        var first = sink.WaitFrame(MsgType.VideoFrame, f => f.Key && f.Last, 10_000);
        Assert.Equal(1, cap!.EnsureCalls);
        streamer.ForceKeyframe();
        var second = sink.WaitFrame(MsgType.VideoFrame, f => f.Key && f.Seq > first.Seq, 3000);

        // JPEG karoda canlılık karesi yok: durağan ekranda yeni kare gelmez, vstats idle der.
        Thread.Sleep(1500);
        Assert.DoesNotContain(sink.Frames(MsgType.VideoFrame), f => f.Seq > second.Seq);
        sink.WaitControl("vstats", 3000, e => e.GetProperty("idle").GetBoolean());
    }

    // ---- sahte yakalayıcı + kayıt hedefi ----

    internal sealed class FakeGpuCapturer : IGpuCapturer
    {
        private readonly byte[] _px;
        private readonly GCHandle _pin;
        private int _gen;

        public FakeGpuCapturer(MonitorInfo mon)
        {
            Monitor = mon;
            Width = mon.W;
            Height = mon.H;
            D3D = D3DDevice.Create(null);
            Texture = D3D.CreateBgraTexture(Width, Height);
            _px = new byte[Width * Height * 4];
            _pin = GCHandle.Alloc(_px, GCHandleType.Pinned);
        }

        public MonitorInfo Monitor { get; }
        public D3DDevice D3D { get; }
        public ID3D11Texture2D Texture { get; }
        public int Width { get; }
        public int Height { get; }
        public bool HasFrame { get; private set; }
        public string Kind => "fake";
        public int EnsureCalls;
        /// <summary>Bir sonraki Acquire yeni kare versin.</summary>
        public volatile bool PendingChange;

        public DxgiAcquire Acquire(int timeoutMs)
        {
            if (PendingChange)
            {
                PendingChange = false;
                Fill();
                return DxgiAcquire.NewFrame;
            }
            Thread.Sleep(Math.Min(timeoutMs, 5)); // DXGI zaman aşımı gibi
            return DxgiAcquire.NoChange;
        }

        public void EnsureFrame()
        {
            if (HasFrame) return;
            EnsureCalls++;
            Fill();
        }

        public CaptureFrame MapToCpu() => new(_pin.AddrOfPinnedObject(), Width, Height, Width * 4);

        private void Fill()
        {
            int t = ++_gen;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    int o = (y * Width + x) * 4;
                    _px[o] = (byte)(x + t * 40); _px[o + 1] = (byte)(y * 2); _px[o + 2] = (byte)((x ^ y) + t * 13); _px[o + 3] = 255;
                }
            D3D.Context.UpdateSubresource(Texture, 0, null, _pin.AddrOfPinnedObject(), (uint)(Width * 4), 0);
            HasFrame = true;
        }

        public void Dispose()
        {
            Texture.Dispose();
            D3D.Dispose();
            _pin.Free();
        }
    }

    internal sealed record Rec(long Seq, MsgType Type, bool Key, bool Last, int Bytes, JsonElement? Control);

    internal sealed class RecordingSink : ScreenStreamer.IVideoSink
    {
        private readonly ConcurrentQueue<Rec> _all = new();
        private long _seq;
        public long LastSeq => Interlocked.Read(ref _seq);
        public long PendingNormalBytes => 0;

        public ValueTask SendAsync(MsgType type, uint channel, ReadOnlyMemory<byte> payload, Priority prio)
        {
            var s = payload.Span;
            _all.Enqueue(new Rec(Interlocked.Increment(ref _seq), type,
                (s[8] & (byte)FrameFlags.Keyframe) != 0, (s[8] & (byte)FrameFlags.LastPart) != 0, payload.Length, null));
            return ValueTask.CompletedTask;
        }

        public ValueTask SendControlAsync(object message)
        {
            var el = JsonSerializer.SerializeToElement(message);
            _all.Enqueue(new Rec(Interlocked.Increment(ref _seq), MsgType.Control, false, false, 0, el));
            return ValueTask.CompletedTask;
        }

        public IEnumerable<Rec> Frames(MsgType type) => _all.Where(r => r.Type == type);

        public Rec WaitFrame(MsgType type, Func<Rec, bool> pred, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                var r = _all.FirstOrDefault(x => x.Type == type && pred(x));
                if (r is not null) return r;
                Thread.Sleep(10);
            }
            throw new TimeoutException($"{type} karesi {timeoutMs} ms içinde gelmedi");
        }

        public JsonElement WaitControl(string type, int timeoutMs, Func<JsonElement, bool>? pred = null, long afterSeq = 0)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                var r = _all.FirstOrDefault(x => x.Control is JsonElement e && x.Seq > afterSeq
                    && e.GetProperty("type").GetString() == type && (pred is null || pred(e)));
                if (r is not null) return r.Control!.Value;
                Thread.Sleep(10);
            }
            throw new TimeoutException($"'{type}' kontrol mesajı {timeoutMs} ms içinde gelmedi");
        }
    }
}
