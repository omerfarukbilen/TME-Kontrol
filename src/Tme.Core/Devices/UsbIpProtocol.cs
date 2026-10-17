using System.Buffers.Binary;
using System.Text;

namespace Tme.Core.Devices;

/// <summary>USB/IP sabitleri (Linux Documentation/usb/usbip_protocol.rst). Tüm alanlar big-endian.</summary>
public static class UsbIp
{
    public const ushort Version = 0x0111;
    public const ushort OpReqDevlist = 0x8005, OpRepDevlist = 0x0005, OpReqImport = 0x8003, OpRepImport = 0x0003;
    public const uint CmdSubmit = 1, CmdUnlink = 2, RetSubmit = 3, RetUnlink = 4;
    public const uint DirOut = 0, DirIn = 1;
    public const int OpHeaderSize = 8, BusIdSize = 32, PathSize = 256, DeviceSize = 312, UrbHeaderSize = 48, IsoDescSize = 16;
    public const int DefaultTcpPort = 3240;
    /// <summary>Kötü niyetli uzunluklara karşı üst sınır.</summary>
    public const int MaxTransfer = 16 * 1024 * 1024;
}

public sealed record UsbIpInterface(byte Class, byte SubClass, byte Protocol);

public sealed record UsbIpDevice
{
    public string Path { get; init; } = "";
    public string BusId { get; init; } = "";
    public uint BusNum { get; init; }
    public uint DevNum { get; init; }
    public uint Speed { get; init; }
    public ushort IdVendor { get; init; }
    public ushort IdProduct { get; init; }
    public ushort BcdDevice { get; init; }
    public byte DeviceClass { get; init; }
    public byte DeviceSubClass { get; init; }
    public byte DeviceProtocol { get; init; }
    public byte ConfigurationValue { get; init; }
    public byte NumConfigurations { get; init; }
    public byte NumInterfaces { get; init; }
    public IReadOnlyList<UsbIpInterface> Interfaces { get; init; } = [];

    public bool Equals(UsbIpDevice? o) => o is not null && Path == o.Path && BusId == o.BusId && BusNum == o.BusNum
        && DevNum == o.DevNum && Speed == o.Speed && IdVendor == o.IdVendor && IdProduct == o.IdProduct && BcdDevice == o.BcdDevice
        && DeviceClass == o.DeviceClass && DeviceSubClass == o.DeviceSubClass && DeviceProtocol == o.DeviceProtocol
        && ConfigurationValue == o.ConfigurationValue && NumConfigurations == o.NumConfigurations && NumInterfaces == o.NumInterfaces
        && Interfaces.SequenceEqual(o.Interfaces);
    public override int GetHashCode() => HashCode.Combine(BusId, IdVendor, IdProduct);
}

/// <summary>URB mesajı (CMD_SUBMIT / RET_SUBMIT / CMD_UNLINK / RET_UNLINK). Kullanılmayan alanlar 0.</summary>
public sealed record UsbIpUrb
{
    public uint Command { get; init; }
    public uint SeqNum { get; init; }
    public uint DevId { get; init; }
    public uint Direction { get; init; }
    public uint Ep { get; init; }
    // CMD_SUBMIT
    public uint TransferFlags { get; init; }
    public int TransferBufferLength { get; init; }
    public int StartFrame { get; init; }
    public int NumberOfPackets { get; init; }
    public int Interval { get; init; }
    public byte[] Setup { get; init; } = new byte[8];
    // RET_SUBMIT / RET_UNLINK
    public int Status { get; init; }
    public int ActualLength { get; init; }
    public int ErrorCount { get; init; }
    // CMD_UNLINK
    public uint UnlinkSeqNum { get; init; }
    /// <summary>OUT için CMD_SUBMIT verisi, IN için RET_SUBMIT verisi.</summary>
    public byte[] Data { get; init; } = [];
    /// <summary>İzokron tanımlayıcılar (NumberOfPackets × 16 bayt, ham).</summary>
    public byte[] IsoDescriptors { get; init; } = [];

    internal int IsoCount => NumberOfPackets > 0 ? NumberOfPackets : 0; // 0 ve 0xFFFFFFFF: izokron değil
}

