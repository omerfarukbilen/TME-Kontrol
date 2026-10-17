using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Tme.Core.Net;

/// <summary>Kararlı 9 haneli makine kimliği ve geçici parola üretimi.</summary>
public static class HostIdentity
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // karışık karakterler yok (0/O, 1/I/l)

    /// <summary>MachineGuid + kullanıcı adından türetilen kararlı 9 haneli kimlik (ilk hane 0 değil).</summary>
    public static string GetStableId()
    {
        string seed;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            seed = key?.GetValue("MachineGuid")?.ToString() ?? Environment.MachineName;
        }
        catch { seed = Environment.MachineName; }
        seed += "|" + Environment.UserName;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        ulong n = BitConverter.ToUInt64(hash, 0) % 1_000_000_000UL;
        var s = n.ToString("D9");
        if (s[0] == '0') s = "1" + s[1..];
        return s;
    }

    public static string FormatId(string id)
        => id.Length == 9 ? $"{id[..3]} {id[3..6]} {id[6..]}" : id;

    /// <summary>8 karakterlik, okunması kolay geçici parola.</summary>
    public static string NewTempPassword(int length = 8)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }
}
