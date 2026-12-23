using System.Buffers.Binary;
using System.IO.Compression;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Compression;

/// <summary>
/// macOS dosya sistemi sıkıştırması (decmpfs). Sıkıştırılmış bir dosyanın verisi "com.apple.decmpfs" özniteliğindedir:
/// 16 baytlık başlık ('cmpf', tür, açılmış boyut) ve küçük dosyalarda doğrudan sıkıştırılmış veri. Büyük dosyalarda veri
/// "com.apple.ResourceFork" özniteliğinde, her biri 64 KiB'a açılan bloklar halinde durur.
/// Türler: 1 ve 9 sıkıştırılmamış, 3/4 zlib, 7/8 LZVN, 10 sıkıştırılmamış (kaynak çatalı), 11/12 LZFSE, 13/14 LZBITMAP.
/// Tek sayılı (ve 1) türler öznitelikte, çift sayılılar kaynak çatalında saklanır.
/// 0x80000001 (dosya) ve 0x80000002 (paket): içerik diskte değil, yalnız bulutta (xnu bsd/sys/decmpfs.h).
/// </summary>
public static class Decmpfs
{
    public const string AttrName = "com.apple.decmpfs";
    public const string ResourceForkName = "com.apple.ResourceFork";
    public const uint Magic = 0x636D7066; // 'cmpf' (little-endian saklanır)
    public const int HeaderSize = 16;
    public const int BlockSize = 65536;

    /// <summary>Bellekte tamamen açılan öznitelik içi verinin üst sınırı.</summary>
    private const long MaxInlineSize = 64L * 1024 * 1024;

    public readonly record struct Header(uint Type, ulong UncompressedSize);

    public static Header ParseHeader(ReadOnlySpan<byte> attr)
    {
        if (attr.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(attr) != Magic)
            throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.InvalidHeader"));
        return new Header(BinaryPrimitives.ReadUInt32LittleEndian(attr[4..]), BinaryPrimitives.ReadUInt64LittleEndian(attr[8..]));
    }

    public static string TypeName(uint type) => type switch
    {
        1 or 9 or 10 => CoreText.T("Decmpfs.TypeUncompressed"),
        3 or 4 => "zlib",
        7 or 8 => "LZVN",
        11 or 12 => "LZFSE",
        5 => CoreText.T("Decmpfs.TypeDeduplicated"),
        13 or 14 => "LZBITMAP",
        _ => CoreText.T("Decmpfs.TypeOther", type),
    };

    /// <summary>İçeriği okunabilen türler.</summary>
    internal static bool IsSupported(uint type) => CanRewrite(type) || type is 13 or 14;

    /// <summary>
    /// Yazılabilir sürücüde içeriği değiştirilebilen türler (ilk yazımda düz akışa çevrilir). LZBITMAP okunur ama yazılmaz: bu
    /// çevrim Mac'te doğrulanmadı.
    /// </summary>
    internal static bool CanRewrite(uint type) => type is 1 or 3 or 4 or 7 or 8 or 9 or 10 or 11 or 12;

    internal static bool IsInline(uint type) => type is 1 or 3 or 7 or 9 or 11 or 13;

    /// <summary>İçerik diskte değil (eski macOS sürümlerinin bulut dosyası işareti; yenisi SF_DATALESS).</summary>
    private static bool IsDataless(uint type) => type is 0x80000001 or 0x80000002;

    internal static ApfsException Unsupported(uint type) =>
        new(ApfsErrorCode.Unsupported, CoreText.T("Decmpfs.UnsupportedType", TypeName(type)));

    /// <summary>Sıkıştırılmış dosyanın okuyucusunu açar.</summary>
    public static IDataReader Open(IFileVolume volume, Inode inode)
    {
        var attr = volume.ReadXattr(inode.Id, AttrName)
            ?? throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.NoCompressionInfo"));
        var h = ParseHeader(attr);
        if (IsDataless(h.Type)) throw ApfsException.ContentNotOnDisk();
        if (!IsSupported(h.Type)) throw Unsupported(h.Type);
        // Tek boy kaynağı: görünen boy (GetFileSize) inode'dakini alır; okuyucu başlıktakiyle çalışır. İkisi ayrıysa kopya sessizce
        // kısa ya da sıfırla uzun kalırdı → çelişki bozukluktur.
        if (inode.HasUncompressedSize && inode.UncompressedSize != h.UncompressedSize)
            throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.SizeMismatch", inode.UncompressedSize, h.UncompressedSize));
        if (IsInline(h.Type)) return new MemoryDataReader(DecodeInline(h, attr));
        var fork = volume.OpenXattrStream(inode.Id, ResourceForkName)
            ?? throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.ResourceForkMissing"));
        return new ResourceForkReader(h, fork);
    }

