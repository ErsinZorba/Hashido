namespace Apfs.Compression;

/// <summary>
/// LZBITMAP çözücüsü (decmpfs türleri 13 ve 14). Apple biçimi belgelemiyor; Ernesto A. Fernández'in libzbitmap projesindeki (MIT)
/// çözücü referans alınarak yazıldı (bkz. THIRD_PARTY_NOTICES.md). Her okuma ve yazmada sınırlar kontrol edilir; bozuk veri taşmaya
/// değil ApfsException'a yol açar.
/// <para>
/// Akış "ZBM\x09" ile başlar, ardından en çok 32 KiB'a açılan parçalar gelir; açılmış boyu 0 olan parça akışın sonudur. Parça başlığı:
/// u24 parça boyu, u24 açılmış boy; ikisinin farkı 6 ise ardındaki veri sıkışmamıştır. Sıkışmış parçada üç üstveri alanının ofseti (u24)
/// ve değişmez baytlar gelir; parçanın son 17 baytı 12 hazır haritadır (8 bit harita + 2 bit "yeni uzaklık kaç bayt").
/// Çıktı sekizer baytlık adımlarla kurulur: haritanın 1 biti sıradaki değişmez baytı, 0 biti uzaklık kadar gerideki baytı koyar.
/// Hangi haritanın uygulanacağını üçüncü alanın yarım baytları söyler: 0–2 harita ikinci alandan (sayı = uzaklık baytı), 3–14 hazır
/// harita, 15 tekrar işareti. Uzaklıklar birinci alandadır.
/// </para>
/// </summary>
public static class Lzbitmap
{
    /// <summary>"ZBM\x09".</summary>
    private static ReadOnlySpan<byte> Magic => [(byte)'Z', (byte)'B', (byte)'M', 0x09];

    private const int ChunkHeader = 6;
    private const int CompressedHeader = 15;
    private const int MaxChunk = 0x8000;
    private const int MapCount = 12;
    private const int FirstMapNumber = 3;
    private const int MapBytes = 17;
    private const int RepeatMark = 0xF;
    private const int DefaultDistance = 8;

