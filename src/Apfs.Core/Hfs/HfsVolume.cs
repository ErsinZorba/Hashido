using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Apfs.Compression;
using Apfs.IO;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Hfs;

/// <summary>
/// HFS+ / HFSX birimi ("Mac OS Genişletilmiş"; 1.9.7), salt okunur. Kaynak: Apple TN1150; davranış ayrıntıları macOS'la karşılaştırıldı.
/// Adlar ağacın ad sırasıyla değil klasör taranıp <see cref="DirectoryIndex"/> ile aranır (APFS'teki gibi). İş parçacığı güvenli.
/// </summary>
public sealed class HfsVolume : IFileVolume
{
    private const uint RootId = 2, CatalogFileId = 4, AttributesFileId = 8;
    private const byte DataFork = 0, ResourceFork = 0xFF;
    private const byte BinaryCompare = 0xBC;
    private const uint AttrInline = 0x10, AttrFork = 0x20, AttrExtents = 0x30;
    private const string FinderInfoName = "com.apple.FinderInfo";
    /// <summary>Sert bağ hedeflerinin durduğu gizli kök klasörleri (dört NUL ile başlar / satır başıyla biter; NUL <see cref="HfsCatalog.ParseName"/> ile U+2400).</summary>
    internal const string FileLinksFolder = "\u2400\u2400\u2400\u2400HFS+ Private Data", DirectoryLinksFolder = ".HFS+ Private Directory Data\r";

    private readonly IBlockDevice _device;
    private readonly bool _ownsDevice;
    private readonly HfsVolumeHeader _header;
    private readonly IHfsTree _extentsTree, _catalog;
    private readonly IHfsTree? _attributes;
    private uint _fileLinks, _directoryLinks; // özel klasörlerin kimliği (yoksa 0; açılışta)

    private readonly LruCache<ulong, Inode> _inodes = new(65_536);
    private int _directoryCapacity = DirectoryIndex.CompactThreshold;
    private LruCache<uint, Folder> _folders = new(DirectoryIndex.CompactThreshold, f => f.Index.Entries.Count + 1);
    private volatile LargeFolder? _largeFolder; // önbelleğe sığmayan son klasör (ApfsVolume'daki gibi tek yuva)
    private readonly LruCache<(uint, byte), HfsExtent[]> _extents = new(500_000, e => e.Length + 1);

    private sealed record LargeFolder(uint Id, Folder Folder);

    /// <summary>
    /// Bir klasörün dizini ve girdilerinin yaprak yerleri (kimliğe göre sıralı, girdi başına 10 bayt). Kimlikten kayda klasör yeniden
    /// taranmadan gidilir: yoksa büyük klasörün listesi O(n²) olurdu.
    /// </summary>
    private sealed class Folder(DirectoryIndex index, uint[] ids, uint[] nodes, ushort[] records)
    {
        public DirectoryIndex Index { get; } = index;
        public HfsRecordPosition? Find(uint id)
        {
            int i = Array.BinarySearch(ids, id);
            return i < 0 ? null : new HfsRecordPosition(nodes[i], records[i]);
        }
    }

    private HfsVolume(IBlockDevice device, bool ownsDevice, HfsVolumeHeader header, string journal, string? warning)
    {
        _device = device;
        _ownsDevice = ownsDevice;
        _header = header;
        JournalStatus = journal;
        Warnings = warning is null ? [] : [warning];
        _extentsTree = new HfsBTree(new HfsFork(device, header, header.ExtentsFile.Extents, header.ExtentsFile.LogicalSize), "extents");
        _catalog = new HfsBTree(OpenFork(CatalogFileId, DataFork, header.CatalogFile), "catalog");
        if (header.AttributesFile.LogicalSize > 0)
            _attributes = new HfsBTree(OpenFork(AttributesFileId, DataFork, header.AttributesFile), "attributes");
        IsCaseInsensitive = !header.IsHfsx || _catalog.KeyCompareType != BinaryCompare;

        // Kök klasörün adı = birimin adı; kökün kendi kaydı üstü 1 olan tek kayıttır
        var thread = Thread(RootId) ?? throw ApfsException.Corrupt(CoreText.T("Hfs.CatalogRecord", "root"));
        Name = thread.Name;
        Uuid = VolumeUuid(header);
        FindLinkFolders();
    }