/// <summary>USB/IP mesaj kodlayıcı/çözücü.</summary>
public static class UsbIpCodec
{
    // ---- OP_* ----
    public static byte[] OpHeader(ushort code, uint status)
    {
        var b = new byte[UsbIp.OpHeaderSize];
        BinaryPrimitives.WriteUInt16BigEndian(b, UsbIp.Version);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), code);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), status);
        return b;
    }

    public static byte[] ReqDevlist() => OpHeader(UsbIp.OpReqDevlist, 0);

    public static byte[] ReqImport(string busId)
    {
        var b = new byte[UsbIp.OpHeaderSize + UsbIp.BusIdSize];
        OpHeader(UsbIp.OpReqImport, 0).CopyTo(b, 0);
        WriteFixedString(b.AsSpan(UsbIp.OpHeaderSize, UsbIp.BusIdSize), busId);
        return b;
    }

    public static byte[] RepImport(uint status, UsbIpDevice? dev)
    {
        var hdr = OpHeader(UsbIp.OpRepImport, status);
        if (status != 0 || dev is null) return hdr;
        var b = new byte[UsbIp.OpHeaderSize + UsbIp.DeviceSize];
        hdr.CopyTo(b, 0);
        WriteDevice(b.AsSpan(UsbIp.OpHeaderSize), dev);
        return b;
    }

    public static byte[] RepDevlist(IReadOnlyList<UsbIpDevice> devices)
    {
        int size = UsbIp.OpHeaderSize + 4 + devices.Sum(d => UsbIp.DeviceSize + 4 * d.Interfaces.Count);
        var b = new byte[size];
        OpHeader(UsbIp.OpRepDevlist, 0).CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)devices.Count);
        int off = 12;
        foreach (var d in devices)
        {
            WriteDevice(b.AsSpan(off), d);
            off += UsbIp.DeviceSize;
            foreach (var i in d.Interfaces)
            {
                b[off] = i.Class; b[off + 1] = i.SubClass; b[off + 2] = i.Protocol; b[off + 3] = 0;
                off += 4;
            }
        }
        return b;
    }

    private static void WriteDevice(Span<byte> s, UsbIpDevice d)
    {
        WriteFixedString(s[..UsbIp.PathSize], d.Path);
        WriteFixedString(s.Slice(256, UsbIp.BusIdSize), d.BusId);
        BinaryPrimitives.WriteUInt32BigEndian(s[288..], d.BusNum);
        BinaryPrimitives.WriteUInt32BigEndian(s[292..], d.DevNum);
        BinaryPrimitives.WriteUInt32BigEndian(s[296..], d.Speed);
        BinaryPrimitives.WriteUInt16BigEndian(s[300..], d.IdVendor);
        BinaryPrimitives.WriteUInt16BigEndian(s[302..], d.IdProduct);
        BinaryPrimitives.WriteUInt16BigEndian(s[304..], d.BcdDevice);
        s[306] = d.DeviceClass; s[307] = d.DeviceSubClass; s[308] = d.DeviceProtocol;
        s[309] = d.ConfigurationValue; s[310] = d.NumConfigurations; s[311] = d.NumInterfaces;
    }

    private static UsbIpDevice ReadDevice(ReadOnlySpan<byte> s, IReadOnlyList<UsbIpInterface>? ifs = null) => new()
    {
        Path = ReadFixedString(s[..UsbIp.PathSize]),
        BusId = ReadFixedString(s.Slice(256, UsbIp.BusIdSize)),
        BusNum = BinaryPrimitives.ReadUInt32BigEndian(s[288..]),
        DevNum = BinaryPrimitives.ReadUInt32BigEndian(s[292..]),
        Speed = BinaryPrimitives.ReadUInt32BigEndian(s[296..]),
        IdVendor = BinaryPrimitives.ReadUInt16BigEndian(s[300..]),
        IdProduct = BinaryPrimitives.ReadUInt16BigEndian(s[302..]),
        BcdDevice = BinaryPrimitives.ReadUInt16BigEndian(s[304..]),
        DeviceClass = s[306], DeviceSubClass = s[307], DeviceProtocol = s[308],
        ConfigurationValue = s[309], NumConfigurations = s[310], NumInterfaces = s[311],
        Interfaces = ifs ?? [],
    };

    private static void WriteFixedString(Span<byte> dst, string s)
    {
        dst.Clear();
        var bytes = Encoding.ASCII.GetBytes(s);
        bytes.AsSpan(0, Math.Min(bytes.Length, dst.Length - 1)).CopyTo(dst);
    }

    private static string ReadFixedString(ReadOnlySpan<byte> s)
    {
        int z = s.IndexOf((byte)0);
        return Encoding.ASCII.GetString(z < 0 ? s : s[..z]);
    }

    /// <summary>OP_* başlığını okur: (version, code, status). Akış bittiyse null.</summary>
    public static async Task<(ushort Version, ushort Code, uint Status)?> ReadOpHeaderAsync(Stream s, CancellationToken ct)
    {
        var h = new byte[UsbIp.OpHeaderSize];
        if (!await SerialFrame.ReadExactAsync(s, h, ct).ConfigureAwait(false)) return null;
        return (BinaryPrimitives.ReadUInt16BigEndian(h), BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(2)),
            BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4)));
    }

    /// <summary>OP_REQ_IMPORT gövdesi (başlıktan sonra): busId.</summary>
    public static async Task<string> ReadImportBodyAsync(Stream s, CancellationToken ct)
    {
        var b = new byte[UsbIp.BusIdSize];
        await ReadExactOrThrow(s, b, ct).ConfigureAwait(false);
        return ReadFixedString(b);
    }

    /// <summary>OP_REP_IMPORT gövdesi (status==0 ise cihaz).</summary>
    public static async Task<UsbIpDevice?> ReadRepImportBodyAsync(Stream s, uint status, CancellationToken ct)
    {
        if (status != 0) return null;
        var b = new byte[UsbIp.DeviceSize];
        await ReadExactOrThrow(s, b, ct).ConfigureAwait(false);
        return ReadDevice(b);
    }

    /// <summary>OP_REP_DEVLIST gövdesi.</summary>
    public static async Task<List<UsbIpDevice>> ReadRepDevlistBodyAsync(Stream s, CancellationToken ct)
    {
        var n = new byte[4];
        await ReadExactOrThrow(s, n, ct).ConfigureAwait(false);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(n);
        if (count > 1024) throw new InvalidDataException("USB/IP: cihaz sayısı geçersiz.");
        var list = new List<UsbIpDevice>();
        for (int i = 0; i < count; i++)
        {
            var d = new byte[UsbIp.DeviceSize];
            await ReadExactOrThrow(s, d, ct).ConfigureAwait(false);
            var ifs = new List<UsbIpInterface>();
            for (int k = 0; k < d[311]; k++)
            {
                var f = new byte[4];
                await ReadExactOrThrow(s, f, ct).ConfigureAwait(false);
                ifs.Add(new UsbIpInterface(f[0], f[1], f[2]));
            }
            list.Add(ReadDevice(d, ifs));
        }
        return list;
    }

    // ---- URB ----
    public static byte[] EncodeUrb(UsbIpUrb u)
    {
        int dataLen = u.Command switch
        {
            UsbIp.CmdSubmit when u.Direction == UsbIp.DirOut => u.Data.Length,
            UsbIp.RetSubmit => u.Data.Length,
            _ => 0,
        };
        int isoLen = u.Command is UsbIp.CmdSubmit or UsbIp.RetSubmit ? u.IsoDescriptors.Length : 0;
        var b = new byte[UsbIp.UrbHeaderSize + dataLen + isoLen];
        var s = b.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(s, u.Command);
        BinaryPrimitives.WriteUInt32BigEndian(s[4..], u.SeqNum);
        BinaryPrimitives.WriteUInt32BigEndian(s[8..], u.DevId);
        BinaryPrimitives.WriteUInt32BigEndian(s[12..], u.Direction);
        BinaryPrimitives.WriteUInt32BigEndian(s[16..], u.Ep);
        switch (u.Command)
        {
            case UsbIp.CmdSubmit:
                BinaryPrimitives.WriteUInt32BigEndian(s[20..], u.TransferFlags);
                BinaryPrimitives.WriteInt32BigEndian(s[24..], u.TransferBufferLength);
                BinaryPrimitives.WriteInt32BigEndian(s[28..], u.StartFrame);
                BinaryPrimitives.WriteInt32BigEndian(s[32..], u.NumberOfPackets);
                BinaryPrimitives.WriteInt32BigEndian(s[36..], u.Interval);
                u.Setup.AsSpan(0, Math.Min(8, u.Setup.Length)).CopyTo(s[40..]);
                break;
            case UsbIp.RetSubmit:
                BinaryPrimitives.WriteInt32BigEndian(s[20..], u.Status);
                BinaryPrimitives.WriteInt32BigEndian(s[24..], u.ActualLength);
                BinaryPrimitives.WriteInt32BigEndian(s[28..], u.StartFrame);
                BinaryPrimitives.WriteInt32BigEndian(s[32..], u.NumberOfPackets);
                BinaryPrimitives.WriteInt32BigEndian(s[36..], u.ErrorCount);
                break;
            case UsbIp.CmdUnlink:
                BinaryPrimitives.WriteUInt32BigEndian(s[20..], u.UnlinkSeqNum);
                break;
            case UsbIp.RetUnlink:
                BinaryPrimitives.WriteInt32BigEndian(s[20..], u.Status);
                break;
            default:
                throw new InvalidDataException($"USB/IP: bilinmeyen komut {u.Command}.");
        }
        u.Data.AsSpan(0, dataLen).CopyTo(s[UsbIp.UrbHeaderSize..]);
        u.IsoDescriptors.AsSpan(0, isoLen).CopyTo(s[(UsbIp.UrbHeaderSize + dataLen)..]);
        return b;
    }

    private static async Task ReadExactOrThrow(Stream s, Memory<byte> b, CancellationToken ct)
    {
        if (!await SerialFrame.ReadExactAsync(s, b, ct).ConfigureAwait(false)) throw new EndOfStreamException("USB/IP: akış bitti.");
    }

    internal static async Task<byte[]?> ReadHeaderAsync(Stream s, CancellationToken ct)
    {
        var h = new byte[UsbIp.UrbHeaderSize];
        return await SerialFrame.ReadExactAsync(s, h, ct).ConfigureAwait(false) ? h : null;
    }
}

