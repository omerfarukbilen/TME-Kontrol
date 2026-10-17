using Tme.Core.Net;

namespace Tme.Core.Tests.Net;

public class WsSchemeTests
{
    [Fact]
    public async Task Plain_Ws_To_Remote_Host_Is_Rejected()
    {
        await Assert.ThrowsAsync<FormatException>(() => WsConnector.ConnectAsync("ws://example.com/x"));
    }

    [Fact]
    public async Task Plain_Ws_To_Loopback_Passes_Scheme_Check()
    {
        // Kapalı port: şema kuralı geçer, bağlantı hatası IOException olur.
        await Assert.ThrowsAsync<IOException>(() => WsConnector.ConnectAsync("ws://127.0.0.1:1/x"));
    }

    [Fact]
    public async Task Wss_To_Remote_Host_Passes_Scheme_Check()
    {
        // Ağ erişimi olmayabilir; şema hatası (FormatException) fırlatmamalı.
        var ex = await Record.ExceptionAsync(() => WsConnector.ConnectAsync("wss://example.com/x", new CancellationTokenSource(TimeSpan.FromSeconds(1)).Token));
        Assert.False(ex is FormatException, $"Şema hatası beklenmiyordu: {ex}");
    }
}
