using System.Buffers.Binary;
using System.Text.Json;
using Tme.Core.Codecs;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Sessions;
using Xunit.Abstractions;

namespace Tme.Core.Tests.Net;

/// <summary>Uçtan uca: controller hello'da h264 bildirir → host DXGI + MF H.264 yollar; imleç ayrı mesajla gelir.</summary>
[Collection("Ekran")] // aynı monitörde eşzamanlı Desktop Duplication alınamaz
public class H264SessionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Controller_With_H264_Receives_Idr_Video_And_Cursor_Messages()
    {
        var settings = new HostSettings { Enabled = true, Port = 0, RequireConsent = true, UseRelay = false };
        await using var hostSvc = new HostService(settings);
        hostSvc.Start();
        int port = GetListenerPort(hostSvc);
        hostSvc.IncomingRequestRaised += req => hostSvc.RespondToRequest(req.RequestId, accept: true, Perms.All);

        var raw = await DirectConnector.ConnectAsync($"127.0.0.1:{port}");
        await using var channel = await SecureChannel.ConnectAsClientAsync(raw, hostSvc.TempPassword, null, default)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await using var controller = new ControllerSession(channel, "direct");

        var videoInfo = new TaskCompletionSource<JsonElement>();
        var cursor = new TaskCompletionSource<JsonElement>();
        var stats = new TaskCompletionSource<JsonElement>();
        var firstFrame = new TaskCompletionSource<byte[]>();
        var frameCount = 0;
        bool tilesSeen = false;
        controller.ControlReceived += el =>
        {
            switch (el.GetProperty("type").GetString())
            {
                case "video": if (el.GetProperty("codec").GetString() == "h264") videoInfo.TrySetResult(el); break;
                case "cursor": cursor.TrySetResult(el); break;
                case "vstats": stats.TrySetResult(el); break;
            }
        };
        controller.VideoReceived += (type, payload) =>
        {
            if (type == MsgType.VideoFrame) tilesSeen = true;
            if (type != MsgType.VideoH264) return;
            var p = payload.ToArray();
            Interlocked.Increment(ref frameCount);
            firstFrame.TrySetResult(p);
            _ = controller.SendAck(BinaryPrimitives.ReadUInt32LittleEndian(p));
        };
        controller.Start("H264-Test", ControllerSession.DefaultCodecs);

        var info = await videoInfo.Task.WaitAsync(TimeSpan.FromSeconds(10));
        output.WriteLine("video: " + info.GetRawText());
        // Kilitli/güvenli masaüstünde DXGI kurulamaz → GDI; her iki yolda da zorunlu IDR gelmeli.
        Assert.Contains(info.GetProperty("capture").GetString(), new[] { "dxgi", "gdi" });

        var frame = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True((frame[8] & (byte)FrameFlags.Keyframe) != 0, "ilk H.264 karesi IDR değil");
        Assert.True((frame[8] & (byte)FrameFlags.LastPart) != 0);
        var data = frame[H264Packetizer.HeaderSize..];
        Assert.True(AnnexB.HasNal(data, AnnexB.NalSps) && AnnexB.HasNal(data, AnnexB.NalIdr));
        Assert.Equal(info.GetProperty("w").GetInt32(), BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)));
        Assert.False(tilesSeen, "H.264 pazarlığına rağmen JPEG karo geldi");

        var cur = await cursor.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(cur.TryGetProperty("x", out _) && cur.TryGetProperty("v", out _));
        var vs = await stats.Task.WaitAsync(TimeSpan.FromSeconds(5));
        output.WriteLine("vstats: " + vs.GetRawText());

        // İstek üzerine IDR
        int before = frameCount;
        var keyAgain = new TaskCompletionSource();
        controller.VideoReceived += (type, payload) =>
        {
            if (type == MsgType.VideoH264 && (payload.Span[8] & (byte)FrameFlags.Keyframe) != 0) keyAgain.TrySetResult();
        };
        await controller.RequestKeyframe();
        await keyAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Controller JPEG'e düşerse host JPEG karoya geçer
        var tiles = new TaskCompletionSource();
        controller.VideoReceived += (type, _) => { if (type == MsgType.VideoFrame) tiles.TrySetResult(); };
        controller.VideoFrameReceived += p => _ = controller.SendAck(BinaryPrimitives.ReadUInt32LittleEndian(p.Span));
        await controller.SetCodecs(["jpeg"]);
        await tiles.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static int GetListenerPort(HostService svc)
    {
        var listener = typeof(HostService).GetField("_listener",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(svc)!;
        return (int)listener.GetType().GetProperty("Port")!.GetValue(listener)!;
    }
}
