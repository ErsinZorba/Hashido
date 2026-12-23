using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using Apfs.Compression;
using Apfs.IO;
using Apfs.Util;

namespace Apfs.Images;

/// <summary>
/// Mac'in DMG biçimi (UDIF): dosyanın sonundaki 512 baytlık "koly" altlığı XML içindekiler tablosunu, o da diskin hangi parçasının dosyanın
/// neresinde ve hangi sıkıştırmayla durduğunu söyler. Parça okununca açılır; son açılanlar bellekte tutulur. Dosya güvenilmez: her sınır
/// açılışta denetlenir; parçaların anlatmadığı yer sessizce sıfır sayılmaz.
/// </summary>
internal sealed class UdifDevice : IBlockDevice
{
    public const int TrailerSize = 512;
    private const int BlockTableHeader = 204, BlockTableEntry = 40;
    private const int MaxPlistSize = 128 << 20; // 256 KB'lık parçalarla ~550 GiB'lık disk
    private const long MaxChunkSize = 64 << 20;
    private const long CacheSize = 64 << 20;

    private enum Kind : byte { Zero, Raw, Adc, Zlib, Bzip2, Lzfse, Xz }

    /// <summary>Diskin [Start, Start + Length) aralığı, dosyanın [Offset, Offset + Size) aralığında.</summary>
    private readonly record struct Chunk(long Start, long Length, long Offset, long Size, Kind Kind)
    {
        public long End => Start + Length;
    }

    private readonly IBlockDevice _file;
    private readonly Chunk[] _chunks;
    private readonly LruCache<int, byte[]> _cache = new(CacheSize, d => d.Length);
    private readonly ConcurrentDictionary<int, Lazy<byte[]>> _pending = new();

    public long Length { get; }
    public int SectorSize => 512;

    /// <summary>Dosyanın son 512 baytı DMG altlığı mı?</summary>
    public static bool IsTrailer(ReadOnlySpan<byte> trailer) => trailer.StartsWith("koly"u8) && Be.U32(trailer, 8) == TrailerSize;

    /// <summary>Altlığı okunmuş DMG'yi açar; başarılıysa dosya döndürülen aygıtındır.</summary>
    public static IBlockDevice Open(IBlockDevice file, ReadOnlySpan<byte> trailer)
    {
        long dataOffset = Signed(Be.U64(trailer, 24)), dataSize = Signed(Be.U64(trailer, 32));
        ulong resourceSize = Be.U64(trailer, 48);
        long plistOffset = Signed(Be.U64(trailer, 216)), plistSize = Signed(Be.U64(trailer, 224));
        long sectors = Signed(Be.U64(trailer, 492));
        // Bir parçanın numarası 1'den başlar; tek dosyalık görüntüde numara ve sayı 0 ya da 1'dir
        if (Be.U32(trailer, 56) > 1 || Be.U32(trailer, 60) > 1) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.MultiPart"));
        if (plistSize == 0)
        {
            if (resourceSize != 0) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.OldFormat"));
            // Tablosu olmayan altlık: veri olduğu gibi durur
            if (dataSize == 0) dataSize = file.Length - TrailerSize - dataOffset;
            if (dataSize < 0 || dataSize > file.Length - TrailerSize - dataOffset) throw Corrupt("data fork");
            return new OffsetDevice(file, dataOffset, dataSize, ownsInner: true);
        }
        if (plistOffset > file.Length - plistSize) throw Corrupt("property list");
        if (plistSize > MaxPlistSize) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Image.DmgTableSize", plistSize >> 20));
        const long MaxSectors = long.MaxValue / 512;
        if (sectors > MaxSectors) throw Corrupt("sector count");
        var xml = new byte[plistSize];
        file.Read(plistOffset, xml);
        // Linux'ta DMG yapan araç (libdmg-hfsplus) bölüm tablosuz diskte boyu yazmaz: disk son parçanın bittiği yere dektir
        var chunks = ReadTable(Plist.Parse(xml), dataOffset, file.Length, sectors == 0 ? MaxSectors : sectors);
        if (sectors == 0 && chunks.Length == 0) throw Corrupt("sector count");
        return new UdifDevice(file, chunks, sectors == 0 ? chunks[^1].End : sectors * 512);
    }

    private UdifDevice(IBlockDevice file, Chunk[] chunks, long length)
    {
        _file = file;
        _chunks = chunks;
        Length = length;
    }