    /// <summary>
    /// Öznitelik içi veriyi açar. Başlıktaki boy ayırmadan ÖNCE veriyle sınanır: verinin açılabileceği en çok bayttan büyükse
    /// bozuktur (birkaç yüz baytlık öznitelik 64 MiB ayırtmasın).
    /// </summary>
    internal static byte[] DecodeInline(Header h, ReadOnlySpan<byte> attr)
    {
        var src = attr[HeaderSize..];
        if (h.UncompressedSize > InlineCapacity(h.Type, src, h.UncompressedSize))
            throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.InlineSizeExceedsData", h.UncompressedSize, src.Length));
        if (h.UncompressedSize > MaxInlineSize)
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Decmpfs.InlineTooLarge", h.UncompressedSize));
        var data = new byte[h.UncompressedSize];
        DecodeChunk(h.Type, src, data);
        return data;
    }

    /// <summary>
    /// <paramref name="src"/>'nin <see cref="DecodeChunk"/> ile açılabileceği en çok bayt (yalnız üst sınır; gerçek çözme yine
    /// tam boyu ister). Sıkıştırılmamış işaretli veri kendi boyu; deflate en çok 1032:1 (2 bitte 258 bayt); LZVN en çok 271 bayt / 2
    /// baytlık işlem; LZFSE ve LZBITMAP bloklarının başlıkları açılmış boylarını söyler (toplamları, çözmeden).
    /// </summary>
    internal static ulong InlineCapacity(uint type, ReadOnlySpan<byte> src, ulong size)
    {
        ulong n = (ulong)src.Length;
        if (n == 0) return 0;
        return type switch
        {
            1 or 9 => n,
            3 => (src[0] & 0x0F) == 0x0F ? n - 1 : n * 1032,
            7 => src[0] == 0x06 ? n - 1 : n * 136,
            11 => n - 1 == size && src[0] != (byte)'b' ? n - 1 : Lzfse.DeclaredSize(src),
            13 => src[0] == 0xFF ? n - 1 : Lzbitmap.DeclaredSize(src),
            _ => 0,
        };
    }

    /// <summary>
    /// Bir parçayı (öznitelik içi veri veya kaynak çatalı bloğu) tam olarak <paramref name="output"/> uzunluğunda açar.
    /// Sıkıştırılmamış işaretleri: zlib için ilk baytın alt dört biti 0xF, LZVN için 0x06, kopyalama için 0xCC,
    /// LZBITMAP için 0xFF (macOS 27.3'te 256 ilk bayt denenerek ölçüldü).
    /// </summary>
    internal static void DecodeChunk(uint type, ReadOnlySpan<byte> src, Span<byte> output)
    {
        if (output.IsEmpty) return;
        if (src.IsEmpty) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.Empty"));
        switch (type)
        {
            case 1:
                CopyExact(src, output);
                return;
            case 9 or 10:
                CopyExact(src[0] == 0xCC && src.Length == output.Length + 1 ? src[1..] : src, output);
                return;
            case 3 or 4:
                if ((src[0] & 0x0F) == 0x0F) { CopyExact(src[1..], output); return; }
                Inflate(src, output);
                return;
            case 7 or 8:
                if (src[0] == 0x06) { CopyExact(src[1..], output); return; }
                if (Lzvn.Decode(src, output) != output.Length)
                    throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.LzvnShort"));
                return;
            case 11 or 12:
                if (src.Length == output.Length + 1 && src[0] != (byte)'b') { CopyExact(src[1..], output); return; }
                if (Lzfse.Decode(src, output) != output.Length)
                    throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.LzfseShort"));
                return;
            case 13 or 14:
                if (src[0] == 0xFF) { CopyExact(src[1..], output); return; }
                if (Lzbitmap.Decode(src, output) != output.Length)
                    throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.LzbitmapShort"));
                return;
            default:
                throw Unsupported(type);
        }
    }

    private static void CopyExact(ReadOnlySpan<byte> src, Span<byte> output)
    {
        if (src.Length < output.Length) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.UncompressedShort"));
        src[..output.Length].CopyTo(output);
    }

    /// <summary>
    /// zlib akışını açar. Başlık doğrulanıp atlanır ve ham deflate çözülür; Adler-32 sağlaması zorunlu tutulmaz
    /// (bazı Apple dosyalarında bulunmadığı biliniyor).
    /// </summary>
    private static void Inflate(ReadOnlySpan<byte> src, Span<byte> output)
    {
        if (src.Length < 2 || (src[0] & 0x0F) != 8 || ((src[0] << 8) | src[1]) % 31 != 0)
            throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Zlib.InvalidHeader"));
        using var ms = new MemoryStream(src[2..].ToArray(), writable: false);
        using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
        int done = 0;
        try
        {
            while (done < output.Length)
            {
                int n = deflate.Read(output[done..]);
                if (n == 0) break;
                done += n;
            }
        }
        catch (InvalidDataException e)
        {
            throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Zlib.Corrupt", e.Message), e);
        }
        if (done != output.Length) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Zlib.Short"));
    }

    private sealed class MemoryDataReader(byte[] data) : IDataReader
    {
        public ulong Length => (ulong)data.Length;

        public int Read(ulong offset, Span<byte> buffer)
        {
            if (offset >= (ulong)data.Length) return 0;
            int n = (int)Math.Min((ulong)buffer.Length, (ulong)data.Length - offset);
            data.AsSpan((int)offset, n).CopyTo(buffer);
            return n;
        }
    }

