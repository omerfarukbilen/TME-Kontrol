using System.Security.Cryptography;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

/// <summary>El sıkışma kriptografisi: ECDH P-256, PBKDF2, HKDF, HMAC. Bkz. docs/PROTOKOL.md §2.</summary>
internal static class Crypto
{
    public static ECDiffieHellman NewEphemeral() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>Sıkıştırılmamış public key: 0x04 || X(32) || Y(32) = 65 bayt.</summary>
    public static byte[] ExportPublic(ECDiffieHellman dh)
    {
        var p = dh.PublicKey.ExportParameters();
        var buf = new byte[Wire.PublicKeySize];
        buf[0] = 0x04;
        p.Q.X!.CopyTo(buf, 1);
        p.Q.Y!.CopyTo(buf, 33);
        return buf;
    }

    public static ECDiffieHellmanPublicKey ImportPublic(ReadOnlySpan<byte> raw)
    {
        if (raw.Length != Wire.PublicKeySize || raw[0] != 0x04)
            throw new InvalidDataException("Geçersiz public key.");
        var parms = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = raw.Slice(1, 32).ToArray(), Y = raw.Slice(33, 32).ToArray() },
        };
        parms.Validate();
        using var peer = ECDiffieHellman.Create(parms);
        return peer.PublicKey;
    }

    /// <summary>Ham ECDH ortak sırrı (X koordinatı, 32 bayt) — hash'lenmemiş.</summary>
    public static byte[] RawSharedSecret(ECDiffieHellman priv, ECDiffieHellmanPublicKey peer)
        => priv.DeriveRawSecretAgreement(peer);

    public static byte[] Pbkdf2(string password, ReadOnlySpan<byte> salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>okm = HKDF-SHA256(ikm, salt, info, L).</summary>
    public static byte[] Hkdf(ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info, int length)
    {
        var okm = new byte[length];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, okm, salt, info);
        return okm;
    }

    public static byte[] HmacSha256(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
        => HMACSHA256.HashData(key, data);

    public static bool FixedEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        => CryptographicOperations.FixedTimeEquals(a, b);

    public static byte[] RandomBytes(int n)
    {
        var buf = new byte[n];
        RandomNumberGenerator.Fill(buf);
        return buf;
    }

    public static byte[] Sha256(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        using var sha = SHA256.Create();
        sha.TransformBlock(a.ToArray(), 0, a.Length, null, 0);
        sha.TransformFinalBlock(b.ToArray(), 0, b.Length);
        return sha.Hash!;
    }
}