    /// <summary>
    /// <paramref name="src"/>'yi <paramref name="dst"/>'ye çözer: akış sonuna ya da hedef dolana kadar. Yazılan bayt sayısını döndürür.
    /// </summary>
    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (!src.StartsWith(Magic)) throw Corrupt(CoreText.T("Lzbitmap.InvalidHeader"));
        int s = Magic.Length, d = 0;
        while (d < dst.Length)
        {
            var (length, size) = ReadChunkHeader(src, s);
            if (size == 0) break;
            if (size > dst.Length - d) throw Corrupt(CoreText.T("Lzbitmap.OutputExceedsExpected"));
            var chunk = src.Slice(s, length);
            if (length == size + ChunkHeader) chunk[ChunkHeader..].CopyTo(dst[d..]);
            else DecodeChunk(chunk, dst[..(d + size)], d);
            s += length;
            d += size;
        }
        return d;
    }

    /// <summary>
    /// Parça başlıklarının bildirdiği açılmış boyların toplamı (çözmeden; yalnız üst sınır için). Biçimsiz akışta o ana dek okunanı
    /// döndürür — çözme zaten reddeder.
    /// </summary>
    internal static ulong DeclaredSize(ReadOnlySpan<byte> src)
    {
        if (!src.StartsWith(Magic)) return 0;
        ulong total = 0;
        int s = Magic.Length;
        while (src.Length - s >= ChunkHeader)
        {
            int length = U24(src, s), size = U24(src, s + 3);
            if (size is 0 or > MaxChunk || length < ChunkHeader || length > src.Length - s) break;
            total += (ulong)size;
            s += length;
        }
        return total;
    }

    private static (int Length, int Size) ReadChunkHeader(ReadOnlySpan<byte> src, int s)
    {
        if (src.Length - s < ChunkHeader) throw Corrupt(CoreText.T("Lzbitmap.UnexpectedEnd"));
        int length = U24(src, s), size = U24(src, s + 3);
        if (length < ChunkHeader || length > src.Length - s || size > MaxChunk) throw Corrupt(CoreText.T("Lzbitmap.ChunkInvalid"));
        return (length, size);
    }

    /// <summary>Sıkışmış parçayı <paramref name="dst"/>'nin <paramref name="start"/>'tan sonuna dek açar; uzaklıklar önceki parçalara uzanabilir.</summary>
    private static void DecodeChunk(ReadOnlySpan<byte> chunk, Span<byte> dst, int start)
    {
        if (chunk.Length < MapBytes || chunk.Length < CompressedHeader) throw Corrupt(CoreText.T("Lzbitmap.ChunkInvalid"));
        int distances = U24(chunk, 6), maps = U24(chunk, 9), numbers = U24(chunk, 12);
        if (distances >= chunk.Length || maps >= chunk.Length || numbers >= chunk.Length) throw Corrupt(CoreText.T("Lzbitmap.ChunkInvalid"));

        // Hazır haritalar: 10'ar bitlik 12 kayıt (son 16 bit kullanılmaz)
        Span<byte> readyMap = stackalloc byte[MapCount];
        Span<byte> readyBytes = stackalloc byte[MapCount];
        var tail = chunk[^MapBytes..];
        for (int i = 0; i < MapCount; i++)
        {
            int bit = i * 10;
            int v = (tail[bit / 8] | tail[bit / 8 + 1] << 8) >> (bit % 8);
            readyMap[i] = (byte)v;
            readyBytes[i] = (byte)(v >> 8 & 3);
            if (readyBytes[i] > 2) throw Corrupt(CoreText.T("Lzbitmap.ChunkInvalid"));
        }

        int literals = CompressedHeader, nibble = numbers * 2, distance = DefaultDistance, d = start;
        while (d < dst.Length)
        {
            int number = Nibble(chunk, nibble++);
            if (number == RepeatMark) throw Corrupt(CoreText.T("Lzbitmap.ChunkInvalid"));
            int repeat = 1;
            // Son sekiz baytta tekrar sayısı olmaz (sıradaki yarım bayt okunmaz)
            if (dst.Length - d > 8 && Nibble(chunk, nibble) == RepeatMark)
            {
                nibble++;
                repeat = 4;
                int more;
                do
                {
                    more = Nibble(chunk, nibble++);
                    repeat += more; // parça boyu 24 bit: en çok 2^25 yarım bayt × 15, taşmaz
                } while (more == RepeatMark);
            }
            for (; repeat > 0 && d < dst.Length; repeat--)
            {
                int map, distanceBytes;
                if (number >= FirstMapNumber)
                {
                    map = readyMap[number - FirstMapNumber];
                    distanceBytes = readyBytes[number - FirstMapNumber];
                }
                else
                {
                    map = Next(chunk, ref maps);
                    distanceBytes = number;
                }
                if (distanceBytes > 0)
                {
                    distance = Next(chunk, ref distances);
                    if (distanceBytes == 2) distance |= Next(chunk, ref distances) << 8;
                }
                if (distance == 0) throw Corrupt(CoreText.T("Lzbitmap.InvalidMatchDistance", distance));
                for (int i = 0; i < 8 && d < dst.Length; i++, d++)
                {
                    if ((map >> i & 1) != 0) dst[d] = Next(chunk, ref literals);
                    else if (distance <= d) dst[d] = dst[d - distance];
                    else throw Corrupt(CoreText.T("Lzbitmap.InvalidMatchDistance", distance));
                }
            }
        }
    }

    private static byte Next(ReadOnlySpan<byte> chunk, ref int at) =>
        at < chunk.Length ? chunk[at++] : throw Corrupt(CoreText.T("Lzbitmap.UnexpectedEnd"));

    private static int Nibble(ReadOnlySpan<byte> chunk, int index) =>
        index / 2 < chunk.Length ? chunk[index / 2] >> (index % 2 * 4) & 0xF : throw Corrupt(CoreText.T("Lzbitmap.UnexpectedEnd"));

    private static int U24(ReadOnlySpan<byte> b, int at) => b[at] | b[at + 1] << 8 | b[at + 2] << 16;

    private static ApfsException Corrupt(string detail) => new(ApfsErrorCode.Corrupt, detail);
}
