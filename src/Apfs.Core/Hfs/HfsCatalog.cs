using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Hfs;

/// <summary>Katalog ağacının kayıtlarını çözen saf işlevler (Apple TN1150 "Catalog File").</summary>
internal static class HfsCatalog
{
    public const ushort FolderRecord = 1, FileRecord = 2, FolderThread = 3, FileThread = 4;
    private const int FolderSize = 88, FileSize = 248;

    /// <summary>Kayıtta sert bağ zinciri var (kHFSHasLinkChainMask): klasör sert bağını Finder takma adından ayıran bayrak.</summary>
    private const ushort FlagHasLinkChain = 0x20;
    private const ushort FinderInvisible = 0x4000;
    private const uint TypeHardLink = 0x686C6E6B, CreatorHfsPlus = 0x6866732B; // 'hlnk', 'hfs+'
    private const uint TypeDirectoryAlias = 0x66647270, CreatorMacs = 0x4D414353; // 'fdrp', 'MACS'

    /// <summary>1904-01-01 → 1970-01-01 saniye.</summary>
    private const long MacEpoch = 2_082_844_800;

    public static long ToUnixNs(uint macSeconds) => macSeconds == 0 ? 0 : (macSeconds - MacEpoch) * 1_000_000_000;

    // Anahtar: üst klasörün kimliği (4), ad uzunluğu (2), ad (UTF-16 büyük sonlu)

    public static uint ParentId(ReadOnlySpan<byte> key) => Be.U32(key, 0);

    /// <summary>
    /// Kaydın adı, macOS'un yol gösterimiyle: diskteki "/" → ":" (HFS+ adında "/" serbest, ":" yasaktır), NUL → U+2400. Ad diskteki gibi
    /// (ayrıştırılmış) bırakılır.
    /// </summary>
    public static string ParseName(ReadOnlySpan<byte> s, int offset)
    {
        int length = Be.U16(s, offset);
        if (length > 255) throw ApfsException.Corrupt(CoreText.T("Hfs.CatalogRecord", "name"));
        var raw = Bin.Slice(s, offset + 2, length * 2);
        Span<char> name = stackalloc char[length];
        for (int i = 0; i < length; i++)
        {
            char c = (char)((raw[2 * i] << 8) | raw[2 * i + 1]);
            name[i] = c switch { '/' => ':', '\0' => '\u2400', _ => c };
        }
        return new string(name);
    }

    public static ushort RecordType(ReadOnlySpan<byte> value) => Be.U16(value, 0);
    public static uint ObjectId(ReadOnlySpan<byte> value) => Be.U32(value, 8);
    private static ushort Flags(ReadOnlySpan<byte> value) => Be.U16(value, 2);
    /// <summary>bsdInfo.special: sert bağda hedefin numarası, hedefte bağ sayısı.</summary>
    public static uint Special(ReadOnlySpan<byte> value) => Be.U32(value, 44);
    private static uint FinderType(ReadOnlySpan<byte> value) => Be.U32(value, 48);
    private static uint FinderCreator(ReadOnlySpan<byte> value) => Be.U32(value, 52);

    /// <summary>Kaydın türüne göre beklenen boyda olduğunu denetler.</summary>
    public static ReadOnlySpan<byte> Checked(ReadOnlySpan<byte> value)
    {
        int size = RecordType(value) switch { FolderRecord => FolderSize, FileRecord => FileSize, _ => throw Bad() };
        return value.Length >= size ? value : throw Bad();
        static ApfsException Bad() => ApfsException.Corrupt(CoreText.T("Hfs.CatalogRecord", "size"));
    }

    public static bool IsFileLink(ReadOnlySpan<byte> file) => FinderType(file) == TypeHardLink && FinderCreator(file) == CreatorHfsPlus;

    /// <summary>Klasör sert bağı (Time Machine). Aynı tür ve yaratıcıyı Finder'ın klasör takma adları da taşır: bayrak yoksa sıradan dosyadır.</summary>
    public static bool IsDirectoryLink(ReadOnlySpan<byte> file) =>
        FinderType(file) == TypeDirectoryAlias && FinderCreator(file) == CreatorMacs && (Flags(file) & FlagHasLinkChain) != 0;

    public static HfsForkData DataFork(ReadOnlySpan<byte> file) => HfsForkData.Parse(file, 88);
    public static HfsForkData ResourceFork(ReadOnlySpan<byte> file) => HfsForkData.Parse(file, 168);

    /// <summary>Klasör ya da dosya kaydından inode. Sert bağın hedefinde <paramref name="linked"/>: bağ sayısı kayıttan.</summary>
    public static Inode ToInode(ReadOnlySpan<byte> v, ulong parentId, uint blockSize, bool linked)
    {
        bool folder = RecordType(v) == FolderRecord;
        ushort mode = Be.U16(v, 42);
        // Kaydın türü esastır: klasör kaydı klasör; dosya kaydı klasör olamaz, kipi hiç yazılmamış (eski Mac OS) dosya sıradan dosyadır
        int kind = mode & Inode.ModeTypeMask;
        if (folder) kind = Inode.ModeDir;
        else if (kind is 0 or Inode.ModeDir) kind = Inode.ModeRegular;
        uint bsd = v[41] | (uint)v[40] << 16; // ownerFlags (UF_*), adminFlags (SF_*)
        if ((Be.U16(v, 56) & FinderInvisible) != 0) bsd |= Inode.BsdFlagHidden;
        var data = folder ? null : DataFork(v);
        return Inode.FromHfs(ObjectId(v), parentId, (ushort)(kind | mode & 0x0FFF), bsd, Be.U32(v, 32), Be.U32(v, 36),
            folder ? (int)Math.Min(Be.U32(v, 4), int.MaxValue) : linked ? (int)Math.Clamp(Special(v), 1, int.MaxValue) : 1,
            ToUnixNs(Be.U32(v, 12)), ToUnixNs(Be.U32(v, 16)), ToUnixNs(Be.U32(v, 20)), ToUnixNs(Be.U32(v, 24)),
            data?.LogicalSize ?? 0, (ulong)(data?.TotalBlocks ?? 0) * blockSize);
    }

    public static DirEntryType EntryType(Inode inode) => inode.IsDirectory ? DirEntryType.Directory
        : inode.IsSymlink ? DirEntryType.Symlink : inode.IsRegularFile ? DirEntryType.Regular : DirEntryType.Unknown;

    /// <summary>
    /// com.apple.FinderInfo (32 bayt), macOS'un gösterdiği gibi: iç alanlar (belge kimliği, eklenme tarihi, yazma sayacı) ve sembolik bağın
    /// tür/yaratıcısı sıfırlanır; hepsi sıfırsa öznitelik yoktur (null).
    /// </summary>
    public static byte[]? FinderInfo(ReadOnlySpan<byte> v, bool symlink)
    {
        var info = Bin.Slice(v, 48, 32).ToArray();
        info.AsSpan(16, 8).Clear();
        info.AsSpan(28, 4).Clear();
        if (symlink) info.AsSpan(0, 8).Clear();
        return info.AsSpan().ContainsAnyExcept((byte)0) ? info : null;
    }
}
