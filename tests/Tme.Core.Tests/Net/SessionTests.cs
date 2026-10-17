using System.Buffers.Binary;
using System.Text.Json;
using Tme.Core.Net;
using Tme.Core.Protocol;
using Tme.Core.Sessions;

namespace Tme.Core.Tests.Net;

[Collection("Ekran")] // aynı monitörde eşzamanlı Desktop Duplication alınamaz
public class SessionTests
{
    [Fact]
    public async Task FullStack_Connect_Welcome_Video_Input()
    {
        var settings = new HostSettings { Enabled = true, Port = 0, RequireConsent = true, UseRelay = false };
        await using var hostSvc = new HostService(settings);

        // Port 0 ile dinleyiciyi başlat ve gerçek portu al
        hostSvc.Start();
        int port = GetListenerPort(hostSvc);
        Assert.True(port > 0);

        // Onay: gelen isteği otomatik kabul et (görünür onay akışını simüle eder)
        string? seenRequestVia = null;
        hostSvc.IncomingRequestRaised += req =>
        {
            seenRequestVia = req.Via;
            hostSvc.RespondToRequest(req.RequestId, accept: true, Perms.All);
        };

        HostSession? hostSession = null;
        var hostSessionTcs = new TaskCompletionSource<HostSession>();
        hostSvc.SessionStarted += s => hostSessionTcs.TrySetResult(s);

        // Controller: doğrudan bağlan
        var raw = await DirectConnector.ConnectAsync($"127.0.0.1:{port}");
        await using var channel = await SecureChannel.ConnectAsClientAsync(raw, hostSvc.TempPassword, null, default)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await using var controller = new ControllerSession(channel, "direct");

        var welcomeTcs = new TaskCompletionSource<JsonElement>();
        var frameTcs = new TaskCompletionSource<byte[]>();
        controller.ControlReceived += el =>
        {
            if (el.TryGetProperty("type", out var t) && t.GetString() == "welcome") welcomeTcs.TrySetResult(el);
        };
        controller.VideoFrameReceived += payload =>
        {
            frameTcs.TrySetResult(payload.ToArray());
        };
        controller.Start("Test-Controller");

        hostSession = await hostSessionTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("direct", seenRequestVia);

        // Welcome geldi mi?
        var welcome = await welcomeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Environment.MachineName, welcome.GetProperty("name").GetString());
        Assert.True(welcome.GetProperty("monitors").GetArrayLength() >= 1);

        // İlk video karesi (keyframe) geldi mi?
        var frame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(frame.Length > 11);
        uint frameNo = BinaryPrimitives.ReadUInt32LittleEndian(frame);
        Assert.True(frameNo >= 1);
        await controller.SendAck(frameNo);

        // Girdi gönder (hata fırlatmamalı; gerçek fare hareketi olabilir ama ekranı bozmaz)
        await controller.SendMouseMove(100, 100);
        await controller.RequestKeyframe();

        // RTT ölçümü için biraz bekle
        await Task.Delay(300);
    }

    [Fact]
    public async Task Rejected_Request_Fails_Client()
    {
        var settings = new HostSettings { Enabled = true, Port = 0, RequireConsent = true, UseRelay = false };
        await using var hostSvc = new HostService(settings);
        hostSvc.Start();
        int port = GetListenerPort(hostSvc);
        hostSvc.IncomingRequestRaised += req => hostSvc.RespondToRequest(req.RequestId, accept: false, Perms.ViewOnly);

        var raw = await DirectConnector.ConnectAsync($"127.0.0.1:{port}");
        var ex = await Assert.ThrowsAsync<AuthenticationFailedException>(
            () => SecureChannel.ConnectAsClientAsync(raw, hostSvc.TempPassword, null, default));
        Assert.Equal(AuthFailReason.Rejected, ex.Reason);
    }

    private static int GetListenerPort(HostService svc)
    {
        var listener = typeof(HostService).GetField("_listener",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(svc)!;
        return (int)listener.GetType().GetProperty("Port")!.GetValue(listener)!;
    }
}
