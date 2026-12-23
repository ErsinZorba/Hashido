using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Apfs.Partitions;

namespace Apfs.Compression;

/// <summary>
/// xz çözücüsü (ULMO türü DMG'lerin parçaları): tek akış, yalnız LZMA2 süzgeci. Biçim xz-file-format belgesinden, LZMA Igor Pavlov'un kamu
/// malı lzma-specification belgesinden yazıldı. Blok sağlaması (varsa), dizin ve başlık/altlık CRC'leri denetlenir. Çıktı aynı zamanda
/// sözlüktür: başlıktaki sözlük boyu bellek ayırtmaz.
/// </summary>
public static class Xz
{
    private const int HeaderSize = 12, FooterSize = 12;
    private static readonly ulong[] Crc64Table = BuildCrc64Table();
    private static readonly byte[] Magic = [0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0];

    [ThreadStatic] private static Lzma? s_lzma;

    /// <summary><paramref name="src"/>'yi <paramref name="dst"/>'ye açar; yazılan bayt sayısını döndürür. Çıktı <paramref name="dst"/>'yi aşarsa bozuktur.</summary>
    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (src.Length < HeaderSize + FooterSize || !src.StartsWith(Magic)) throw Corrupt("header");
        var flags = src.Slice(6, 2);
        if (flags[0] != 0 || flags[1] > 15 || U32(src, 8) != GptCrc32.Compute(flags)) throw Corrupt("header");
        int check = flags[1];
        int checkSize = check switch { 0 => 0, 1 => 4, 4 => 8, 10 => 32, _ => throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Xz.Unsupported", $"check {check}")) };

        var lzma = s_lzma ??= new Lzma();
        var blocks = new List<(ulong Unpadded, ulong Size)>();
        int at = HeaderSize, written = 0;
        while (true)
        {
            if (at >= src.Length) throw Corrupt("unexpected end");
            if (src[at] == 0) break; // dizin
            int headerSize = (src[at] + 1) * 4;
            if (headerSize > src.Length - at) throw Corrupt("block header");
            var header = src.Slice(at, headerSize);
            var (packed, unpacked) = ParseBlockHeader(header);
            at += headerSize;
            int start = written;
            int used = lzma.DecodeLzma2(src[at..], dst, ref written);
            var data = dst[start..written];
            if (packed is { } p && p != (ulong)used || unpacked is { } u && u != (ulong)data.Length) throw Corrupt("block size");
            at += used;
            int padding = -used & 3;
            if (padding + checkSize > src.Length - at || src.Slice(at, padding).ContainsAnyExcept((byte)0)) throw Corrupt("block padding");
            at += padding;
            if (!CheckMatches(check, src.Slice(at, checkSize), data)) throw Corrupt("block check");
            at += checkSize;
            blocks.Add(((ulong)(headerSize + used + checkSize), (ulong)data.Length));
        }
        VerifyIndex(src, at, flags, blocks);
        return written;
    }