    // ---- Kurtarma (1.9.8; okuma yolu bunları kullanmaz) ----

    /// <summary>Ağaçları diskten değil, bulunan yapraklardan okunan birimin kaynakları.</summary>
    /// <param name="Find">Kimliğin dosya ya da klasör kaydı ("thread" kaydı kayıp olabilir).</param>
    internal sealed record SalvageSource(IHfsTree Extents, IHfsTree Catalog, IHfsTree Attributes, Func<uint, HfsRecord?> Find, uint FileLinks, uint DirectoryLinks, string Name);

    private readonly SalvageSource? _salvage;

    internal static HfsVolume OpenSalvaged(IBlockDevice volume, HfsVolumeHeader header, string journal, SalvageSource source) => new(volume, header, journal, source);

    private HfsVolume(IBlockDevice device, HfsVolumeHeader header, string journal, SalvageSource source)
    {
        _device = device;
        _header = header;
        JournalStatus = journal;
        Warnings = [];
        _salvage = source;
        (_extentsTree, _catalog, _attributes) = (source.Extents, source.Catalog, source.Attributes);
        (_fileLinks, _directoryLinks) = (source.FileLinks, source.DirectoryLinks);
        IsCaseInsensitive = !header.IsHfsx || _catalog.KeyCompareType != BinaryCompare;
        Name = source.Name;
        Uuid = VolumeUuid(header);
    }

    /// <summary>
    /// Çatalın bulunabilen parçaları: taşan kaydı kayıp ya da birimin dışını gösteren bölüm "yeri bilinmiyor" olarak durur, gerisi okunur.
    /// </summary>
    internal static HfsFork AssembleFork(IBlockDevice device, HfsVolumeHeader header, IHfsTree extents, uint fileId, byte fork, HfsForkData data)
    {
        var list = new List<HfsExtent>();
        ulong covered = 0;
        void Add(HfsExtent e)
        {
            bool inside = e.StartBlock != HfsFork.MissingBlock && (ulong)e.StartBlock + e.BlockCount <= header.TotalBlocks;
            list.Add(inside ? e : new HfsExtent(HfsFork.MissingBlock, e.BlockCount));
            covered += e.BlockCount;
        }
        void Skip(ulong to)
        {
            if (to > covered) Add(new HfsExtent(HfsFork.MissingBlock, (uint)Math.Min(to - covered, uint.MaxValue)));
        }
        foreach (var e in data.Extents) Add(e);
        if (covered < data.TotalBlocks)
        {
            foreach (var r in extents.Scan(key => Be.U32(key, 2).CompareTo(fileId) is var c && c != 0 ? c : key[0].CompareTo(fork)))
            {
                ulong start = Be.U32(r.Key.Span, 6);
                if (covered >= data.TotalBlocks) break;
                if (start < covered || start >= data.TotalBlocks || r.Value.Length < HfsExtent.PerRecord * 8) continue;
                Skip(start);
                foreach (var e in HfsExtent.ParseRecord(r.Value.Span, 0)) Add(e);
            }
            Skip(data.TotalBlocks);
        }
        if (data.LogicalSize <= (ulong)header.TotalBlocks * header.BlockSize) Skip((data.LogicalSize + header.BlockSize - 1) / header.BlockSize);
        return new HfsFork(device, header, list.ToArray(), data.LogicalSize);
    }

    /// <summary>Veri çatalının yeri bilinmeyen bölümleri (kurtarma).</summary>
    internal List<(ulong Start, ulong End)> MissingData(ulong id) => OpenFileFork(id, DataFork).Missing();
    /// <summary>Kaynak çatalının yeri bilinmeyen bölümleri (kurtarma).</summary>
    internal List<(ulong Start, ulong End)> MissingResource(ulong id) => OpenFileFork(id, ResourceFork).Missing();