    /// <summary>
    /// Kaynak çatalındaki 64 KiB'lık blokları gerektikçe açar. Blok tablosu ilk açılışta okunur ve doğrulanır;
    /// açılan son birkaç blok önbellekte tutulur (sıralı okumada her blok bir kez açılır).
    /// </summary>
    private sealed class ResourceForkReader : IDataReader
    {
        private readonly uint _type;
        private readonly IDataReader _fork;
        private readonly (long Offset, int Size)[] _blocks;
        private readonly LruCache<int, byte[]> _cache = new(8);
        private readonly ulong _available;

        public ResourceForkReader(Header h, IDataReader fork)
        {
            _type = h.Type;
            _fork = fork;
            Length = h.UncompressedSize;
            // Yukarı yuvarlama taşmasız (boy + 65535, 2^64 − 65535 üstünde sarıp blok sayısını 0 yapıyordu)
            ulong numBlocks = h.UncompressedSize / BlockSize + (h.UncompressedSize % BlockSize == 0 ? 0UL : 1UL);
            if (numBlocks > 1 << 26) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.InvalidFileSize"));
            // Çatalın gerçekten ayrılmış kısmı: tablo ve bloklar onun içinde olmalı (diskteki boy yüzünden büyük ayırma yok)
            ulong available = fork is FileDataReader f ? Math.Min(fork.Length, f.CoveredLength) : fork.Length;
            _available = available;
            _blocks = h.Type == 4 ? ReadZlibTable(fork, (int)numBlocks, available) : ReadOffsetTable(fork, (int)numBlocks, available);
        }

        public ulong Length { get; }

        /// <summary>zlib kaynak çatalı: klasik kaynak çatalı başlığı (big-endian), 0x100'de blok tablosu.</summary>
        private static (long, int)[] ReadZlibTable(IDataReader fork, int numBlocks, ulong available)
        {
            var head = ReadFork(fork, 0, 0x108, available);
            uint dataOffset = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (dataOffset != 0x100) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Zlib.InvalidForkHeader"));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x104));
            if (count != numBlocks) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Zlib.BlockCountMismatch"));
            var table = ReadFork(fork, 0x108, checked(numBlocks * 8), available);
            var result = new (long, int)[numBlocks];
            for (int i = 0; i < numBlocks; i++)
            {
                uint off = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 8));
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 8 + 4));
                result[i] = Validate(available, 0x104L + off, size);
            }
            return result;
        }

        /// <summary>LZVN/LZFSE/kopya kaynak çatalı: (blok sayısı + 1) adet u32 ofset, son ofset çatalın sonu.</summary>
        private static (long, int)[] ReadOffsetTable(IDataReader fork, int numBlocks, ulong available)
        {
            var table = ReadFork(fork, 0, checked((numBlocks + 1) * 4), available);
            var result = new (long, int)[numBlocks];
            uint prev = BinaryPrimitives.ReadUInt32LittleEndian(table);
            if (prev != (uint)(numBlocks + 1) * 4) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.InvalidBlockTable"));
            for (int i = 0; i < numBlocks; i++)
            {
                uint next = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan((i + 1) * 4));
                if (next < prev) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.BlockTableUnordered"));
                result[i] = Validate(available, prev, next - prev);
                prev = next;
            }
            return result;
        }

        private static (long, int) Validate(ulong available, long offset, uint size)
        {
            if (size == 0 || size > BlockSize * 2 || offset < 0 || (ulong)offset + size > available)
                throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.BlockOutsideFork"));
            return (offset, (int)size);
        }

        private static byte[] ReadFork(IDataReader fork, long offset, int length, ulong available)
        {
            // Bozuk bir tablo boyutu yüzünden büyük bellek ayrılmasın (64 MiB ≈ 16 milyon blok ≈ 1 TB'lık dosya; ve çatalın ayrılan kısmı)
            if (length < 0 || length > 64 * 1024 * 1024 || (ulong)offset + (ulong)length > available)
                throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.ForkShort"));
            var buf = new byte[length];
            if (fork.Read((ulong)offset, buf) != length) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Decmpfs.ForkUnreadable"));
            return buf;
        }

        private byte[] GetBlock(int index) => _cache.GetOrAdd(index, i =>
        {
            var (off, size) = _blocks[i];
            int outLen = (int)Math.Min(BlockSize, Length - (ulong)i * BlockSize);
            var output = new byte[outLen];
            DecodeChunk(_type, ReadFork(_fork, off, size, _available), output);
            return output;
        });

        public int Read(ulong offset, Span<byte> buffer)
        {
            if (offset >= Length) return 0;
            int toRead = (int)Math.Min((ulong)buffer.Length, Length - offset);
            int done = 0;
            while (done < toRead)
            {
                ulong pos = offset + (ulong)done;
                int index = (int)(pos / BlockSize);
                int within = (int)(pos % BlockSize);
                var block = GetBlock(index);
                int n = Math.Min(block.Length - within, toRead - done);
                block.AsSpan(within, n).CopyTo(buffer[done..]);
                done += n;
            }
            return toRead;
        }
    }
}