    /// <summary>Bütün bölüm tablolarının parçaları, diskteki yerlerine göre sıralı; çakışan ya da taşan parça bozuktur.</summary>
    private static Chunk[] ReadTable(Dictionary<string, object> plist, long dataOffset, long fileLength, long sectors)
    {
        if (plist.GetValueOrDefault("resource-fork") is not Dictionary<string, object> fork || fork.GetValueOrDefault("blkx") is not List<object> tables)
            throw Corrupt("blkx");
        var chunks = new List<Chunk>();
        foreach (var entry in tables)
        {
            if (entry is not Dictionary<string, object> d || d.GetValueOrDefault("Data") is not byte[] table
                || table.Length < BlockTableHeader || !table.AsSpan().StartsWith("mish"u8)) throw Corrupt("mish");
            ulong tableStart = Be.U64(table, 8), tableOffset = Be.U64(table, 24);
            uint count = Be.U32(table, 200);
            if (count > (uint)(table.Length - BlockTableHeader) / BlockTableEntry) throw Corrupt("mish");
            for (int i = 0; i < count; i++)
            {
                var e = table.AsSpan(BlockTableHeader + i * BlockTableEntry, BlockTableEntry);
                uint type = Be.U32(e, 0);
                if (type == 0xFFFFFFFF) break; // tablonun sonu
                if (type == 0x7FFFFFFE) continue; // açıklama
                ulong start = Be.U64(e, 8), length = Be.U64(e, 16), offset = Be.U64(e, 24), size = Be.U64(e, 32);
                if (length == 0) continue;
                var kind = type switch
                {
                    0 or 2 => Kind.Zero,
                    1 => Kind.Raw,
                    0x80000004 => Kind.Adc,
                    0x80000005 => Kind.Zlib,
                    0x80000006 => Kind.Bzip2,
                    0x80000007 => Kind.Lzfse,
                    0x80000008 => Kind.Xz,
                    _ => throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Image.ChunkType", $"0x{type:X8}")),
                };
                ulong limit = (ulong)sectors;
                if (tableStart > limit || start > limit - tableStart || length > limit - tableStart - start) throw Corrupt("sector range");
                long at = 0;
                if (kind != Kind.Zero)
                {
                    ulong file = (ulong)fileLength, data = (ulong)dataOffset;
                    if (data > file || tableOffset > file - data || offset > file - data - tableOffset || size > file - data - tableOffset - offset)
                        throw Corrupt("data range");
                    if (kind == Kind.Raw ? size != length * 512 : length * 512 > MaxChunkSize || size > MaxChunkSize) throw Corrupt("chunk size");
                    at = (long)(data + tableOffset + offset);
                }
                chunks.Add(new Chunk((long)(tableStart + start) * 512, (long)length * 512, at, (long)size, kind));
            }
        }
        var sorted = chunks.ToArray();
        Array.Sort(sorted, (a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < sorted.Length; i++)
            if (sorted[i].Start < sorted[i - 1].End) throw Corrupt("overlap");
        return sorted;
    }

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > Length - buffer.Length)
            throw ApfsException.Corrupt(CoreText.T("Io.ReadOutsideDevice", offset, buffer.Length));
        for (int index = Find(offset); !buffer.IsEmpty; index++)
        {
            if (index < 0 || index >= _chunks.Length || offset < _chunks[index].Start || offset >= _chunks[index].End)
                throw ApfsException.Corrupt(CoreText.T("Image.NotDescribed", offset));
            var chunk = _chunks[index];
            long inside = offset - chunk.Start;
            var part = buffer[..(int)Math.Min(buffer.Length, chunk.Length - inside)];
            if (chunk.Kind == Kind.Zero) part.Clear();
            else if (chunk.Kind == Kind.Raw) _file.Read(chunk.Offset + inside, part);
            else Decoded(index).AsSpan((int)inside, part.Length).CopyTo(part);
            offset += part.Length;
            buffer = buffer[part.Length..];
        }
    }

    /// <summary><paramref name="offset"/>'te ya da öncesinde başlayan son parça; yoksa -1.</summary>
    private int Find(long offset)
    {
        int low = 0, high = _chunks.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            if (_chunks[middle].Start <= offset) low = middle + 1;
            else high = middle - 1;
        }
        return high;
    }

    /// <summary>Parçanın açılmış hâli. Aynı parçayı aynı anda isteyenler tek çözmeyi bekler (sıralı okumada iki istek aynı parçaya düşer).</summary>
    private byte[] Decoded(int index)
    {
        if (_cache.TryGet(index, out var cached)) return cached;
        var pending = _pending.GetOrAdd(index, i => new Lazy<byte[]>(() => Decode(_chunks[i])));
        try
        {
            var data = pending.Value;
            _cache.Add(index, data);
            return data;
        }
        finally { _pending.TryRemove(new(index, pending)); }
    }

    private byte[] Decode(Chunk chunk)
    {
        var packed = ArrayPool<byte>.Shared.Rent((int)chunk.Size);
        try
        {
            var src = packed.AsSpan(0, (int)chunk.Size);
            _file.Read(chunk.Offset, src);
            var data = new byte[chunk.Length];
            int written = chunk.Kind switch
            {
                Kind.Adc => Adc.Decode(src, data),
                Kind.Zlib => Inflate(packed, src.Length, data),
                Kind.Bzip2 => Bzip2.Decode(src, data),
                Kind.Lzfse => Lzfse.Decode(src, data),
                _ => Xz.Decode(src, data),
            };
            return written == data.Length ? data : throw Corrupt("chunk length");
        }
        finally { ArrayPool<byte>.Shared.Return(packed); }
    }

    /// <summary>zlib akışı, sağlamasıyla (Adler-32 akışın sonu okununca denetlenir).</summary>
    private static int Inflate(byte[] packed, int size, Span<byte> data)
    {
        try
        {
            using var zlib = new ZLibStream(new MemoryStream(packed, 0, size, writable: false), CompressionMode.Decompress);
            int written = zlib.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            Span<byte> more = stackalloc byte[1];
            return zlib.Read(more) == 0 ? written : throw Corrupt("chunk length");
        }
        catch (InvalidDataException e) { throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Zlib.Corrupt", e.Message), e); }
    }

    /// <summary>Dosyadaki 64 bit alan; işaretli sayıya sığmayan değer sınır denetimlerinde her zaman düşsün.</summary>
    private static long Signed(ulong value) => value <= long.MaxValue ? (long)value : throw Corrupt("trailer");

    private static ApfsException Corrupt(string what) => ApfsException.Corrupt(CoreText.T("Image.DmgInvalid", what));

    public void Dispose()
    {
        _cache.Clear();
        _file.Dispose();
    }
}
