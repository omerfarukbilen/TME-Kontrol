namespace Tme.Core.Protocol;

/// <summary>Tel protokolü sabitleri. Ayrıntı: docs/PROTOKOL.md</summary>
public static class Wire
{
    public const ushort Version = 1;
    public const int DefaultHostPort = 47800;
    public const int DiscoveryPort = 47801;
    public const int DefaultRelayPort = 47900;

    public static ReadOnlySpan<byte> ClientMagic => "TMEK"u8;
    public static ReadOnlySpan<byte> ServerMagic => "TMEH"u8;

    public const int ClientHelloSize = 104;
    public const int ServerHelloSize = 132;
    public const int PublicKeySize = 65;
    public const int NonceSize = 32;
    public const int SaltSize = 16;
    public const int HostIdSize = 9;
    public const int DefaultPbkdf2Iterations = 100_000;

    public const int MaxRecordPlaintext = 1024 * 1024 + 16;
    public const int MaxStreamDataChunk = 32 * 1024;
    public const int StreamInitialWindow = 256 * 1024;
    public const int StreamCreditThreshold = 64 * 1024;
    public const int MaxUnackedFrames = 2;
    /// <summary>H.264 akışında izin verilen en fazla onaylanmamış kare (FPS'e göre 2..10 arası seçilir).</summary>
    public const int MaxUnackedFramesH264 = 10;

    public const byte AuthFail = 0x00, AuthOk = 0x01, AuthPending = 0x02;
}

public enum AuthFailReason : byte { None = 0, BadPassword = 1, Rejected = 2, Locked = 3, Busy = 4 }

public enum MsgType : byte
{
    Control = 0x10,
    VideoFrame = 0x20,
    VideoAck = 0x21,
    VideoH264 = 0x22,
    Input = 0x30,
    StreamOpen = 0x40,
    StreamOpenResult = 0x41,
    StreamData = 0x42,
    StreamClose = 0x43,
    StreamCredit = 0x44,
    Ping = 0x50,
    Pong = 0x51,
}

public enum Priority { High = 0, Normal = 1, Low = 2 }

public enum InputKind : byte
{
    MouseMove = 1, MouseButton = 2, Wheel = 3, Key = 4, Text = 5, SecureAttention = 6, ReleaseAll = 7,
}

[Flags]
public enum FrameFlags : byte { None = 0, Keyframe = 1, LastPart = 2 }

public enum TileFormat : byte { Jpeg = 1, Png = 2, Solid = 3 }
