using System.Buffers.Binary;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Recovery;

/// <summary>
/// Bozuk HFS+ biriminden okuma (1.9.8): başlık okunamıyorsa sondaki yedeği, ağaçlar bozuksa bulunan yaprakları (<see cref="HfsNodes"/>). Günlükte
/// uygulanamayan değişiklik varsa diskteki kayıtların hangisinin güncel olduğu bilinemez: hepsi "eski kayıt" sayılır.
/// </summary>
internal sealed class HfsSalvage : ISalvagedTree
{
    private const uint RootId = 2, CatalogFileId = 4, AttributesFileId = 8;

    /// <summary>Dosya ya da klasör kaydının yeri (kimliğe göre sıralı dizide).</summary>
    private readonly record struct Row(uint Id, uint Parent, uint Node, ushort Record, bool Directory, bool Link, bool Old);

    private readonly HfsNodes _catalog, _extents;
    private readonly HfsNodes? _attributes;
    private readonly HfsVolume _volume;
    private readonly Row[] _rows;
    private readonly uint _fileLinks, _directoryLinks;
    private bool _badRecords; // çözülemeyen kayıt: dosyası hiçbir listede yok

    public IFileVolume Volume => _volume;
    public bool AllOld { get; }
    public bool HasOld => _catalog.Leaves.HasOld || _extents.Leaves.HasOld || _attributes is { Leaves.HasOld: true };
    public bool HasLosses => _catalog.Lossy;
    public bool RecordsLost => _catalog.Leaves.Gaps.Count > 0 || _catalog.Leaves.LostLater || !_catalog.IsProven || _badRecords;
    public bool RecordMayBeLost(ulong id) => false; // klasör girdisi kaydın kendisidir
    public List<(ulong Start, ulong End)> Holes(Inode inode) => []; // HFS+'ta delikli dosya yok
    public IReadOnlyList<ulong> InternalFolders => [];

    /// <param name="partition">Birimin bölümü (HFS sarmalayıcısı içinde olabilir).</param>
    public HfsSalvage(IBlockDevice partition)
    {
        var (offset, length) = Locate(partition);
        IBlockDevice raw = offset == 0 && length == partition.Length ? partition : new OffsetDevice(partition, offset, length);
        var primary = Header(raw, HfsVolumeHeader.Offset);
        var header = primary ?? Header(raw, length - HfsVolumeHeader.Offset) ?? throw ApfsException.Corrupt(CoreText.T("Hfs.NoSignature"));

        var source = HfsJournal.Apply(partition, offset, header, trustMounter: true, out string journal, out _, out bool cutShort);
        bool guessed = false;
        if (primary is null && journal == "stale")
        {
            // Yedek başlık birimi en son kimin bağladığını eski gösterebilir: günlükte bir şey varsa uygulanır ama neyin güncel olduğu bilinmez
            source = HfsJournal.Apply(partition, offset, header, trustMounter: false, out journal, out _, out cutShort);
            guessed = journal == "applied";
        }
        AllOld = guessed || cutShort || journal is "unreadable" or "external";
        IBlockDevice device = offset == 0 && length == source.Length ? source : new OffsetDevice(source, offset, length);
        if (!ReferenceEquals(source, partition) && Header(device, HfsVolumeHeader.Offset) is { } newer) header = newer;

        _extents = new HfsNodes(new HfsFork(device, header, Inside(header, header.ExtentsFile).Extents, Inside(header, header.ExtentsFile).LogicalSize), ExtentKeys, ExtentKeys);
        _catalog = new HfsNodes(HfsVolume.AssembleFork(device, header, _extents, CatalogFileId, 0, header.CatalogFile), CatalogKeys(header), ParentOnly);
        if (header.AttributesFile.LogicalSize > 0)
            _attributes = new HfsNodes(HfsVolume.AssembleFork(device, header, _extents, AttributesFileId, 0, Inside(header, header.AttributesFile)), AttributeKeys, AttributeKeys);

        (_rows, _fileLinks, _directoryLinks) = Index();
        string name = FolderPlace(RootId)?.Name ?? "";
        _volume = HfsVolume.OpenSalvaged(device, header, journal, new HfsVolume.SalvageSource(_extents, _catalog, _attributes ?? (IHfsTree)NoTree.Instance,
            id => Find(id) is { } r ? _catalog.At(new(r.Node, r.Record)) : null, _fileLinks, _directoryLinks, name));
    }

