using System.Buffers;

namespace Apfs.Compression;

/// <summary>
/// bzip2 çözücüsü (UDBZ türü DMG'lerin parçaları). Tek akış; her bloğun ve akışın CRC'si denetlenir. Rastgeleleştirilmiş blok (1990'ların
/// bzip2'si; o zamandan beri hiçbir araç üretmiyor) bozuk sayılır. Tüm okumalar sınır kontrollüdür; bozuk veri <see cref="ApfsException"/> verir.
/// </summary>
public static class Bzip2
{
    private const int MaxCodeLength = 20, GroupSize = 50, MaxTables = 6, MaxAlphabet = 258;
    private const int MaxSelectors = 18002; // 900 000 / 50 + 2: fazlası okunur ama kullanılmaz
    private const int FastBits = 10;
    private const ulong BlockMagic = 0x314159265359, EndMagic = 0x177245385090;

    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary><paramref name="src"/>'yi <paramref name="dst"/>'ye açar; yazılan bayt sayısını döndürür. Çıktı <paramref name="dst"/>'yi aşarsa bozuktur.</summary>
    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (src.Length < 4 || src[0] != 'B' || src[1] != 'Z' || src[2] != 'h' || src[3] is < (byte)'1' or > (byte)'9') throw Corrupt("header");
        int blockSize = (src[3] - '0') * 100_000;
        var bits = new BitReader(src[4..]);
        var work = ArrayPool<uint>.Shared.Rent(blockSize);
        try
        {
            var tables = new HuffmanTable[MaxTables];
            for (int i = 0; i < tables.Length; i++) tables[i] = new HuffmanTable();
            uint streamCrc = 0;
            int written = 0;
            while (true)
            {
                ulong magic = ((ulong)bits.Read(24) << 24) | bits.Read(24);
                if (magic == EndMagic)
                {
                    if (bits.Read(32) != streamCrc) throw Corrupt("stream CRC");
                    return written;
                }
                if (magic != BlockMagic) throw Corrupt("block header");
                uint expected = bits.Read(32);
                int start = written;
                written += DecodeBlock(ref bits, tables, work.AsSpan(0, blockSize), dst[written..]);
                uint crc = Crc(dst[start..written]);
                if (crc != expected) throw Corrupt("block CRC");
                streamCrc = ((streamCrc << 1) | (streamCrc >> 31)) ^ crc;
            }
        }
        finally { ArrayPool<uint>.Shared.Return(work); }
    }

    private static int DecodeBlock(ref BitReader bits, HuffmanTable[] tables, Span<uint> work, Span<byte> dst)
    {
        if (bits.Read(1) != 0) throw Corrupt("randomised block");
        int origin = (int)bits.Read(24);

        // Blokta geçen baytlar: 16'şarlık iki düzeyli harita
        Span<byte> symbols = stackalloc byte[256];
        int used = 0;
        uint ranges = bits.Read(16);
        for (int i = 0; i < 16; i++)
        {
            if ((ranges & (0x8000u >> i)) == 0) continue;
            uint map = bits.Read(16);
            for (int j = 0; j < 16; j++)
                if ((map & (0x8000u >> j)) != 0) symbols[used++] = (byte)(i * 16 + j);
        }
        if (used == 0) throw Corrupt("empty symbol map");
        int alphabet = used + 2, endOfBlock = used + 1;

        // Hangi 50'lik grupta hangi tablo: başa taşıma (MTF) ile
        int tableCount = (int)bits.Read(3), selectorCount = (int)bits.Read(15);
        if (tableCount is < 2 or > MaxTables || selectorCount == 0) throw Corrupt("selectors");
        Span<byte> selectors = stackalloc byte[Math.Min(selectorCount, MaxSelectors)];
        Span<byte> order = stackalloc byte[MaxTables];
        for (int i = 0; i < MaxTables; i++) order[i] = (byte)i;
        for (int i = 0; i < selectorCount; i++)
        {
            int j = 0;
            while (bits.Read(1) != 0)
                if (++j >= tableCount) throw Corrupt("selectors");
            byte table = order[j];
            for (; j > 0; j--) order[j] = order[j - 1];
            order[0] = table;
            if (i < selectors.Length) selectors[i] = table;
        }

        Span<byte> lengths = stackalloc byte[MaxAlphabet];
        for (int t = 0; t < tableCount; t++)
        {
            int length = (int)bits.Read(5);
            for (int i = 0; i < alphabet; i++)
            {
                while (true)
                {
                    if (length is < 1 or > MaxCodeLength) throw Corrupt("code length");
                    if (bits.Read(1) == 0) break;
                    length += bits.Read(1) == 0 ? 1 : -1;
                }
                lengths[i] = (byte)length;
            }
            tables[t].Build(lengths[..alphabet]);
        }

        // Huffman + tekrar (RUNA/RUNB) + başa taşıma → work'ün alt baytı
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        int n = 0, group = 0, left = 0, runLength = 0, runBit = 1;
        var current = tables[0];
        while (true)
        {
            if (left == 0)
            {
                if (group >= selectors.Length) throw Corrupt("selectors");
                current = tables[selectors[group++]];
                left = GroupSize;
            }
            left--;
            int symbol = current.Decode(ref bits);
            if (symbol <= 1)
            {
                if (runBit > work.Length) throw Corrupt("run length");
                runLength += runBit << symbol;
                runBit <<= 1;
                continue;
            }
            if (runLength > 0)
            {
                if (runLength > work.Length - n) throw Corrupt("block overflow");
                byte value = symbols[0];
                counts[value] += runLength;
                work.Slice(n, runLength).Fill(value);
                n += runLength;
                runLength = 0;
                runBit = 1;
            }
            if (symbol == endOfBlock) break;
            if (n >= work.Length) throw Corrupt("block overflow");
            int index = symbol - 1;
            byte moved = symbols[index];
            symbols[..index].CopyTo(symbols[1..]);
            symbols[0] = moved;
            counts[moved]++;
            work[n++] = moved;
        }
        if (origin >= n) throw Corrupt("origin");

        // Ters Burrows-Wheeler: üst 24 bit sonraki konum
        int sum = 0;
        for (int i = 0; i < 256; i++) (counts[i], sum) = (sum, sum + counts[i]);
        for (int i = 0; i < n; i++) work[counts[(byte)work[i]]++] |= (uint)i << 8;

        // İlk aşamanın tekrar kodu: art arda 4 eşit bayttan sonra gelen bayt, kaç kez daha
        uint position = work[origin] >> 8;
        int written = 0, same = 0, previous = -1;
        for (int i = 0; i < n; i++)
        {
            uint entry = work[(int)position];
            byte value = (byte)entry;
            position = entry >> 8;
            if (same == 4)
            {
                if (value > dst.Length - written) throw Corrupt("output overflow");
                dst.Slice(written, value).Fill((byte)previous);
                written += value;
                same = 0;
                previous = -1;
                continue;
            }
            if (written >= dst.Length) throw Corrupt("output overflow");
            dst[written++] = value;
            same = value == previous ? same + 1 : 1;
            previous = value;
        }
        return written;
    }

    /// <summary>Kanonik Huffman tablosu: 10 bite dek kodlar tek bakışta, uzunları uzunluk sınırlarıyla.</summary>
    private sealed class HuffmanTable
    {
        private readonly ushort[] _fast = new ushort[1 << FastBits]; // simge << 5 | uzunluk; 0 = uzun kod
        private readonly int[] _limit = new int[MaxCodeLength + 1], _base = new int[MaxCodeLength + 1];
        private readonly ushort[] _symbols = new ushort[MaxAlphabet];
        private int _count;

        public void Build(ReadOnlySpan<byte> lengths)
        {
            _count = 0;
            Array.Clear(_fast);
            int code = 0;
            for (int length = 1; length <= MaxCodeLength; length++)
            {
                _base[length] = code - _count;
                for (int i = 0; i < lengths.Length; i++)
                {
                    if (lengths[i] != length) continue;
                    _symbols[_count++] = (ushort)i;
                    if (code >= 1 << length) throw Corrupt("code table"); // fazla kod: sıra uzunluğa sığmıyor
                    if (length <= FastBits)
                        _fast.AsSpan(code << (FastBits - length), 1 << (FastBits - length)).Fill((ushort)((i << 5) | length));
                    code++;
                }
                _limit[length] = code; // bu uzunluktaki kodlar bundan küçük
                code <<= 1;
            }
        }

        public int Decode(ref BitReader bits)
        {
            uint peek = bits.Peek(MaxCodeLength);
            int entry = _fast[peek >> (MaxCodeLength - FastBits)];
            if (entry != 0)
            {
                bits.Skip(entry & 31);
                return entry >> 5;
            }
            for (int length = FastBits + 1; length <= MaxCodeLength; length++)
            {
                int code = (int)(peek >> (MaxCodeLength - length));
                if (code >= _limit[length]) continue;
                int index = code - _base[length];
                if ((uint)index >= (uint)_count) break;
                bits.Skip(length);
                return _symbols[index];
            }
            throw Corrupt("code");
        }
    }

    /// <summary>En anlamlı bitten okuyan okuyucu. Sondan öteye bakmak sıfır görür; sondan öteyi tüketmek hatadır.</summary>
    private ref struct BitReader(ReadOnlySpan<byte> src)
    {
        private readonly ReadOnlySpan<byte> _src = src;
        private int _position;
        private ulong _buffer;
        private int _count, _padding;

        /// <summary>Sıradaki <paramref name="n"/> bit (1–32).</summary>
        public uint Read(int n)
        {
            uint value = Peek(n);
            Skip(n);
            return value;
        }

        public uint Peek(int n)
        {
            while (_count < n)
            {
                byte next = 0;
                if (_position < _src.Length) next = _src[_position++];
                else _padding += 8;
                _buffer = (_buffer << 8) | next;
                _count += 8;
            }
            return (uint)((_buffer >> (_count - n)) & ((1UL << n) - 1));
        }

        public void Skip(int n)
        {
            _count -= n;
            if (_count < _padding) throw Corrupt("unexpected end");
        }
    }

    /// <summary>bzip2'nin CRC-32'si: çokterim zip'inkiyle aynı, bit sırası ters (yansıtılmamış).</summary>
    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data) crc = (crc << 8) ^ CrcTable[(crc >> 24) ^ b];
        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i << 24;
            for (int k = 0; k < 8; k++) c = (c & 0x80000000) != 0 ? (c << 1) ^ 0x04C11DB7 : c << 1;
            table[i] = c;
        }
        return table;
    }

    private static ApfsException Corrupt(string what) => ApfsException.Corrupt(CoreText.T("Bzip2.Invalid", what));
}
