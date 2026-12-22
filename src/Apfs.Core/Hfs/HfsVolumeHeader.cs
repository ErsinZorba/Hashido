using Apfs.Util;

namespace Apfs.Hfs;

/// <summary>HFS+ birim başlığındaki bir çatalın tanımı (HFSPlusForkData): mantıksal boy, blok sayısı ve ilk 8 parça.</summary>
internal sealed record HfsForkData(ulong LogicalSize, uint TotalBlocks, HfsExtent[] Extents)
{
    public const int Size = 80;

    public static HfsForkData Parse(ReadOnlySpan<byte> s, int off) =>
        new(Be.U64(s, off), Be.U32(s, off + 12), HfsExtent.ParseRecord(s, off + 16));
}

/// <summary>Ardışık ayırma blokları.</summary>
internal readonly record struct HfsExtent(uint StartBlock, uint BlockCount)
{
    public const int PerRecord = 8;

    /// <summary>8'li parça kaydı; boyu 0 olan ilk parçada biter.</summary>
    public static HfsExtent[] ParseRecord(ReadOnlySpan<byte> s, int off)
    {
        var list = new List<HfsExtent>(PerRecord);
        for (int i = 0; i < PerRecord; i++)
        {
            var e = new HfsExtent(Be.U32(s, off + i * 8), Be.U32(s, off + i * 8 + 4));
            if (e.BlockCount == 0) break;
            list.Add(e);
        }
        return list.ToArray();
    }
}

/// <summary>
/// HFS+ birim başlığı (Apple TN1150 "Volume Header"): birimin 1024. baytında, bütün sayılar büyük sonlu. "H+" sürüm 4 (HFS+) ya da
/// "HX" sürüm 5 (HFSX). Eski Mac OS'un açabilmesi için birim bir HFS sarmalayıcısının ("BD") içinde olabilir.
/// </summary>
internal sealed class HfsVolumeHeader
{
    public const int Offset = 1024;
    public const int Size = 512;

    /// <summary>Birimi en son günlüğü tutan bir macOS bağlamış (kHFSJMountVersion).</summary>
    public const uint JournaledMountVersion = 0x4846534A; // 'HFSJ'
    private const uint AttrUnmounted = 1u << 8, AttrInconsistent = 1u << 11, AttrJournaled = 1u << 13;

    public bool IsHfsx { get; private init; }
    public uint Attributes { get; private init; }
    public uint LastMountedVersion { get; private init; }
    public uint JournalInfoBlock { get; private init; }
    public uint CreateDate { get; private init; }
    public uint ModifyDate { get; private init; }
    public uint FileCount { get; private init; }
    public uint FolderCount { get; private init; }
    public uint BlockSize { get; private init; }
    public uint TotalBlocks { get; private init; }
    public uint FreeBlocks { get; private init; }
    /// <summary>Birimin 64 bit kimliği (finderInfo[6..7]); hiç verilmemişse 0.</summary>
    public ulong VolumeId { get; private init; }
    public required HfsForkData ExtentsFile { get; init; }
    public required HfsForkData CatalogFile { get; init; }
    public required HfsForkData AttributesFile { get; init; }

    public bool IsJournaled => (Attributes & AttrJournaled) != 0;
    public bool WasUnmounted => (Attributes & AttrUnmounted) != 0 && (Attributes & AttrInconsistent) == 0;

    /// <summary>Başlık HFS+/HFSX mi: "H+" 4 ya da "HX" 5.</summary>
    public static bool IsSignature(ReadOnlySpan<byte> s) =>
        s.Length >= 4 && s[0] == (byte)'H' && s[2] == 0 && (s[1] == (byte)'+' && s[3] == 4 || s[1] == (byte)'X' && s[3] == 5);

    /// <summary>İçinde HFS+ birimi taşıyan HFS sarmalayıcısı mı ("BD", gömülü imza "H+").</summary>
    public static bool IsWrapper(ReadOnlySpan<byte> s) =>
        IsPlainHfs(s) && s.Length >= 130 && s[124] == (byte)'H' && s[125] == (byte)'+';

    /// <summary>Düz HFS (1998 öncesi) imzası.</summary>
    public static bool IsPlainHfs(ReadOnlySpan<byte> s) => s.Length >= 2 && s[0] == (byte)'B' && s[1] == (byte)'D';

    /// <summary>Sarmalayıcının içindeki HFS+ biriminin yeri (HFS'in Master Directory Block'undan), bölümün başına göre.</summary>
    public static (long Offset, long Length) EmbeddedVolume(ReadOnlySpan<byte> mdb)
    {
        long blockSize = Be.U32(mdb, 20);
        long offset = Be.U16(mdb, 28) * 512L + Be.U16(mdb, 126) * blockSize;
        return (offset, Be.U16(mdb, 128) * blockSize);
    }

    public static HfsVolumeHeader Parse(ReadOnlySpan<byte> s, long volumeLength)
    {
        if (!IsSignature(s))
            throw IsPlainHfs(s)
                ? new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Hfs.PlainHfs"))
                : ApfsException.Corrupt(CoreText.T("Hfs.NoSignature"));
        var h = new HfsVolumeHeader
        {
            IsHfsx = s[1] == (byte)'X',
            Attributes = Be.U32(s, 4),
            LastMountedVersion = Be.U32(s, 8),
            JournalInfoBlock = Be.U32(s, 12),
            CreateDate = Be.U32(s, 16),
            ModifyDate = Be.U32(s, 20),
            FileCount = Be.U32(s, 32),
            FolderCount = Be.U32(s, 36),
            BlockSize = Be.U32(s, 40),
            TotalBlocks = Be.U32(s, 44),
            FreeBlocks = Be.U32(s, 48),
            VolumeId = Be.U64(s, 104),
            ExtentsFile = HfsForkData.Parse(s, 192),
            CatalogFile = HfsForkData.Parse(s, 272),
            AttributesFile = HfsForkData.Parse(s, 352),
        };
        if (h.BlockSize < 512 || !System.Numerics.BitOperations.IsPow2(h.BlockSize))
            throw ApfsException.Corrupt(CoreText.T("Hfs.BlockSize", h.BlockSize));
        // Başlık birimin içinde; son blok yarım kalmış (kesilmiş) görüntü açılır, eksik yeri okuyan hata alır
        if (h.TotalBlocks == 0 || (ulong)h.TotalBlocks * h.BlockSize > long.MaxValue || Offset + Size > volumeLength)
            throw ApfsException.Corrupt(CoreText.T("Hfs.VolumeSize", h.TotalBlocks, h.BlockSize));
        return h;
    }
}