    private sealed class NoTree : IHfsTree
    {
        public static readonly NoTree Instance = new();
        public byte KeyCompareType => 0;
        public IEnumerable<HfsRecord> Scan(Func<ReadOnlySpan<byte>, int> compare) => [];
        public HfsRecord At(HfsRecordPosition position) => throw ApfsException.Corrupt(CoreText.T("Hfs.BTree", "", "empty"));
    }

    // ---- Başlık ----

    private static byte[]? TrySector(IBlockDevice device, long offset)
    {
        var b = new byte[HfsVolumeHeader.Size];
        if (offset < 0 || offset > device.Length - b.Length) return null;
        try { device.Read(offset, b); return b; }
        catch (ApfsException) { return null; }
    }

    /// <summary>Birimin bölümdeki yeri: sarmalayıcı varsa içindeki (sarmalayıcının da yedeği sondadır).</summary>
    private static (long Offset, long Length) Locate(IBlockDevice partition)
    {
        foreach (long at in new[] { HfsVolumeHeader.Offset, partition.Length - HfsVolumeHeader.Offset })
        {
            if (TrySector(partition, at) is not { } raw || !HfsVolumeHeader.IsWrapper(raw)) continue;
            var (offset, length) = HfsVolumeHeader.EmbeddedVolume(raw);
            if (length >= 2 * HfsVolumeHeader.Offset && offset <= partition.Length - length) return (offset, length);
        }
        return (0, partition.Length);
    }

    /// <summary>Kullanılabilir birim başlığı: çözülüyor ve kataloğu birimin içini gösteriyor.</summary>
    private static HfsVolumeHeader? Header(IBlockDevice volume, long at)
    {
        try
        {
            if (TrySector(volume, at) is not { } raw) return null;
            var h = HfsVolumeHeader.Parse(raw, volume.Length);
            if ((ulong)h.TotalBlocks * h.BlockSize > (ulong)volume.Length * 4) return null; // kesilmiş görüntü olabilir ama bu kadar değil
            return h.CatalogFile is { LogicalSize: > 0, Extents.Length: > 0 } && Inside(h, h.CatalogFile) == h.CatalogFile ? h : null;
        }
        catch (ApfsException) { return null; }
    }

    /// <summary>Çatal birimin dışını gösteriyorsa ya da boyu parçalarına sığmıyorsa boş çatal; sağlamsa kendisi.</summary>
    private static HfsForkData Inside(HfsVolumeHeader h, HfsForkData f)
    {
        ulong blocks = 0;
        // Birimden büyük çatal uydurmadır: taşan parçaları aramak bütün o boyu gezdirirdi
        if (f.TotalBlocks > h.TotalBlocks || f.LogicalSize > (ulong)f.TotalBlocks * h.BlockSize) return new HfsForkData(0, 0, []);
        foreach (var e in f.Extents)
        {
            if ((ulong)e.StartBlock + e.BlockCount > h.TotalBlocks) return new HfsForkData(0, 0, []);
            blocks += e.BlockCount;
        }
        return f.LogicalSize <= blocks * h.BlockSize || f.TotalBlocks > blocks ? f : new HfsForkData(0, 0, []);
    }

    // ---- Anahtar sıraları ----

    /// <summary>Taşan parçalar: dosya kimliği, çatal türü, ilk blok.</summary>
    private static int ExtentKeys(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int c = Be.U32(a, 2).CompareTo(Be.U32(b, 2));
        if (c == 0) c = a[0].CompareTo(b[0]);
        return c != 0 ? c : Be.U32(a, 6).CompareTo(Be.U32(b, 6));
    }

    /// <summary>Öznitelikler: dosya kimliği, ad (UTF-16, ikili), ilk blok.</summary>
    private static int AttributeKeys(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int c = Be.U32(a, 2).CompareTo(Be.U32(b, 2));
        if (c == 0) c = Bin.Slice(a, 12, 2 * Be.U16(a, 10)).SequenceCompareTo(Bin.Slice(b, 12, 2 * Be.U16(b, 10)));
        return c != 0 ? c : Be.U32(a, 6).CompareTo(Be.U32(b, 6));
    }