    private static (ulong? Packed, ulong? Unpacked) ParseBlockHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 8 || U32(header, header.Length - 4) != GptCrc32.Compute(header[..^4])) throw Corrupt("block header");
        var body = header[..^4];
        int flags = body[1], at = 2;
        if ((flags & 0x3C) != 0) throw Corrupt("block header");
        ulong? packed = (flags & 0x40) != 0 ? Number(body, ref at) : null;
        ulong? unpacked = (flags & 0x80) != 0 ? Number(body, ref at) : null;
        ulong filter = Number(body, ref at), properties = Number(body, ref at);
        if ((flags & 3) != 0 || filter != 0x21) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Xz.Unsupported", $"filter 0x{filter:X}"));
        if (properties != 1 || at >= body.Length || body[at] > 40 || body[(at + 1)..].ContainsAnyExcept((byte)0)) throw Corrupt("block header");
        return (packed, unpacked);
    }

    private static bool CheckMatches(int check, ReadOnlySpan<byte> stored, ReadOnlySpan<byte> data) => check switch
    {
        1 => U32(stored, 0) == GptCrc32.Compute(data),
        4 => BinaryPrimitives.ReadUInt64LittleEndian(stored) == Crc64(data),
        10 => stored.SequenceEqual(SHA256.HashData(data)),
        _ => true, // Apple'ın DMG'leri: sağlama yok
    };

    /// <summary>Dizin gerçekten açılan blokları söylemeli; ardından altlık ve dosya sonu gelmeli.</summary>
    private static void VerifyIndex(ReadOnlySpan<byte> src, int start, ReadOnlySpan<byte> flags, List<(ulong Unpadded, ulong Size)> blocks)
    {
        int at = start + 1;
        if (Number(src, ref at) != (ulong)blocks.Count) throw Corrupt("index");
        foreach (var (unpadded, size) in blocks)
            if (Number(src, ref at) != unpadded || Number(src, ref at) != size) throw Corrupt("index");
        int padding = -(at - start) & 3;
        if (padding + 4 + FooterSize != src.Length - at || src.Slice(at, padding).ContainsAnyExcept((byte)0)) throw Corrupt("index");
        at += padding;
        if (U32(src, at) != GptCrc32.Compute(src[start..at])) throw Corrupt("index");
        at += 4;
        var footer = src[at..];
        if (footer[10] != 'Y' || footer[11] != 'Z' || !footer.Slice(8, 2).SequenceEqual(flags) || U32(footer, 0) != GptCrc32.Compute(footer.Slice(4, 6))
            || (U32(footer, 4) + 1L) * 4 != at - start) throw Corrupt("footer");
    }

    /// <summary>xz'nin değişken boylu sayısı: bayt başına 7 bit, küçük anlamlı önce, en çok 9 bayt.</summary>
    private static ulong Number(ReadOnlySpan<byte> s, ref int at)
    {
        ulong value = 0;
        for (int shift = 0; shift < 63; shift += 7)
        {
            if (at >= s.Length) throw Corrupt("unexpected end");
            byte b = s[at++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return b == 0 && shift > 0 ? throw Corrupt("number") : value;
        }
        throw Corrupt("number");
    }

    private static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32LittleEndian(s[at..]);

    private static ulong Crc64(ReadOnlySpan<byte> data)
    {
        ulong crc = ulong.MaxValue;
        foreach (byte b in data) crc = Crc64Table[(byte)crc ^ b] ^ (crc >> 8);
        return ~crc;
    }

    private static ulong[] BuildCrc64Table()
    {
        var table = new ulong[256];
        for (uint i = 0; i < 256; i++)
        {
            ulong c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xC96C5795D7870F42 : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static ApfsException Corrupt(string what) => ApfsException.Corrupt(CoreText.T("Xz.Invalid", what));

    /// <summary>LZMA durumu ve olasılık tabloları (iş parçacığı başına bir kez ayrılır).</summary>
    private sealed class Lzma
    {
        private const int States = 12, PosStatesMax = 16, MatchMinLength = 2;
        private const int AlignBits = 4, EndPosModel = 14, FullDistances = 1 << (EndPosModel / 2);
        private const ushort ProbInit = 1024;

        private readonly ushort[] _literal = new ushort[0x300 << 4]; // LZMA2: lc + lp ≤ 4
        private readonly ushort[] _isMatch = new ushort[States * PosStatesMax], _isRep0Long = new ushort[States * PosStatesMax];
        private readonly ushort[] _isRep = new ushort[States], _isRepG0 = new ushort[States], _isRepG1 = new ushort[States], _isRepG2 = new ushort[States];
        private readonly ushort[] _posSlot = new ushort[4 * 64], _posSpecial = new ushort[1 + FullDistances - EndPosModel], _align = new ushort[1 << AlignBits];
        private readonly LengthCoder _matchLength = new(), _repLength = new();
        private int _lc, _lpMask, _pbMask, _state;
        private uint _rep0, _rep1, _rep2, _rep3;

        private sealed class LengthCoder
        {
            public readonly ushort[] Choice = new ushort[2], Low = new ushort[PosStatesMax << 3], Mid = new ushort[PosStatesMax << 3], High = new ushort[256];

            public void Reset()
            {
                Choice.AsSpan().Fill(ProbInit);
                Low.AsSpan().Fill(ProbInit);
                Mid.AsSpan().Fill(ProbInit);
                High.AsSpan().Fill(ProbInit);
            }
        }

        /// <summary>
        /// LZMA2 parçalarını bitiş baytına dek açar; <paramref name="written"/>'i ilerletir, okunan bayt sayısını döndürür. Her blok sözlük
        /// sıfırlamasıyla başlamalıdır (önceki bloğun çıktısına bakılamaz).
        /// </summary>
        public int DecodeLzma2(ReadOnlySpan<byte> src, Span<byte> dst, ref int written)
        {
            int at = 0, dictionary = -1; // sözlüğün dst'deki başı
            bool needProperties = true, needState = true;
            while (true)
            {
                if (at >= src.Length) throw Corrupt("unexpected end");
                int control = src[at++];
                if (control == 0) return at;
                if (control < 0x80 ? control == 1 : control >= 0xE0)
                {
                    dictionary = written;
                    needProperties = true;
                }
                if (dictionary < 0 || control is > 2 and < 0x80) throw Corrupt("chunk");
                bool compressed = control >= 0x80;
                if (src.Length - at < (compressed ? 4 : 2)) throw Corrupt("unexpected end");
                int size = ((src[at] << 8) | src[at + 1]) + 1;
                at += 2;
                if (!compressed)
                {
                    if (size > src.Length - at || size > dst.Length - written) throw Corrupt("chunk size");
                    src.Slice(at, size).CopyTo(dst[written..]);
                    at += size;
                    written += size;
                    continue;
                }
                size += (control & 0x1F) << 16;
                int packed = ((src[at] << 8) | src[at + 1]) + 1;
                at += 2;
                if (control >= 0xC0)
                {
                    if (at >= src.Length) throw Corrupt("unexpected end");
                    SetProperties(src[at++]);
                    needProperties = false;
                }
                if (needProperties) throw Corrupt("chunk");
                if (control >= 0xA0) { ResetState(); needState = false; }
                if (needState || packed > src.Length - at || size > dst.Length - written) throw Corrupt("chunk size");
                DecodeChunk(src.Slice(at, packed), dst[dictionary..(written + size)], written - dictionary);
                at += packed;
                written += size;
            }
        }

        private void SetProperties(int value)
        {
            if (value >= 9 * 5 * 5) throw Corrupt("properties");
            _lc = value % 9;
            int lp = value / 9 % 5, pb = value / 45;
            if (_lc + lp > 4) throw Corrupt("properties");
            _lpMask = (1 << lp) - 1;
            _pbMask = (1 << pb) - 1;
        }

        private void ResetState()
        {
            foreach (var probabilities in new[] { _literal, _isMatch, _isRep0Long, _isRep, _isRepG0, _isRepG1, _isRepG2, _posSlot, _posSpecial, _align })
                probabilities.AsSpan().Fill(ProbInit);
            _matchLength.Reset();
            _repLength.Reset();
            _state = 0;
            _rep0 = _rep1 = _rep2 = _rep3 = 0;
        }

        /// <summary>Bir LZMA parçası: <paramref name="dst"/> sözlüğün başından bu parçanın sonuna dek; açılacak yer <paramref name="position"/>'dan başlar.</summary>
        private void DecodeChunk(ReadOnlySpan<byte> src, Span<byte> dst, int position)
        {
            var rc = new RangeDecoder(src);
            int state = _state;
            uint rep0 = _rep0, rep1 = _rep1, rep2 = _rep2, rep3 = _rep3;
            while (position < dst.Length)
            {
                int posState = position & _pbMask;
                if (rc.Bit(ref _isMatch[(state << 4) + posState]) == 0)
                {
                    int previous = position > 0 ? dst[position - 1] : 0;
                    var probabilities = _literal.AsSpan(0x300 * (((position & _lpMask) << _lc) + (previous >> (8 - _lc))), 0x300);
                    int symbol = 1;
                    if (state >= 7)
                    {
                        // Eşleşmeden sonraki sabit bayt: rep0'daki bayt ilk bitlerin tahminidir
                        int match = dst[position - (int)rep0 - 1], offset = 0x100;
                        while (symbol < 0x100)
                        {
                            match <<= 1;
                            int matchBit = match & offset;
                            int bit = rc.Bit(ref probabilities[offset + matchBit + symbol]);
                            symbol = (symbol << 1) | bit;
                            offset = bit != 0 ? offset & matchBit : offset & ~matchBit;
                        }
                    }
                    else
                    {
                        while (symbol < 0x100) symbol = (symbol << 1) | rc.Bit(ref probabilities[symbol]);
                    }
                    dst[position++] = (byte)symbol;
                    state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                    continue;
                }

                int length;
                if (rc.Bit(ref _isRep[state]) != 0)
                {
                    if (rc.Bit(ref _isRepG0[state]) == 0)
                    {
                        if (rc.Bit(ref _isRep0Long[(state << 4) + posState]) == 0)
                        {
                            if (rep0 >= (uint)position) throw Corrupt("distance");
                            dst[position] = dst[position - (int)rep0 - 1];
                            position++;
                            state = state < 7 ? 9 : 11;
                            continue;
                        }
                    }
                    else
                    {
                        uint distance;
                        if (rc.Bit(ref _isRepG1[state]) == 0) distance = rep1;
                        else
                        {
                            if (rc.Bit(ref _isRepG2[state]) == 0) distance = rep2;
                            else (distance, rep3) = (rep3, rep2);
                            rep2 = rep1;
                        }
                        rep1 = rep0;
                        rep0 = distance;
                    }
                    length = DecodeLength(ref rc, _repLength, posState);
                    state = state < 7 ? 8 : 11;
                }
                else
                {
                    rep3 = rep2;
                    rep2 = rep1;
                    rep1 = rep0;
                    length = DecodeLength(ref rc, _matchLength, posState);
                    state = state < 7 ? 7 : 10;
                    rep0 = DecodeDistance(ref rc, length);
                }

                length += MatchMinLength;
                if (rep0 >= (uint)position) throw Corrupt("distance");
                if (length > dst.Length - position) throw Corrupt("match beyond chunk");
                int from = position - (int)rep0 - 1;
                if (rep0 + 1 >= (uint)length)
                {
                    dst.Slice(from, length).CopyTo(dst[position..]);
                    position += length;
                }
                else if (rep0 == 0)
                {
                    dst.Slice(position, length).Fill(dst[from]);
                    position += length;
                }
                else
                {
                    for (int end = position + length; position < end;) dst[position++] = dst[from++];
                }
            }
            if (!rc.IsFinished()) throw Corrupt("chunk end");
            (_state, _rep0, _rep1, _rep2, _rep3) = (state, rep0, rep1, rep2, rep3);
        }

        private static int DecodeLength(ref RangeDecoder rc, LengthCoder coder, int posState)
        {
            if (rc.Bit(ref coder.Choice[0]) == 0) return rc.Tree(coder.Low.AsSpan(posState << 3, 8), 3);
            if (rc.Bit(ref coder.Choice[1]) == 0) return 8 + rc.Tree(coder.Mid.AsSpan(posState << 3, 8), 3);
            return 16 + rc.Tree(coder.High, 8);
        }

        private uint DecodeDistance(ref RangeDecoder rc, int length)
        {
            int slot = rc.Tree(_posSlot.AsSpan(Math.Min(length, 3) << 6, 64), 6);
            if (slot < 4) return (uint)slot;
            int footer = (slot >> 1) - 1;
            uint distance = (2u | (uint)(slot & 1)) << footer;
            if (slot < EndPosModel) return distance + rc.ReverseTree(_posSpecial.AsSpan((int)distance - slot), footer);
            distance += rc.Direct(footer - AlignBits) << AlignBits;
            return distance + rc.ReverseTree(_align, AlignBits);
        }
    }

    /// <summary>LZMA aralık çözücüsü. Parçanın sonundan öteye okuma hatadır.</summary>
    private ref struct RangeDecoder
    {
        private const uint Top = 1u << 24;
        private readonly ReadOnlySpan<byte> _src;
        private int _position;
        private uint _range, _code;

        public RangeDecoder(ReadOnlySpan<byte> src)
        {
            if (src.Length < 5 || src[0] != 0) throw Corrupt("chunk start");
            _src = src;
            _range = uint.MaxValue;
            _code = BinaryPrimitives.ReadUInt32BigEndian(src[1..]);
            _position = 5;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Normalize()
        {
            if (_range >= Top) return;
            if ((uint)_position >= (uint)_src.Length) Truncated();
            _range <<= 8;
            _code = (_code << 8) | _src[_position++];
        }

        private static void Truncated() => throw Corrupt("unexpected end");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Bit(ref ushort probability)
        {
            Normalize();
            uint p = probability, bound = (_range >> 11) * p;
            if (_code < bound)
            {
                _range = bound;
                probability = (ushort)(p + ((2048 - p) >> 5));
                return 0;
            }
            _range -= bound;
            _code -= bound;
            probability = (ushort)(p - (p >> 5));
            return 1;
        }

        public int Tree(Span<ushort> probabilities, int bits)
        {
            int node = 1;
            for (int i = 0; i < bits; i++) node = (node << 1) | Bit(ref probabilities[node]);
            return node - (1 << bits);
        }

        public uint ReverseTree(Span<ushort> probabilities, int bits)
        {
            int node = 1;
            uint value = 0;
            for (int i = 0; i < bits; i++)
            {
                int bit = Bit(ref probabilities[node]);
                node = (node << 1) | bit;
                value |= (uint)bit << i;
            }
            return value;
        }

        public uint Direct(int bits)
        {
            uint value = 0;
            for (; bits > 0; bits--)
            {
                Normalize();
                _range >>= 1;
                uint bit = _code >= _range ? 1u : 0;
                if (bit != 0) _code -= _range;
                value = (value << 1) | bit;
            }
            return value;
        }

        /// <summary>Parça tam bitmeli: bütün baytlar okunmuş, kod sıfır.</summary>
        public bool IsFinished()
        {
            Normalize();
            return _code == 0 && _position == _src.Length;
        }
    }
}