    /// <summary>
    /// Bölümdeki birimi açar: HFS sarmalayıcısı varsa içindekini; günlükte uygulanmamış değişiklik varsa bellekte üstüne bindirerek (diske
    /// yazılmaz). <paramref name="ownsDevice"/>: birim atılınca aygıt da kapanır (açılamazsa kapatılmaz).
    /// </summary>
    public static HfsVolume Open(IBlockDevice partition, bool ownsDevice = false) =>
        Open(partition, ownsDevice, HfsOpenLimit.DefaultBytes, HfsOpenLimit.DefaultTime);

    /// <summary>Açılışta okunacak en çok bayt ve süreyle (<see cref="HfsOpenLimit"/>).</summary>
    internal static HfsVolume Open(IBlockDevice device, bool ownsDevice, long maxBytes, TimeSpan maxTime)
    {
        var partition = new HfsOpenLimit(device, maxBytes, maxTime);
        var volume = OpenLimited(partition, ownsDevice);
        partition.Lift();
        return volume;
    }

    private static HfsVolume OpenLimited(IBlockDevice partition, bool ownsDevice)
    {
        var raw = new byte[HfsVolumeHeader.Size];
        if (partition.Length < HfsVolumeHeader.Offset + raw.Length) throw ApfsException.Corrupt(CoreText.T("Hfs.NoSignature"));
        partition.Read(HfsVolumeHeader.Offset, raw);
        long offset = 0, length = partition.Length;
        if (HfsVolumeHeader.IsWrapper(raw))
        {
            (offset, length) = HfsVolumeHeader.EmbeddedVolume(raw);
            if (length < HfsVolumeHeader.Offset + raw.Length || offset > partition.Length - length)
                throw ApfsException.Corrupt(CoreText.T("Hfs.Wrapper", offset, length));
            partition.Read(offset + HfsVolumeHeader.Offset, raw);
        }
        var header = HfsVolumeHeader.Parse(raw, length);
        var source = HfsJournal.Apply(partition, offset, header, out string journal, out string? warning);
        IBlockDevice volume = offset == 0 && length == source.Length ? source : new OffsetDevice(source, offset, length, ownsInner: ownsDevice);
        if (!ReferenceEquals(source, partition))
        {
            // Günlük birim başlığını da yenilemiş olabilir (katalog büyümüş, taşınmış): ağaçlar yeni başlıkla açılır
            volume.Read(HfsVolumeHeader.Offset, raw);
            header = HfsVolumeHeader.Parse(raw, length);
        }
        return new HfsVolume(volume, ownsDevice, header, journal, warning);
    }

    public void Dispose()
    {
        if (_ownsDevice) _device.Dispose();
    }

    // ---- Birim bilgisi ----