    private static int ParentOnly(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => HfsCatalog.ParentId(a).CompareTo(HfsCatalog.ParentId(b));

    /// <summary>
    /// Katalog: üst klasör, ad. Harf duyarsız birimde Apple'ın ad tablosu yerine yalnız ASCII katlanır: sıra yalnız eski yaprakların
    /// kırpılacağı yeri belirler, güncel yaprakların sırası bağlarından bilinir. NUL Apple'daki gibi en sonda.
    /// </summary>
    private static BTree.BTree.KeyComparison CatalogKeys(HfsVolumeHeader header) => (a, b) =>
    {
        int c = ParentOnly(a, b);
        if (c != 0) return c;
        int la = Math.Min(Be.U16(a, 4), (a.Length - 6) / 2), lb = Math.Min(Be.U16(b, 4), (b.Length - 6) / 2);
        for (int i = 0; i < la && i < lb; i++)
        {
            int x = Be.U16(a, 6 + 2 * i), y = Be.U16(b, 6 + 2 * i);
            if (!header.IsHfsx)
            {
                if (x is >= 'A' and <= 'Z') x += 32;
                if (y is >= 'A' and <= 'Z') y += 32;
                if (x == 0) x = 0xFFFF;
                if (y == 0) y = 0xFFFF;
            }
            if (x != y) return x - y;
        }
        return la - lb;
    };

    private static byte[] FirstKeyOf(uint parent)
    {
        var k = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(k, parent);
        return k;
    }

    // ---- Kayıtlar ----

    /// <summary>
    /// Bütün dosya ve klasör kayıtları kimliğe göre. Aynı kimlik hem güncel hem eski yaprakta varsa güncel olan kalır. Sert bağ klasörlerinin
    /// yeri kendi kaydından ya da (kökün yaprağı kayıpsa) "thread" kaydından.
    /// </summary>
    private (Row[] Rows, uint FileLinks, uint DirectoryLinks) Index()
    {
        RecoveryMemory.Require(_catalog.Leaves.LeafCount * 2048L);
        var rows = new List<Row>();
        uint files = 0, directories = 0;
        foreach (var r in _catalog.Leaves.All())
        {
            try
            {
                var v = r.Value.Span;
                uint parent = HfsCatalog.ParentId(r.Key.Span);
                ushort type = HfsCatalog.RecordType(v);
                if (type is HfsCatalog.FolderThread or HfsCatalog.FileThread)
                {
                    if (type == HfsCatalog.FolderThread && Be.U32(v, 4) == RootId) LinkFolder(HfsCatalog.ParseName(v, 8), parent);
                    continue;
                }
                v = HfsCatalog.Checked(v);
                string name = HfsCatalog.ParseName(r.Key.Span, 4);
                uint id = HfsCatalog.ObjectId(v);
                bool folder = type == HfsCatalog.FolderRecord;
                if (folder && parent == RootId) LinkFolder(name, id);
                bool link = !folder && (HfsCatalog.IsFileLink(v) || HfsCatalog.IsDirectoryLink(v));
                rows.Add(new Row(id, parent, (uint)r.Address, (ushort)r.Index, folder, link, r.Old));
            }
            catch (ApfsException) { _badRecords = true; } // okunamayan tek kayıt
        }
        rows.Sort((a, b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.Old.CompareTo(b.Old));
        // Aynı kimlikli iki GÜNCEL kayıt bozuktur: biri kullanılır, öbürü söylenir
        for (int i = 1; i < rows.Count; i++) _badRecords |= rows[i].Id == rows[i - 1].Id && !rows[i].Old;
        return (rows.DistinctBy(r => r.Id).ToArray(), files, directories);

        void LinkFolder(string name, uint id)
        {
            if (name == HfsVolume.FileLinksFolder) files = id;
            else if (name == HfsVolume.DirectoryLinksFolder) directories = id;
        }
    }

    private Row? Find(ulong id)
    {
        int lo = 0, hi = _rows.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_rows[mid].Id < id) lo = mid + 1; else hi = mid;
        }
        return lo < _rows.Length && _rows[lo].Id == id ? _rows[lo] : null;
    }

