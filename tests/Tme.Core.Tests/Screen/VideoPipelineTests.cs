using System.Buffers.Binary;
using Tme.Core.Codecs;
using Tme.Core.Protocol;
using Tme.Core.Sessions;

namespace Tme.Core.Tests.Screen;

public class VideoPipelineTests
{
    private static readonly byte[] Sps = [0, 0, 0, 1, 0x67, 0x4D, 0x00, 0x28, 0xAA];
    private static readonly byte[] Pps = [0, 0, 0, 1, 0x68, 0xEE, 0x3C, 0x80];
    private static readonly byte[] Idr = [0, 0, 1, 0x65, 0x88, 0x84, 0x00];
    private static readonly byte[] PSlice = [0, 0, 0, 1, 0x41, 0x9A, 0x02];

    [Fact]
    public void AnnexB_Splits_Both_StartCode_Lengths()
    {
        byte[] stream = [.. Sps, .. Pps, .. Idr];
        var nals = AnnexB.Split(stream);
        Assert.Equal([AnnexB.NalSps, AnnexB.NalPps, AnnexB.NalIdr], nals.Select(n => n.Type));
        Assert.Equal(stream.Length, nals.Sum(n => n.Length));
        Assert.True(AnnexB.IsIdr(stream));
        Assert.False(AnnexB.IsIdr(PSlice));
        Assert.Equal([.. Sps, .. Pps], AnnexB.ExtractParameterSets(stream));
        Assert.Null(AnnexB.ExtractParameterSets(PSlice));
    }

    [Fact]
    public void AnnexB_Strips_Filler_Nals()
    {
        byte[] filler = [0, 0, 0, 1, 0x0C, 0xFF, 0xFF, 0xFF, 0x80];
        Assert.Equal([.. PSlice], AnnexB.StripFiller([.. PSlice, .. filler]));
        Assert.Equal([.. Sps, .. Idr], AnnexB.StripFiller([.. Sps, .. filler, .. Idr]));
        byte[] clean = [.. Sps, .. Pps, .. Idr];
        Assert.Same(clean, AnnexB.StripFiller(clean));
    }

    [Fact]
    public void AnnexB_Normalizes_LengthPrefixed_SequenceHeader()
    {
        // 2 bayt uzunluk önekli SPS + PPS → Annex B
        byte[] blob = [0, 5, 0x67, 0x4D, 0x00, 0x28, 0xAA, 0, 4, 0x68, 0xEE, 0x3C, 0x80];
        var annexB = AnnexB.NormalizeSequenceHeader(blob)!;
        Assert.Equal([.. Sps, .. Pps], annexB);
        // Zaten Annex B ise aynen
        Assert.Equal([.. Sps, .. Pps], AnnexB.NormalizeSequenceHeader([.. Sps, .. Pps]));
    }

    [Fact]
    public void Packetizer_Splits_Large_Frame_With_Same_FrameNo()
    {
        var data = new byte[2500];
        new Random(1).NextBytes(data);
        var parts = H264Packetizer.Build(42, 1920, 1080, keyframe: true, data, maxChunk: 1000);
        Assert.Equal(3, parts.Count);
        var joined = new List<byte>();
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            Assert.Equal(42u, BinaryPrimitives.ReadUInt32LittleEndian(p));
            Assert.Equal(1920, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)));
            Assert.Equal(1080, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6)));
            Assert.True((p[8] & (byte)FrameFlags.Keyframe) != 0);
            Assert.Equal(i == parts.Count - 1, (p[8] & (byte)FrameFlags.LastPart) != 0);
            joined.AddRange(p.Skip(H264Packetizer.HeaderSize));
        }
        Assert.Equal(data, joined);

        var single = H264Packetizer.Build(1, 640, 360, keyframe: false, PSlice);
        Assert.Single(single);
        Assert.Equal((byte)FrameFlags.LastPart, single[0][8]);
    }

    [Fact]
    public void RateController_Backs_Off_Under_Congestion_And_Recovers()
    {
        var rc = new RateController();
        rc.Configure(maxKbps: 20000, maxFps: 60, maxScale: 1.0);
        rc.Reset();
        long t = 0;
        uint f = 0;
        // Sağlıklı yol: RTT 20 ms sabit → bit hızı sınıra doğru yükselir
        for (int i = 0; i < 200; i++)
        {
            t += 16; rc.OnSent(++f, 20_000, t); rc.OnAck(f, t + 20);
            rc.Evaluate(t, 0);
        }
        int healthy = rc.TargetKbps;
        Assert.True(healthy > 6000, $"yükselmedi: {healthy}");
        Assert.Equal(60, rc.TargetFps);

        // Tıkanıklık: RTT 300 ms → önce bit hızı düşer (karar 500 ms'de bir)
        for (int i = 0; i < 200; i++)
        {
            t += 50; rc.OnSent(++f, 20_000, t); rc.OnAck(f, t + 300);
            rc.Evaluate(t, 0);
        }
        Assert.True(rc.TargetKbps < healthy);
        Assert.Equal(RateController.MinKbps, rc.TargetKbps);
        // Bit hızı tabandayken tıkanıklık sürerse FPS, sonra ölçek düşer
        bool scaleChanged = false;
        for (int i = 0; i < 400; i++)
        {
            t += 50; rc.OnSent(++f, 20_000, t); rc.OnAck(f, t + 300);
            scaleChanged |= rc.Evaluate(t, 0);
        }
        Assert.Equal(RateController.MinFps, rc.TargetFps);
        Assert.True(scaleChanged);
        Assert.Equal(RateController.MinScale, rc.Scale);
    }

    [Fact]
    public void RateController_Queue_Backlog_Counts_As_Congestion()
    {
        var rc = new RateController();
        rc.Configure(10000, 60, 1.0);
        rc.Reset();
        int start = rc.TargetKbps;
        rc.Evaluate(1000, queuedBytes: 4 * 1024 * 1024);
        Assert.True(rc.TargetKbps < start);
    }

    [Fact]
    public void RateController_InFlight_Expires_Unacked_Frames()
    {
        var rc = new RateController();
        rc.OnSent(1, 100, 0);
        rc.OnSent(2, 100, 10);
        Assert.Equal(2, rc.InFlight(20));
        rc.OnAck(1, 30);
        Assert.Equal(1, rc.InFlight(40));
        // Görüntüleyici bağlı değilse onay gelmez → 1 sn sonra kayıp sayılır (akış kilitlenmez)
        Assert.Equal(0, rc.InFlight(2000));
    }

    [Fact]
    public void RateController_Respects_User_Caps()
    {
        var rc = new RateController();
        rc.Configure(maxKbps: 3000, maxFps: 30, maxScale: 0.75);
        rc.Reset();
        Assert.True(rc.TargetKbps <= 3000);
        Assert.True(rc.TargetFps <= 30);
        Assert.True(rc.Scale <= 0.75);
        long t = 0; uint f = 0;
        for (int i = 0; i < 300; i++) { t += 33; rc.OnSent(++f, 1000, t); rc.OnAck(f, t + 10); rc.Evaluate(t, 0); }
        Assert.Equal(3000, rc.TargetKbps);
        Assert.Equal(30, rc.TargetFps);
        Assert.Equal(0.75, rc.Scale);
    }
}