    public string FormatName => "HFS+";
    public string Name { get; }
    public Guid Uuid { get; }
    public long LastModTimeNs => HfsCatalog.ToUnixNs(_header.ModifyDate);
    public bool IsCaseInsensitive { get; }
    public long TotalBytes => (long)_header.TotalBlocks * _header.BlockSize;
    public long FreeBytes => (long)Math.Min(_header.FreeBlocks, _header.TotalBlocks) * _header.BlockSize;
    public uint BlockSize => _header.BlockSize;
    public uint FileCount => _header.FileCount;
    public uint FolderCount => _header.FolderCount;
    public bool IsHfsx => _header.IsHfsx;
    /// <summary>Günlüğün durumu (teknik): none, clean, applied, stale, external, unreadable.</summary>
    public string JournalStatus { get; }
    /// <summary>Birim son kullanımda düzgün ayrılmış mı (diskteki başlığa göre).</summary>
    public bool WasUnmounted => _header.WasUnmounted;
    /// <summary>Birimi kapatmayan sorunlar (günlük okunamadı); teknik günlük için.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>
    /// macOS'un HFS+ birimlerine verdiği UUID: 64 bit birim kimliğinin Apple'ın HFS ad alanında MD5'i (UUID sürüm 3). Kimliği hiç
    /// yazılmamış birimde oluşma tarihi ve boydan (aynı disk hep aynı seri numarasını alsın).
    /// </summary>
    private static Guid VolumeUuid(HfsVolumeHeader h)
    {
        var s = new byte[24];
        Guid.Parse("B3E20F39-F292-11D6-97A4-00306543ECAC").TryWriteBytes(s, bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64BigEndian(s.AsSpan(16), h.VolumeId != 0 ? h.VolumeId : (ulong)h.CreateDate << 32 | h.TotalBlocks);
        var hash = MD5.HashData(s);
        hash[6] = (byte)(hash[6] & 0x0F | 0x30);
        hash[8] = (byte)(hash[8] & 0x3F | 0x80);
        return new Guid(hash, bigEndian: true);
    }

    // ---- Katalog ----

    private static Func<ReadOnlySpan<byte>, int> ByParent(uint parentId) => key => HfsCatalog.ParentId(key).CompareTo(parentId);

    /// <summary>Kimliğin "thread" kaydı (üst klasörü ve adı): o kimliği anahtar yapan ilk kayıt, adı boş.</summary>
    private (uint ParentId, string Name)? Thread(uint id)
    {
        foreach (var r in _catalog.Scan(ByParent(id)))
        {
            var v = r.Value.Span;
            if (HfsCatalog.RecordType(v) is not (HfsCatalog.FolderThread or HfsCatalog.FileThread)) return null;
            return (Be.U32(v, 4), HfsCatalog.ParseName(v, 8));
        }
        return null;
    }

    /// <summary>Kimliğin dosya/klasör kaydı: thread kaydı → üst klasörün dizinindeki yeri. Sert bağ hedefinin üstü dev olabilir: taranmaz,
    /// adıyla inilir (<see cref="FindLinkRecord"/>).</summary>
    private HfsRecord? FindRecord(uint id)
    {
        if (_salvage is { } salvage) return salvage.Find(id);
        if (Thread(id) is not { } thread) return Listed(id);
        if ((thread.ParentId == _fileLinks || thread.ParentId == _directoryLinks) && thread.ParentId != 0
            && FindLinkRecord(thread.ParentId, thread.Name) is { } link && HfsCatalog.ObjectId(HfsCatalog.Checked(link.Value.Span)) == id) return link;
        return GetFolder(thread.ParentId).Find(id) is { } at ? _catalog.At(at) : Listed(id);
    }

    /// <summary>"Thread" kaydı kayıp ya da yanlış girdiler: kimlik → onu listeleyen klasör. Sağlam diskte boştur.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, uint> _listedIn = new();
    private const int MaxListedIn = 100_000;

    private HfsRecord? Listed(uint id) => _listedIn.TryGetValue(id, out uint folder) && GetFolder(folder).Find(id) is { } at ? _catalog.At(at) : null;

    public Inode GetInode(DirEntry entry, ulong folder)
    {
        if (TryGetInode(entry.FileId) is { } inode) return inode;
        if (_salvage is null && entry.FileId <= uint.MaxValue && folder <= uint.MaxValue && _listedIn.Count < MaxListedIn) _listedIn.TryAdd((uint)entry.FileId, (uint)folder);
        return GetInode(entry.FileId);
    }

    /// <summary>Sert bağ klasörlerinin kimliği. Kök klasör burada yalnız taranır, dizini kurulmaz: açılış, girdi sayısınca bellek almasın.</summary>
    private void FindLinkFolders()
    {
        foreach (var r in _catalog.Scan(ByParent(RootId)))
        {
            if (HfsCatalog.RecordType(r.Value.Span) != HfsCatalog.FolderRecord) continue;
            string name = HfsCatalog.ParseName(r.Key.Span, 4);
            if (name == FileLinksFolder) _fileLinks = HfsCatalog.ObjectId(HfsCatalog.Checked(r.Value.Span));
            else if (name == DirectoryLinksFolder) _directoryLinks = HfsCatalog.ObjectId(HfsCatalog.Checked(r.Value.Span));
        }
    }

    private Folder GetFolder(uint id)
    {
        if (_folders.TryGet(id, out var cached)) return cached;
        if (_largeFolder is { } big && big.Id == id) return big.Folder;
        var entries = new List<DirEntry>();
        var ids = new List<uint>();
        var nodes = new List<uint>();
        var records = new List<ushort>();
        foreach (var r in _catalog.Scan(ByParent(id)))
        {
            if (HfsCatalog.RecordType(r.Value.Span) is HfsCatalog.FolderThread or HfsCatalog.FileThread) continue;
            ids.Add(HfsCatalog.ObjectId(HfsCatalog.Checked(r.Value.Span)));
            nodes.Add(r.Position.Node);
            records.Add(r.Position.Record);
            if (Entry(r, id) is { } entry) entries.Add(entry);
        }
        var (sortedIds, order) = (ids.ToArray(), Enumerable.Range(0, ids.Count).ToArray());
        Array.Sort(sortedIds, order);
        bool large = entries.Count + 1 > _directoryCapacity;
        var folderIndex = new Folder(new DirectoryIndex(entries, IsCaseInsensitive, compact: large), sortedIds,
            Array.ConvertAll(order, i => nodes[i]), Array.ConvertAll(order, i => records[i]));
        if (!large) _folders.Add(id, folderIndex);
        else _largeFolder = new LargeFolder(id, folderIndex);
        return folderIndex;
    }

    /// <summary>Dosya ya da klasör kaydının listedeki girdisi; macOS'un göstermediği iç klasörlerde null.</summary>
    internal DirEntry? Entry(HfsRecord record, uint parentId)
    {
        var v = HfsCatalog.Checked(record.Value.Span);
        string name = HfsCatalog.ParseName(record.Key.Span, 4);
        if (name.Length == 0 || parentId == RootId && IsInternalRootName(name)) return null;
        // Sert bağın türü hedefinden önce bilinir: klasör bağı klasör, dosya bağı dosyadır
        bool folder = HfsCatalog.RecordType(v) == HfsCatalog.FolderRecord || HfsCatalog.IsDirectoryLink(v);
        var type = folder ? DirEntryType.Directory : HfsCatalog.EntryType(HfsCatalog.ToInode(v, parentId, _header.BlockSize, linked: false));
        return new DirEntry(name, HfsCatalog.ObjectId(v), type, 0);
    }

    /// <summary>macOS'un kök klasörde göstermediği adlar: sert bağ klasörleri ve günlük dosyaları.</summary>
    internal static bool IsInternalRootName(string name) =>
        name is FileLinksFolder or DirectoryLinksFolder or ".journal" or ".journal_info_block";

    /// <summary>Test: klasör önbelleğinin sınırı (büyük klasör yolunu küçük görüntüyle denemek için).</summary>
    internal void LimitDirectoryCache(int entries)
    {
        _directoryCapacity = entries;
        _folders = new(entries, f => f.Index.Entries.Count + 1);
        _largeFolder = null;
    }

    public Inode Root => GetInode(Inode.RootDirId);

    public Inode GetInode(ulong id) =>
        TryGetInode(id) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");

    /// <summary>
    /// Kimliğin inode'u. Sert bağın kimliği verildiyse HEDEFİNİN inode'u döner (kimliği de hedefinki: aynı içeriğe giden bütün adlar aynı
    /// dosyadır), üst klasörü bağınki. Hedefi bulunamayan bağ hata verir: klasör listesinde yalnız o girdi düşer.
    /// </summary>
    public Inode? TryGetInode(ulong id)
    {
        if (id is < RootId or > uint.MaxValue) return null;
        if (_inodes.TryGet(id, out var cached)) return cached;
        if (FindRecord((uint)id) is not { } record) return null;
        var v = record.Value.Span;
        uint parent = HfsCatalog.ParentId(record.Key.Span);
        Inode inode;
        if (HfsCatalog.RecordType(v) == HfsCatalog.FileRecord && HfsCatalog.IsFileLink(v) && parent != _fileLinks)
            inode = LinkTarget(_fileLinks, "iNode", HfsCatalog.Special(v), HfsCatalog.FileRecord, parent);
        else if (HfsCatalog.RecordType(v) == HfsCatalog.FileRecord && HfsCatalog.IsDirectoryLink(v))
            inode = LinkTarget(_directoryLinks, "dir_", HfsCatalog.Special(v), HfsCatalog.FolderRecord, parent);
        else
            inode = HfsCatalog.ToInode(v, parent, _header.BlockSize, linked: parent == _fileLinks && parent != 0);
        _inodes.Add(id, inode);
        return inode;
    }

    /// <summary>
    /// Sert bağın hedefi: özel klasördeki <c>iNode&lt;N&gt;</c> dosyası ya da <c>dir_&lt;N&gt;</c> klasörü. Tek adım: hedefin kendisi bağ
    /// sayılmaz (döngü olmaz).
    /// </summary>
    private Inode LinkTarget(uint folder, string prefix, uint number, ushort type, uint linkParent)
    {
        string name = prefix + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (folder == 0 || FindLinkRecord(folder, name) is not { } record || HfsCatalog.RecordType(record.Value.Span) != type)
            throw ApfsException.Corrupt(CoreText.T("Hfs.LinkTarget", name));
        return HfsCatalog.ToInode(HfsCatalog.Checked(record.Value.Span), linkParent, _header.BlockSize, linked: true);
    }

    /// <summary>
    /// Özel klasörde ada göre arama. Time Machine diskinde bu klasörde milyonlarca girdi olabilir → taranmaz, ağaçta inilir. Bu klasörlerin
    /// adları ASCII'dir: sıraları Apple'ın tablosu olmadan bilinir (harf duyarsız ağaçta küçük harfle, ikili ağaçta olduğu gibi).
    /// </summary>
    private HfsRecord? FindLinkRecord(uint folder, string name)
    {
        bool fold = IsCaseInsensitive;
        int Compare(ReadOnlySpan<byte> key)
        {
            int c = HfsCatalog.ParentId(key).CompareTo(folder);
            if (c != 0) return c;
            int length = Math.Min(Be.U16(key, 4), (key.Length - 6) / 2);
            for (int i = 0; i < length && i < name.Length; i++)
            {
                int a = Be.U16(key, 6 + 2 * i), b = name[i];
                if (fold && a is >= 'A' and <= 'Z') a += 32;
                if (fold && b is >= 'A' and <= 'Z') b += 32;
                if (a != b) return a - b;
            }
            return length - name.Length;
        }
        foreach (var r in _catalog.Scan(Compare)) return r;
        return null;
    }

    public DirectoryIndex GetDirectory(ulong dirId) =>
        dirId is > 0 and <= uint.MaxValue ? GetFolder((uint)dirId).Index : new DirectoryIndex([], IsCaseInsensitive);

    // ---- İçerik ----

    /// <summary>Çatalın içeriği: kayıttaki 8 parça yetmiyorsa kalanı taşan parçalar ağacından.</summary>
    private HfsFork OpenFork(uint fileId, byte fork, HfsForkData data)
    {
        if (_salvage is not null) return AssembleFork(_device, _header, _extentsTree, fileId, fork, data);
        ulong inRecord = 0;
        foreach (var e in data.Extents) inRecord += e.BlockCount;
        if (inRecord >= data.TotalBlocks) return new HfsFork(_device, _header, data.Extents, data.LogicalSize);
        if (!_extents.TryGet((fileId, fork), out var all))
        {
            var list = new List<HfsExtent>(data.Extents);
            ulong covered = inRecord;
            // Anahtar: çatal türü (1), dolgu (1), dosya kimliği (4), ilk blok (4); sıra kimlik → çatal → blok
            foreach (var r in _extentsTree.Scan(key =>
            {
                int c = Be.U32(key, 2).CompareTo(fileId);
                if (c == 0) c = key[0].CompareTo(fork);
                return c != 0 ? c : ((ulong)Be.U32(key, 6)).CompareTo(inRecord) < 0 ? -1 : 0;
            }))
            {
                if (covered >= data.TotalBlocks) break;
                if (Be.U32(r.Key.Span, 6) != covered) throw ApfsException.Corrupt(CoreText.T("Hfs.OverflowExtents", fileId, covered));
                foreach (var e in HfsExtent.ParseRecord(Bin.Slice(r.Value.Span, 0, HfsExtent.PerRecord * 8), 0))
                {
                    list.Add(e);
                    covered += e.BlockCount;
                }
            }
            all = list.ToArray();
            _extents.Add((fileId, fork), all);
        }
        return new HfsFork(_device, _header, all, data.LogicalSize);
    }

    /// <summary>Kimliğin kendi kaydı; sert bağın kimliği gelmez (<see cref="TryGetInode"/> hedefin kimliğini verir).</summary>
    private HfsRecord RecordOf(ulong id) =>
        (id is >= RootId and <= uint.MaxValue ? FindRecord((uint)id) : null) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");

    private HfsFork OpenFileFork(ulong id, byte fork)
    {
        var v = RecordOf(id).Value.Span;
        if (HfsCatalog.RecordType(v) != HfsCatalog.FileRecord) throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.T("Volume.DirectoryAsFile"));
        return OpenFork((uint)id, fork, fork == DataFork ? HfsCatalog.DataFork(v) : HfsCatalog.ResourceFork(v));
    }

