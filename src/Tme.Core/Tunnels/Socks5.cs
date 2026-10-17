using System.Buffers.Binary;
using System.Net;
using Tme.Core.Net;
using Tme.Core.Protocol;

namespace Tme.Core.Tunnels;

/// <summary>Yerel SOCKS5 CONNECT anlaşmasını yürütür ve hedef StreamTarget'ı döndürür.</summary>
internal static class Socks5
{
    public static async Task<StreamTarget?> NegotiateAsync(Stream s, CancellationToken ct)
    {
        // Selamlama: VER, NMETHODS, METHODS...
        var head = await s.ReadExactlyAsync(2, ct).ConfigureAwait(false);
        if (head[0] != 0x05) return null;
        int nMethods = head[1];
        await s.ReadExactlyAsync(nMethods, ct).ConfigureAwait(false);
        // Kimlik doğrulama yok (0x00)
        await s.WriteAsync(new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);

        // İstek: VER, CMD, RSV, ATYP, ADDR, PORT
        var req = await s.ReadExactlyAsync(4, ct).ConfigureAwait(false);
        if (req[0] != 0x05) return null;
        byte cmd = req[1], atyp = req[3];
        if (cmd != 0x01) { await Reply(s, 0x07, ct).ConfigureAwait(false); return null; } // sadece CONNECT

        string host;
        switch (atyp)
        {
            case 0x01: // IPv4
                var v4 = await s.ReadExactlyAsync(4, ct).ConfigureAwait(false);
                host = new IPAddress(v4).ToString();
                break;
            case 0x03: // domain
                var lenB = await s.ReadExactlyAsync(1, ct).ConfigureAwait(false);
                var dom = await s.ReadExactlyAsync(lenB[0], ct).ConfigureAwait(false);
                host = System.Text.Encoding.ASCII.GetString(dom);
                break;
            case 0x04: // IPv6
                var v6 = await s.ReadExactlyAsync(16, ct).ConfigureAwait(false);
                host = new IPAddress(v6).ToString();
                break;
            default:
                await Reply(s, 0x08, ct).ConfigureAwait(false);
                return null;
        }
        var portB = await s.ReadExactlyAsync(2, ct).ConfigureAwait(false);
        int port = BinaryPrimitives.ReadUInt16BigEndian(portB);

        await Reply(s, 0x00, ct).ConfigureAwait(false);
        return StreamTarget.Tcp(host, port);
    }

    private static async Task Reply(Stream s, byte code, CancellationToken ct)
    {
        // VER, REP, RSV, ATYP=IPv4, BND.ADDR(0.0.0.0), BND.PORT(0)
        var reply = new byte[] { 0x05, code, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
        await s.WriteAsync(reply, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }
}