/// <summary>
/// URB akış okuyucu. RET_SUBMIT'te yön alanı 0 olduğundan veri uzunluğu, istemci tarafında gönderilen CMD_SUBMIT'in
/// yönünden bilinir: istemci rolünde okurken giden CMD'ler <see cref="TrackOutgoing"/> ile kaydedilir.
/// </summary>
public sealed class UsbIpUrbReader(Stream stream)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, uint> _dirBySeq = new();

    /// <summary>İstemci rolü: gönderilen CMD_SUBMIT'in yönünü hatırla.</summary>
    public void TrackOutgoing(UsbIpUrb cmd)
    {
        if (cmd.Command == UsbIp.CmdSubmit) _dirBySeq[cmd.SeqNum] = cmd.Direction;
    }

    /// <summary>Bir URB okur; akış bittiyse null.</summary>
    public async Task<UsbIpUrb?> ReadAsync(CancellationToken ct)
    {
        var h = await UsbIpCodec.ReadHeaderAsync(stream, ct).ConfigureAwait(false);
        if (h is null) return null;
        uint cmd = BinaryPrimitives.ReadUInt32BigEndian(h);
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4));
        uint devid = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(8));
        uint dir = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(12));
        uint ep = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(16));
        switch (cmd)
        {
            case UsbIp.CmdSubmit:
            {
                int tbl = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(24));
                int np = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(32));
                if (tbl < 0 || tbl > UsbIp.MaxTransfer || np > 1024) throw new InvalidDataException("USB/IP: CMD_SUBMIT uzunluğu geçersiz.");
                var data = new byte[dir == UsbIp.DirOut ? tbl : 0];
                var iso = new byte[(np > 0 ? np : 0) * UsbIp.IsoDescSize];
                await ReadBody(data, iso, ct).ConfigureAwait(false);
                return new UsbIpUrb
                {
                    Command = cmd, SeqNum = seq, DevId = devid, Direction = dir, Ep = ep,
                    TransferFlags = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(20)), TransferBufferLength = tbl,
                    StartFrame = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(28)), NumberOfPackets = np,
                    Interval = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(36)), Setup = h.AsSpan(40, 8).ToArray(),
                    Data = data, IsoDescriptors = iso,
                };
            }
            case UsbIp.RetSubmit:
            {
                int actual = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(24));
                int np = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(32));
                if (actual < 0 || actual > UsbIp.MaxTransfer || np > 1024) throw new InvalidDataException("USB/IP: RET_SUBMIT uzunluğu geçersiz.");
                uint origDir = _dirBySeq.TryRemove(seq, out var d) ? d : dir;
                var data = new byte[origDir == UsbIp.DirIn ? actual : 0];
                var iso = new byte[(np > 0 ? np : 0) * UsbIp.IsoDescSize];
                await ReadBody(data, iso, ct).ConfigureAwait(false);
                return new UsbIpUrb
                {
                    Command = cmd, SeqNum = seq, DevId = devid, Direction = dir, Ep = ep,
                    Status = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(20)), ActualLength = actual,
                    StartFrame = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(28)), NumberOfPackets = np,
                    ErrorCount = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(36)), Data = data, IsoDescriptors = iso,
                };
            }
            case UsbIp.CmdUnlink:
                return new UsbIpUrb
                {
                    Command = cmd, SeqNum = seq, DevId = devid, Direction = dir, Ep = ep,
                    UnlinkSeqNum = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(20)),
                };
            case UsbIp.RetUnlink:
                return new UsbIpUrb
                {
                    Command = cmd, SeqNum = seq, DevId = devid, Direction = dir, Ep = ep,
                    Status = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(20)),
                };
            default:
                throw new InvalidDataException($"USB/IP: bilinmeyen komut {cmd}.");
        }
    }

    private async Task ReadBody(byte[] data, byte[] iso, CancellationToken ct)
    {
        if (data.Length > 0 && !await SerialFrame.ReadExactAsync(stream, data, ct).ConfigureAwait(false)) throw new EndOfStreamException();
        if (iso.Length > 0 && !await SerialFrame.ReadExactAsync(stream, iso, ct).ConfigureAwait(false)) throw new EndOfStreamException();
    }
}
