namespace Tme.Core.Codecs;

/// <summary>H.264 Annex B bayt akışı yardımcıları (başlangıç kodu 00 00 01 / 00 00 00 01).</summary>
public static class AnnexB
{
    public const int NalIdr = 5, NalSei = 6, NalSps = 7, NalPps = 8, NalAud = 9, NalFiller = 12;

    /// <summary>Dolgu (filler) NAL'larını çıkarır; yoksa aynı diziyi döndürür.</summary>
    public static byte[] StripFiller(byte[] data)
    {
        var nals = Split(data);
        if (!nals.Exists(n => n.Type == NalFiller)) return data;
        var outBuf = new byte[nals.Where(n => n.Type != NalFiller).Sum(n => n.Length)];
        int p = 0;
        foreach (var n in nals)
        {
            if (n.Type == NalFiller) continue;
            data.AsSpan(n.Start, n.Length).CopyTo(outBuf.AsSpan(p));
            p += n.Length;
        }
        return outBuf;
    }

    /// <summary>NAL birimlerini (başlangıç kodu dahil ofset, toplam uzunluk, tür) listeler.</summary>
    public static List<(int Start, int Length, int Type)> Split(ReadOnlySpan<byte> data)
    {
        var list = new List<(int, int, int)>();
        int prevStart = -1, prevPayload = -1;
        int i = 0;
        while (i + 3 <= data.Length)
        {
            int sc = 0;
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1) sc = 3;
                else if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1) sc = 4;
            }
            if (sc == 0) { i++; continue; }
            if (prevStart >= 0)
                list.Add((prevStart, i - prevStart, prevPayload < data.Length ? data[prevPayload] & 0x1F : 0));
            prevStart = i;
            prevPayload = i + sc;
            i += sc;
        }
        if (prevStart >= 0)
            list.Add((prevStart, data.Length - prevStart, prevPayload < data.Length ? data[prevPayload] & 0x1F : 0));
        return list;
    }

    public static bool HasNal(ReadOnlySpan<byte> data, int type)
    {
        foreach (var n in Split(data)) if (n.Type == type) return true;
        return false;
    }

    public static bool IsIdr(ReadOnlySpan<byte> data) => HasNal(data, NalIdr);

    /// <summary>SPS ve PPS NAL'lerini (başlangıç kodlarıyla) birleştirip döndürür; yoksa null.</summary>
    public static byte[]? ExtractParameterSets(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        bool sps = false, pps = false;
        foreach (var n in Split(data))
        {
            if (n.Type is not (NalSps or NalPps)) continue;
            sps |= n.Type == NalSps; pps |= n.Type == NalPps;
            ms.Write(data.Slice(n.Start, n.Length));
        }
        return sps && pps ? ms.ToArray() : null;
    }

    /// <summary>
    /// MF_MT_MPEG_SEQUENCE_HEADER bazen başlangıç kodlu Annex B, bazen 2 bayt uzunluk önekli gelir; Annex B'ye çevirir.
    /// </summary>
    public static byte[]? NormalizeSequenceHeader(byte[]? blob)
    {
        if (blob is null || blob.Length < 4) return null;
        if (Split(blob).Count > 0) return ExtractParameterSets(blob) ?? blob;
        using var ms = new MemoryStream();
        int p = 0;
        while (p + 2 <= blob.Length)
        {
            int len = (blob[p] << 8) | blob[p + 1];
            p += 2;
            if (len == 0 || p + len > blob.Length) break;
            ms.Write([0, 0, 0, 1]);
            ms.Write(blob, p, len);
            p += len;
        }
        return ms.Length > 0 ? ms.ToArray() : null;
    }
}
