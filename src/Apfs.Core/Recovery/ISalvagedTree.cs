using Apfs.Volume;

namespace Apfs.Recovery;

/// <summary>Dosya ya da klasörün kaydı: kimliği ve üst klasörü.</summary>
internal readonly record struct SalvagedNode(ulong Id, ulong Parent, bool Directory, bool Old);

/// <summary>Kurtarılan kayıtların biçimden bağımsız görünümü (APFS, HFS+); klasör ağacını <see cref="RecoveredVolume"/> kurar.</summary>
internal interface ISalvagedTree : IDisposable
{
    /// <summary>Kayıtları bulunan yapraklardan okuyan birim (inode, içerik).</summary>
    IFileVolume Volume { get; }
    /// <summary>Kayıtların hepsi eski: en yeni olduğu kanıtlanamayan checkpoint, uygulanamamış günlük.</summary>
    bool AllOld { get; }
    /// <summary>Bir kısmı ağaçtan düşmüş (eski) yapraklardan.</summary>
    bool HasOld { get; }
    /// <summary>Kayıt kaybı oldu ya da eski kayıt eklendi: klasörlerden ulaşılamayan dosya olabilir.</summary>
    bool HasLosses { get; }
    /// <summary>Hiçbir listede görünmeyen dosyalar olabilir: yeri doldurulamayan aralık, çözülemeyen kayıt.</summary>
    bool RecordsLost { get; }
    /// <summary>Kimliğin kaydı kayıp bir aralığa düşüyor mu (yoksa kaydı olmayan dosya silinmiştir).</summary>
    bool RecordMayBeLost(ulong id);

    /// <summary>Kökten ulaşılmayan ama kayıp da sayılmayan iç klasörler.</summary>
    IReadOnlyList<ulong> InternalFolders { get; }
    IEnumerable<SalvagedNode> Nodes();
    IEnumerable<(DirEntry Entry, bool Old)> Entries(ulong folder);
    /// <summary>Sert bağ kaydının gösterdiği dosya ya da klasör; bağ değilse kendisi.</summary>
    ulong TargetOf(ulong id);
    /// <summary>Kimliğin kaydı eski mi; kaydı yoksa null.</summary>
    bool? RecordIsOld(ulong id);
    string? NameOf(ulong id);
    /// <summary>Kendi kaydı kaybolmuş klasörün başka yerde kalan üstü ve adı (HFS+ "thread" kaydı).</summary>
    (ulong Parent, string Name)? FolderPlace(ulong id);
    bool ListingMayBeIncomplete(ulong folder);
    /// <summary>Dosyanın içeriğini belirleyen kayıtlardan biri eski mi.</summary>
    bool ContentIsOld(ulong id);
    /// <summary>İçeriğin kaydı kayıp ya da disk dışını gösteren bölümleri, sıralı; o yerler sıfır değil, eksiktir.</summary>
    List<(ulong Start, ulong End)> Missing(Inode inode);
    /// <summary>Kaynak çatalının kaydı kayıp ya da disk dışını gösteren bölümleri, sıralı.</summary>
    List<(ulong Start, ulong End)> MissingFork(Inode inode);
    /// <summary>Dosyanın gerçek delikleri (hiç yazılmamış, sıfır okunan yerler), sıralı.</summary>
    List<(ulong Start, ulong End)> Holes(Inode inode);
}

/// <summary>Bellek bütçesi: tam denetiminkiyle aynı kural.</summary>
internal static class RecoveryMemory
{
    private static readonly AsyncLocal<long?> ForTest = new();
    internal static void SetForTest(long? bytes) => ForTest.Value = bytes;

    private static long Budget()
    {
        if (ForTest.Value is { } b) return b;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        var info = GC.GetGCMemoryInfo();
        long total = info.TotalAvailableMemoryBytes;
        return Math.Min(8L << 30, Math.Min(total / 4, Math.Max(0, total - info.MemoryLoadBytes) / 2));
    }

    public static void Require(long bytes)
    {
        long budget = Budget();
        if (bytes > budget) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Recovery.TooManyFiles", bytes >> 20, budget >> 20));
    }
}