    public IEnumerable<SalvagedNode> Nodes()
    {
        foreach (var r in _rows)
        {
            if (r.Id == _fileLinks || r.Id == _directoryLinks) continue;
            // Birimin günlük dosyaları kayıp dosya değildir. Bağ hedefinin üst klasörü iç klasördür: hiçbir bağ göstermiyorsa kayıp dosyadır. "temp…": silinmeyi bekleyen açık dosya
            if (r.Parent == RootId && NameOf(r.Id) is { } name && HfsVolume.IsInternalRootName(name)) continue;
            bool target = r.Parent != 0 && (r.Parent == _fileLinks || r.Parent == _directoryLinks);
            if (target && NameOf(r.Id)?.StartsWith("temp", StringComparison.Ordinal) != false) continue;
            yield return new SalvagedNode(r.Id, target ? 0 : r.Parent, r.Directory, r.Old);
        }
    }

    public IEnumerable<(DirEntry Entry, bool Old)> Entries(ulong folder)
    {
        if (folder > uint.MaxValue) yield break;
        foreach (var r in _catalog.Leaves.Scan(k => HfsCatalog.ParentId(k).CompareTo((uint)folder), skipLost: true))
        {
            DirEntry? entry = null;
            try
            {
                if (HfsCatalog.RecordType(r.Value.Span) is HfsCatalog.FolderThread or HfsCatalog.FileThread) continue;
                entry = _volume.Entry(HfsNodes.ToRecord(r), (uint)folder);
                // Aynı kimliğin güncel kaydı başka yerdeyse bu eski kopya sayılmaz
                if (entry is not null && Find(entry.FileId) is { } row && (row.Node != r.Address || row.Record != r.Index)) entry = null;
            }
            catch (ApfsException) { }
            if (entry is not null) yield return (entry, r.Old);
        }
    }

    public ulong TargetOf(ulong id)
    {
        if (Find(id) is not { Link: true }) return id;
        try { return _volume.TryGetInode(id)?.Id ?? id; }
        catch (ApfsException) { return id; } // hedefi kayıp bağ
    }

    public bool? RecordIsOld(ulong id) => Find(id)?.Old;

    public string? NameOf(ulong id)
    {
        if (Find(id) is not { } r) return null;
        try { return HfsCatalog.ParseName(_catalog.At(new(r.Node, r.Record)).Key.Span, 4); }
        catch (ApfsException) { return null; }
    }

    public (ulong Parent, string Name)? FolderPlace(ulong id)
    {
        if (id > uint.MaxValue) return null;
        foreach (var r in _catalog.Leaves.Scan(k => HfsCatalog.ParentId(k).CompareTo((uint)id)))
        {
            try
            {
                var v = r.Value.Span;
                return HfsCatalog.RecordType(v) == HfsCatalog.FolderThread ? (Be.U32(v, 4), HfsCatalog.ParseName(v, 8)) : null;
            }
            catch (ApfsException) { return null; }
        }
        return null;
    }

    public bool ListingMayBeIncomplete(ulong folder) =>
        folder < uint.MaxValue && _catalog.Leaves.MayBeLost(FirstKeyOf((uint)folder), FirstKeyOf((uint)folder + 1));

    public bool ContentIsOld(ulong id)
    {
        if (!HasOld) return false;
        if (Find(id) is not { Old: false }) return true;
        ulong target = TargetOf(id);
        if (target != id && Find(target) is not { Old: false }) return true;
        if (_extents.Leaves.HasOld && _extents.Leaves.Scan(k => Be.U32(k, 2).CompareTo((uint)target)).Any(r => r.Old)) return true;
        return _attributes is { Leaves.HasOld: true } a && _volume.TryGetInode(target) is { IsCompressed: true }
            && a.Leaves.Scan(k => Be.U32(k, 2).CompareTo((uint)target)).Any(r => r.Old);
    }

    public List<(ulong Start, ulong End)> Missing(Inode inode) => inode.IsDirectory || inode.IsCompressed ? [] : _volume.MissingData(inode.Id);
    public List<(ulong Start, ulong End)> MissingFork(Inode inode) => _volume.MissingResource(inode.Id);

    public void Dispose() => _volume.Dispose();
}