    public IDataReader OpenFile(Inode inode)
    {
        if (inode.IsDirectory) throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.T("Volume.DirectoryAsFile"));
        return inode.IsCompressed ? Decmpfs.Open(this, inode) : OpenFileFork(inode.Id, DataFork);
    }

    /// <summary>Görünen boyut: sıkıştırılmış dosyada decmpfs başlığındaki açılmış boy (okunamazsa 0; dosya listede kalır).</summary>
    public ulong GetFileSize(Inode inode)
    {
        if (!inode.IsCompressed) return Math.Min(inode.DataSize, ApfsVolume.MaxFileSize);
        try
        {
            var attr = ReadXattr(inode.Id, Decmpfs.AttrName, maxSize: 64 * 1024);
            return attr is null ? 0 : Math.Min(Decmpfs.ParseHeader(attr).UncompressedSize, ApfsVolume.MaxFileSize);
        }
        catch (ApfsException e) when (e.Code is not ApfsErrorCode.IoError)
        {
            return 0;
        }
    }

    /// <summary>Sembolik bağın hedefi veri çatalındadır (UTF-8).</summary>
    public string? ReadSymlinkTarget(ulong id)
    {
        var fork = OpenFileFork(id, DataFork);
        if (fork.Length > ApfsVolume.MaxSymlinkTarget) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Volume.XattrTooLarge", fork.Length));
        var data = new byte[fork.Length];
        fork.ReadExactly(0, data);
        return Bin.Utf8Z(data);
    }

    // ---- Öznitelikler ----

    /// <summary>Öznitelik kaydı: gömülü veri ya da çatalı (parçaları taşan kayıtlardan da toplanmış).</summary>
    private readonly record struct Attribute(string Name, byte[]? Data, HfsForkData? Fork);

    /// <summary>Öznitelikler ağacındaki kayıtlar. Anahtar: dolgu (2), dosya kimliği (4), ilk blok (4), ad uzunluğu (2), ad (UTF-16).</summary>
    private IEnumerable<Attribute> Attributes(ulong id)
    {
        if (_attributes is null || id > uint.MaxValue) yield break;
        (string Name, ulong Size, List<HfsExtent> Extents)? pending = null; // parçaları süren çatal
        ulong covered = 0;
        foreach (var r in _attributes.Scan(key => Be.U32(key, 2).CompareTo((uint)id)))
        {
            string name = HfsCatalog.ParseName(r.Key.Span, 10).Replace(':', '/'); // öznitelik adında "/" olduğu gibi
            uint start = Be.U32(r.Key.Span, 6);
            uint type = Be.U32(r.Value.Span, 0);
            if (type == AttrExtents && pending is { } open && open.Name == name && start == covered)
            {
                foreach (var e in HfsExtent.ParseRecord(r.Value.Span, 8)) { open.Extents.Add(e); covered += e.BlockCount; }
                continue;
            }
            if (pending is { } done) { yield return Forked(done); pending = null; }
            if (type == AttrInline) yield return new Attribute(name, Bin.Slice(r.Value.Span, 16, (int)Math.Min(Be.U32(r.Value.Span, 12), int.MaxValue)).ToArray(), null);
            else if (type == AttrFork)
            {
                var data = HfsForkData.Parse(r.Value.Span, 8);
                covered = 0;
                foreach (var e in data.Extents) covered += e.BlockCount;
                pending = (name, data.LogicalSize, [.. data.Extents]);
            }
        }
        if (pending is { } last) yield return Forked(last);

        static Attribute Forked((string Name, ulong Size, List<HfsExtent> Extents) p) => new(p.Name, null, new HfsForkData(p.Size, 0, p.Extents.ToArray()));
    }

    /// <summary>
    /// Öznitelikler macOS'un gösterdiği adlarla: Finder bilgisi ve kaynak çatalı kendi yerlerinden, gerisi öznitelikler ağacından.
    /// Bayrak ve akış kaydı APFS yerleşimiyle (<see cref="IFileVolume.ListXattrs"/>).
    /// </summary>
    public IEnumerable<(string Name, ushort Flags, byte[] Data)> ListXattrs(ulong id)
    {
        var (finder, resource) = CatalogXattrs(id);
        if (finder is not null) yield return (FinderInfoName, ApfsVolume.XattrDataEmbedded, finder);
        if (resource != 0) yield return (Decmpfs.ResourceForkName, ApfsVolume.XattrDataStream, StreamRecord(id, resource));
        foreach (var a in Attributes(id))
            yield return a.Data is { } data ? (a.Name, ApfsVolume.XattrDataEmbedded, data) : (a.Name, ApfsVolume.XattrDataStream, StreamRecord(id, a.Fork!.LogicalSize));
    }

    private (byte[]? Finder, ulong ResourceSize) CatalogXattrs(ulong id)
    {
        var v = RecordOf(id).Value.Span;
        bool file = HfsCatalog.RecordType(v) == HfsCatalog.FileRecord;
        bool symlink = file && (Be.U16(v, 42) & Inode.ModeTypeMask) == Inode.ModeSymlink;
        return (HfsCatalog.FinderInfo(v, symlink), file ? HfsCatalog.ResourceFork(v).LogicalSize : 0);
    }

    private static byte[] StreamRecord(ulong id, ulong size)
    {
        var d = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(d, id);
        BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(8), size);
        return d;
    }

    public IDataReader? OpenXattrStream(ulong id, string name)
    {
        if (name == Decmpfs.ResourceForkName)
            return OpenFileFork(id, ResourceFork) is { Length: > 0 } fork ? fork : null;
        if (name == FinderInfoName) return CatalogXattrs(id).Finder is { } finder ? new MemoryReader(finder) : null;
        foreach (var a in Attributes(id))
        {
            if (a.Name != name) continue;
            return a.Data is { } data ? new MemoryReader(data) : new HfsFork(_device, _header, a.Fork!.Extents, a.Fork.LogicalSize);
        }
        return null;
    }

    public byte[]? ReadXattr(ulong id, string name, int maxSize = 64 * 1024 * 1024)
    {
        // Okuyucu kurulurken boy parçaların kapladığıyla sınanır: diskteki sahte boy boşuna bellek ayırtmaz
        if (OpenXattrStream(id, name) is not { } reader) return null;
        if (reader.Length > (ulong)maxSize) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Volume.XattrTooLarge", reader.Length));
        var data = new byte[reader.Length];
        reader.Read(0, data);
        return data;
    }

    private sealed class MemoryReader(byte[] data) : IDataReader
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
}
