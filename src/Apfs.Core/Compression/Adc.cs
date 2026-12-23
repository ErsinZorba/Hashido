namespace Apfs.Compression;

/// <summary>
/// ADC (Apple Data Compression) çözücüsü: eski DMG'lerin (UDCO) sıkıştırması. Üç tür parça var: düz veri (1xxxxxxx, 1–128 bayt), kısa
/// kopya (00ssssdd + 1 bayt: 3–18 bayt, 10 bit uzaklık) ve uzun kopya (01ssssss + 2 bayt: 4–67 bayt, 16 bit uzaklık). Uzaklık 0 son yazılan
/// bayttır. Biçimde sağlama yoktur.
/// </summary>
public static class Adc
{
    /// <summary><paramref name="src"/>'yi <paramref name="dst"/>'ye açar; yazılan bayt sayısını döndürür. Çıktı <paramref name="dst"/>'yi aşarsa bozuktur.</summary>
    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int s = 0, d = 0;
        while (s < src.Length)
        {
            int op = src[s];
            if ((op & 0x80) != 0)
            {
                int literal = (op & 0x7F) + 1;
                if (literal > src.Length - s - 1 || literal > dst.Length - d) throw Corrupt();
                src.Slice(s + 1, literal).CopyTo(dst[d..]);
                s += literal + 1;
                d += literal;
                continue;
            }
            int length, distance, size = (op & 0x40) != 0 ? 3 : 2;
            if (size > src.Length - s) throw Corrupt();
            if (size == 3)
            {
                length = (op & 0x3F) + 4;
                distance = ((src[s + 1] << 8) | src[s + 2]) + 1;
            }
            else
            {
                length = ((op >> 2) & 0x0F) + 3;
                distance = (((op & 3) << 8) | src[s + 1]) + 1;
            }
            if (distance > d || length > dst.Length - d) throw Corrupt();
            for (int end = d + length; d < end; d++) dst[d] = dst[d - distance]; // örtüşebilir: bayt bayt
            s += size;
        }
        return d;
    }

    private static ApfsException Corrupt() => ApfsException.Corrupt(CoreText.T("Adc.Invalid"));
}
