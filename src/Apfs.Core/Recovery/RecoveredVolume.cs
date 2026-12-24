using Apfs.Compression;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Recovery;

/// <summary>İçeriğinin bilinen eksikleri olan okuyucu: kopyalayan bu yerleri denemeden atlar.</summary>
public interface IPartialReader : IDataReader
{
    /// <summary>Kaydı kayıp ya da disk dışını gösteren bölümler, sıralı. Buralardan okumak hata verir (sıfır dönmez).</summary>
    IReadOnlyList<(ulong Start, ulong End)> Missing { get; }
    /// <summary>Gerçek delikler (hiç yazılmamış yer; sıfır okunur), sıralı: kopyada yer kaplamaları gerekmez.</summary>
    IReadOnlyList<(ulong Start, ulong End)> Holes { get; }
}

/// <summary>
/// Kurtarılan birim (1.9.8): sıradan bir salt okunur birim gibi gezilir. Güncel dosyalar kendi yerinde; klasör kaydı kaybolanlar kökteki
/// <see cref="LostFolderName"/> klasöründe; en yeni kayıttan gelmeyen her dosya AYRI, kökteki <see cref="OldFolderName"/> klasöründe (kendi yoluyla).
/// </summary>
public sealed class RecoveredVolume : IFileVolume
{
    // Dosya sistemi kimlikleri en çok 60 bittir: üst bitler görünümün
    private const ulong OldBit = 1UL << 62;
    private const ulong LostId = 1UL << 61;
    private const ulong RootId = Inode.RootDirId;

    /// <summary>Kökteki "Eski kayıtlar" klasörünün kimliği.</summary>
    public const ulong OldRootId = RootId | OldBit;

    private readonly ISalvagedTree _tree;
    private readonly IFileVolume _inner;
    private readonly bool _mixed; // güncel ve eski kayıt bir arada

    // Kayıt kaybı varsa kurulan görünüm
    private readonly Dictionary<ulong, List<DirEntry>> _attached = [];          // klasöre sonradan bağlanan, girdisi kayıp dosyalar
    private readonly Dictionary<ulong, (ulong Parent, string Name)> _virtual = []; // kaydı kayıp klasörler
    private readonly HashSet<ulong> _withCurrent = [], _withOld = [];          // altında güncel / eski dosya olan klasörler (yalnız _mixed)
    private readonly HashSet<ulong> _oldFiles = [], _oldFolders = [];
    private readonly LruCache<ulong, DirectoryIndex> _folders = new(500_000, d => d.Entries.Count + 1);

    internal RecoveredVolume(ISalvagedTree tree)
    {
        _tree = tree;
        _inner = tree.Volume;
        _mixed = tree.HasOld && !tree.AllOld;
        (OldFolderName, LostFolderName) = (CoreText.U("Recovery.OldFolder"), CoreText.U("Recovery.LostFolder"));
        if (tree.HasLosses || tree.HasOld) Arrange();
    }

    /// <summary>Kökteki klasörün adı (kullanıcının dilinde).</summary>
    public string OldFolderName { get; }
    public string LostFolderName { get; }

    /// <summary>Bütün dosyalar eski kayıttan: diskin en yeni kaydı okunamadı.</summary>
    public bool AllOld => _tree.AllOld;
    /// <summary>Listesinin bir bölümü okunamayan klasörler ("/" ayraçlı yol).</summary>
    public IReadOnlyList<string> IncompleteFolders { get; private set; } = [];

    /// <summary>Hiçbir listede görünmeyen dosyalar olabilir (kaydı da klasör girdisi de kayıp).</summary>
    public bool RecordsLost => _tree.RecordsLost;

    // ---- Klasör ağacı ----

    /// <summary>
    /// Kökten gezer; ulaşılamayan dosya ve klasörleri kendi kaydındaki üst klasöre, o da kayıpsa "Kayıp dosyalar"a bağlar; hangi klasörün altında
    /// eski ya da güncel dosya olduğunu çıkarır.
    /// </summary>
    private void Arrange()
    {
        var nodes = _tree.Nodes().ToArray();
        Array.Sort(nodes, (a, b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.Old.CompareTo(b.Old));
        var reached = new bool[nodes.Length];
        var parents = new Dictionary<ulong, (ulong Parent, string Name)>(); // gezilen klasörler
        var incomplete = new List<string>();

        int IndexOf(ulong id)
        {
            int lo = 0, hi = nodes.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (nodes[mid].Id < id) lo = mid + 1; else hi = mid;
            }
            return lo < nodes.Length && nodes[lo].Id == id ? lo : -1;
        }

        string PathOf(ulong folder, string? name)
        {
            var parts = new List<string>();
            if (name is not null) parts.Add(name);
            for (int depth = 0; folder is not (RootId or LostId) && depth < 1000 && parents.TryGetValue(folder, out var p); depth++, folder = p.Parent) parts.Add(p.Name);
            if (folder == LostId) parts.Add(LostFolderName);
            parts.Reverse();
            return "/" + string.Join('/', parts);
        }

        void Mark(HashSet<ulong> set, ulong folder)
        {
            while (set.Add(folder) && parents.TryGetValue(folder, out var p)) folder = p.Parent;
        }

        // Klasörün altı; internalFolder: yalnız ulaşıldı diye işaretlenir, görünmez
        void Visit(ulong start, bool internalFolder)
        {
            var pending = new Stack<ulong>();
            pending.Push(start);
            while (pending.TryPop(out ulong folder))
            {
                if (!internalFolder && _tree.ListingMayBeIncomplete(folder)) incomplete.Add(PathOf(folder, null));
                IEnumerable<(DirEntry, bool)> entries = _tree.Entries(folder);
                if (_attached.TryGetValue(folder, out var extra)) entries = entries.Concat(extra.Select(e => (e, false)));
                foreach (var (entry, old) in entries.ToList())
                {
                    ulong id = _tree.TargetOf(entry.FileId);
                    int i = IndexOf(id);
                    if (old && Hidden(entry, i >= 0 ? nodes[i].Old : null)) continue;
                    bool folderEntry = i >= 0 ? nodes[i].Directory : entry.Type == DirEntryType.Directory;
                    if (i < 0 && folderEntry && !_virtual.ContainsKey(id)) _virtual[id] = (folder, entry.Name);
                    if (i >= 0) reached[i] = true;
                    if (folderEntry)
                    {
                        if (id is RootId or LostId || !parents.TryAdd(id, (folder, entry.Name))) continue; // ikinci bağ ya da döngü
                        pending.Push(id);
                        if (i >= 0 ? nodes[i].Old : old) _oldFolders.Add(id);
                    }
                    if (!_mixed || internalFolder) continue;
                    if (folderEntry) continue;
                    if (i >= 0 ? ContentIsOld(entry.FileId) : old)
                    {
                        _oldFiles.Add(entry.FileId);
                        Mark(_withOld, folder);
                    }
                    else Mark(_withCurrent, folder);
                }
            }
        }

        Visit(RootId, false);
        foreach (ulong folder in _tree.InternalFolders)
        {
            if (IndexOf(folder) is >= 0 and var own) reached[own] = true;
            Visit(folder, true);
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            // Her turda en az bir yeni dosya bağlanır: en üstteki ulaşılamayan klasör, sonra (girdisi yoksa) dosyanın kendisi
            for (int round = 0; !reached[i] && nodes[i].Id is not (RootId or 0) && round < 1000; round++) Attach(nodes[i].Id);
        }

        void Attach(ulong id)
        {
            var path = new HashSet<ulong>();
            while (true)
            {
                int i = IndexOf(id);
                (ulong parent, string? name) = i >= 0 ? (nodes[i].Parent, _tree.NameOf(id)) : _tree.FolderPlace(id) is { } place ? (place.Parent, place.Name) : (0, null);
                name ??= "#" + id;
                path.Add(id);
                bool toRoot = parent == RootId;
                bool noFolder = parent < RootId || path.Contains(parent) || _tree.InternalFolders.Contains(parent) || IndexOf(parent) is >= 0 and var p && !nodes[p].Directory;
                if (toRoot || noFolder || parents.ContainsKey(parent))
                {
                    ulong target = noFolder ? LostId : parent;
                    bool folder = i < 0 || nodes[i].Directory;
                    if (i >= 0) reached[i] = true;
                    var entry = new DirEntry(name, id, folder ? DirEntryType.Directory : DirEntryType.Regular, 0);
                    if (_attached.TryGetValue(target, out var list)) list.Add(entry); else _attached[target] = [entry];
                    if (target == LostId) parents.TryAdd(LostId, (RootId, LostFolderName));
                    bool old = i >= 0 && (nodes[i].Old || _mixed && !folder && ContentIsOld(id));
                    if (folder)
                    {
                        if (i < 0) _virtual[id] = (target, name);
                        else if (nodes[i].Old) _oldFolders.Add(id);
                        parents[id] = (target, name);
                        Visit(id, false);
                    }
                    else if (_mixed)
                    {
                        if (old) _oldFiles.Add(id);
                        Mark(old ? _withOld : _withCurrent, target);
                    }
                    return;
                }
                id = parent;
            }
        }
        IncompleteFolders = incomplete;
    }

    /// <summary>Kaydı artık okunamayan dosya da eski sayılır: güncel olduğu gösterilemiyor.</summary>
    private bool ContentIsOld(ulong id)
    {
        try { return _tree.ContentIsOld(id); }
        catch (ApfsException) { return true; }
    }

    /// <summary>
    /// ESKİ klasör girdisi kullanılmaz mı: gösterdiği dosyanın kaydı güncelse (taşınmış olabilir; adı ve yeri kendi güncel kaydından bilinir) ya
    /// da kaydı hiç yoksa (silinmiş dosya; içinde bir şey bulunan klasör hariç). Kaydı kayıp aralığa düşen dosya gösterilir: okunamadığı söylenir.
    /// </summary>
    private bool Hidden(DirEntry entry, bool? targetOld) => targetOld switch
    {
        true => false,
        false => true,
        null => !_tree.RecordMayBeLost(entry.FileId) && (entry.Type != DirEntryType.Directory || !_tree.Entries(entry.FileId).Any()),
    };

    private static bool IsOldSide(ulong id) => (id & OldBit) != 0;
    private static ulong Real(ulong id) => id & ~OldBit;

    /// <summary>Klasör bu tarafta (güncel / eski) listelenir mi.</summary>
    private bool ShowsFolder(ulong id, bool oldSide)
    {
        if (AllOld) return oldSide;
        if (!_mixed) return !oldSide;
        bool onlyOld = !_withCurrent.Contains(id) && (_withOld.Contains(id) || _oldFolders.Contains(id));
        return oldSide ? _withOld.Contains(id) || onlyOld : !onlyOld;
    }

    private bool ShowsFile(ulong id, bool oldSide) => AllOld ? oldSide : _oldFiles.Contains(id) == oldSide;

    /// <summary>Kökte "Eski kayıtlar" klasörü var mı.</summary>
    public bool HasOldFolder => AllOld || _withOld.Count > 0 || _oldFolders.Count > 0 && _mixed;

    public DirectoryIndex GetDirectory(ulong dirId) => _folders.GetOrAdd(dirId, ListFolder);

    private DirectoryIndex ListFolder(ulong dirId)
    {
        bool oldSide = IsOldSide(dirId);
        ulong id = _tree.TargetOf(Real(dirId)); // klasörün sert bağı hedefinin içini gösterir
        var list = new List<DirEntry>();
        HashSet<string> names = new(StringComparer.Ordinal), folded = new(StringComparer.Ordinal);
        if (!AllOld || oldSide)
        {
            if (id != LostId)
                foreach (var (entry, old) in _tree.Entries(id))
                    if (!old || !Hidden(entry, _tree.RecordIsOld(_tree.TargetOf(entry.FileId)))) Add(entry, false);
            if (_attached.TryGetValue(id, out var attached)) attached.ForEach(e => Add(e, true));
        }
        if (id == RootId)
        {
            if (_attached.ContainsKey(LostId) && ShowsFolder(LostId, oldSide)) Append(LostFolderName, LostId | (dirId & OldBit), DirEntryType.Directory, 0);
            if (!oldSide && HasOldFolder) Append(OldFolderName, RootId | OldBit, DirEntryType.Directory, 0);
        }
        return new DirectoryIndex(list, _inner.IsCaseInsensitive);

        void Add(DirEntry e, bool attached)
        {
            bool folder = e.Type == DirEntryType.Directory;
            if (folder ? ShowsFolder(_tree.TargetOf(e.FileId), oldSide) : ShowsFile(e.FileId, oldSide)) Append(e.Name, e.FileId | (dirId & OldBit), e.Type, e.DateAddedNs, attached);
        }

        // Aynı ad ikinci kez: " (2)". Diskteki girdilerin adları bayt bayt karşılaştırılır (birimin kendi harf kuralı bilir), sonradan eklenenler harf
        // büyüklüğüne bakılmadan da çakışmaz
        void Append(string name, ulong child, DirEntryType type, long added, bool anyCase = true)
        {
            string unique = name;
            for (int k = 2; !(names.Add(unique) & (folded.Add(ApfsNames.FoldKey(unique)) || !anyCase)); k++)
            {
                int dot = name.LastIndexOf('.');
                unique = type != DirEntryType.Directory && dot > 0 ? $"{name[..dot]} ({k}){name[dot..]}" : $"{name} ({k})";
            }
            list.Add(new DirEntry(unique, child, type, added));
        }
    }

    // ---- IFileVolume ----

    public string FormatName => _inner.FormatName;
    public string Name => _inner.Name;
    public Guid Uuid => _inner.Uuid;
    public long LastModTimeNs => _inner.LastModTimeNs;
    public bool IsCaseInsensitive => _inner.IsCaseInsensitive;
    public long TotalBytes => _inner.TotalBytes;
    /// <summary>Hasarlı diskin boş alanı güvenilir değil ve kurtarma birimine yazılmaz.</summary>
    public long FreeBytes => 0;

    public Inode Root => GetInode(RootId);
    public Inode GetInode(ulong id) => TryGetInode(id) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");

    public Inode? TryGetInode(ulong id)
    {
        ulong real = Real(id);
        if (real != LostId && !_virtual.ContainsKey(real) && _inner.TryGetInode(real) is { } inode)
            return IsOldSide(id) ? inode.WithId(inode.Id | OldBit) : inode;
        // Kaydı kayıp klasör (kökünki de olabilir) gezilebilir kalır
        if (real is LostId or RootId || _virtual.ContainsKey(real))
            return Inode.VirtualDirectory(id, _virtual.TryGetValue(real, out var v) ? v.Parent : RootId, _inner.LastModTimeNs);
        return null;
    }

    private Inode Own(Inode inode) => IsOldSide(inode.Id) ? inode.WithId(Real(inode.Id)) : inode;

    /// <summary>Görünen boy. Hasarlı kayıtta birimden büyük, parçasız bir boy yazıyorsa bulunan parçaların boyu.</summary>
    public ulong GetFileSize(Inode inode)
    {
        inode = Own(inode);
        ulong size = _inner.GetFileSize(inode);
        if (inode.IsCompressed || size <= (ulong)TotalBytes || (inode.InternalFlags & Inode.InternalIsSparse) != 0) return size;
        var missing = _tree.Missing(inode);
        return missing.Count > 0 && missing[^1].End >= size ? missing[^1].Start : size;
    }

    /// <summary>
    /// Kopyasının kaplayacağı yer: boydan gerçek delikler (<paramref name="holes"/> ise) ve bilinen eksikler çıkınca. Küçük dosyada boy. Sıkıştırılmış
    /// dosyanın kaydında birimden büyük bir boy yazıyorsa 0: inanılmaz (HFS+ kaydında sağlama yok), dosyanın kendisi okunurken düşer.
    /// </summary>
    public ulong GetStoredSize(Inode inode, bool holes)
    {
        ulong size = GetFileSize(inode);
        if (inode.IsCompressed && size > (ulong)TotalBytes) return 0;
        inode = Own(inode);
        bool sparse = (inode.InternalFlags & Inode.InternalIsSparse) != 0;
        if (!sparse && size < 64UL << 20) return size; // her dosyanın parça listesini okumaya değmez
        foreach (var (start, end) in _tree.Missing(inode).Concat(holes ? _tree.Holes(inode) : [])) size -= Math.Min(size, end - start);
        return size;
    }

    // ---- Mac'e özgü ikinci parça (kaynak çatalı) ----

    /// <summary>Kaynak çatalı var ama kaydı okunamıyor.</summary>
    public const ulong UnknownFork = ulong.MaxValue;

    /// <summary>
    /// Dosyanın kaynak çatalının boyu; yoksa (sıkıştırılmış dosyadaki sıkıştırmanındır) 0, kaydı okunamıyorsa <see cref="UnknownFork"/>. 🔴 Hata
    /// VERMEZ: çatalı bozuk dosyanın veri çatalı yine kopyalanır.
    /// </summary>
    public ulong GetForkSize(Inode inode)
    {
        if (!inode.IsRegularFile || inode.IsCompressed) return 0;
        try { return OpenFork(Own(inode))?.Length ?? 0; }
        catch (ApfsException) { return UnknownFork; }
    }

    private IDataReader? OpenFork(Inode own)
    {
        var fork = _inner.OpenXattrStream(own.Id, Decmpfs.ResourceForkName);
        // APFS'te çatal ayrı bir kayıttır; kaybolduysa dosyanın kendi kaydındaki işaret kalır
        if (fork is null ? (own.InternalFlags & Inode.InternalHasRsrcFork) != 0 : fork.Length > (ulong)TotalBytes) throw ApfsException.Corrupt(CoreText.T("Recovery.ForkLost"));
        return fork is { Length: > 0 } ? fork : null;
    }

    /// <summary>
    /// AppleDouble dosyasında çataldan önceki bölüm, macOS'un kendi yazdığı gibi: başlık (26), iki girdi (2 × 12), Finder bilgisi (32), boş öznitelik
    /// başlığı ("ATTR") ve sıfırlar.
    /// </summary>
    public const int AppleDoubleHeader = 0xEE2;
    private const int FinderInfoAt = 50, FinderInfoLength = 32, AttributesAt = 84, AttributesLength = 36;

    /// <summary>
    /// İçeriği yalnız kaynak çatalında olan dosyanın yanına konacak "._ad" dosyası (AppleDouble, RFC 1740): Finder bilgisi (tür ve yaratıcı) ve çatal.
    /// Mac ikisini exFAT/FAT32 bellekten alırken birleştirir; bunun için öznitelik başlığı şart (RFC 1740'ın istediği kadarıyla yerinde okuyor ama
    /// kopyalarken atlıyor; macOS 27.3'te ölçüldü). Dosyanın kendi verisi varsa, çatalı yoksa ya da biçime sığmıyorsa (4 GB) null; çatalın
    /// kaydı okunamıyorsa hata.
    /// </summary>
    public IPartialReader? OpenAppleDouble(Inode inode)
    {
        if (!inode.IsRegularFile || inode.IsCompressed || GetFileSize(inode) != 0) return null;
        var own = Own(inode);
        if (OpenFork(own) is not { } fork || fork.Length > uint.MaxValue - AppleDoubleHeader) return null;
        var header = new byte[AppleDoubleHeader];
        void Put(int at, uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(at), value);
        Put(0, 0x00051607);
        Put(4, 0x00020000);
        "Mac OS X        "u8.CopyTo(header.AsSpan(8));
        header[25] = 2; // girdi sayısı
        "ATTR"u8.CopyTo(header.AsSpan(AttributesAt));
        Put(AttributesAt + 8, AppleDoubleHeader); // özniteliklerin sonu; ilk verinin yeri (öznitelik yok)
        Put(AttributesAt + 12, AttributesAt + AttributesLength);
        (uint Id, uint Offset, uint Length)[] entries = [(9, FinderInfoAt, AppleDoubleHeader - FinderInfoAt), (2, AppleDoubleHeader, (uint)fork.Length)];
        for (int i = 0; i < entries.Length; i++)
        {
            Put(26 + 12 * i, entries[i].Id);
            Put(30 + 12 * i, entries[i].Offset);
            Put(34 + 12 * i, entries[i].Length);
        }
        var missing = _tree.MissingFork(own).Where(m => m.Start < fork.Length).Select(m => (m.Start + AppleDoubleHeader, Math.Min(m.End, fork.Length) + AppleDoubleHeader)).ToList();
        try { if (_inner.ReadXattr(own.Id, "com.apple.FinderInfo", 4096) is { Length: >= FinderInfoLength } info) info.AsSpan(0, FinderInfoLength).CopyTo(header.AsSpan(FinderInfoAt)); }
        catch (ApfsException) { missing.Insert(0, (FinderInfoAt, FinderInfoAt + FinderInfoLength)); }
        return new Reader(new Joined(header, fork), fork.Length + AppleDoubleHeader, [.. missing], []);
    }

    private sealed class Joined(byte[] header, IDataReader rest) : IDataReader
    {
        public ulong Length => (ulong)header.Length + rest.Length;
        public int Read(ulong offset, Span<byte> buffer)
        {
            int first = offset < (ulong)header.Length ? Math.Min(buffer.Length, header.Length - (int)offset) : 0;
            if (first > 0) header.AsSpan((int)offset, first).CopyTo(buffer);
            return first == buffer.Length ? first : first + rest.Read(offset + (ulong)first - (ulong)header.Length, buffer[first..]);
        }
    }

    public string? ReadSymlinkTarget(ulong id) => _inner.ReadSymlinkTarget(Real(id));

    /// <summary>Dosyanın içeriği; bilinen eksikleri <see cref="IPartialReader.Missing"/>'de.</summary>
    public IDataReader OpenFile(Inode inode)
    {
        var own = Own(inode);
        var reader = _inner.OpenFile(own);
        ulong length = Math.Min(reader.Length, GetFileSize(own));
        var missing = _tree.Missing(own).Where(m => m.Start < length).Select(m => (m.Start, Math.Min(m.End, length))).ToArray();
        var holes = _tree.Holes(own).Where(h => h.Start < length).Select(h => (h.Start, Math.Min(h.End, length))).ToArray();
        return new Reader(reader, length, missing, holes);
    }

    // ---- Sürücüden kopyalayana ----

    /// <summary>
    /// Kurtarma sürücüsündeki her dosyanın listelenmeyen akışı: <see cref="Notes"/>. Sürücü dosya sisteminin kendisi bunları söyleyemez (WinFsp bağ
    /// sayısını iletmez, eksik yer ile gerçek deliği ayıramaz).
    /// </summary>
    public const string NotesStream = "Hashido.Recovery";
    /// <summary>İkinci akış: <see cref="OpenAppleDouble"/>'ın baytları (yalnız onu gerektiren dosyada).</summary>
    public const string ForkStream = "Hashido.ResourceFork";

    /// <summary>
    /// Aynı akış KÖK klasörde, dosyanın kimliğiyle: 255 karakterlik addan sonra akış adına yer kalmaz (Windows "ad geçersiz" der, 1.9.9).
    /// </summary>
    public static string StreamById(string stream, ulong id) => $"{stream}.{id:X}";

    /// <summary>Kökte istenen akış <see cref="StreamById"/> biçimindeyse dosyanın kimliği.</summary>
    public static ulong? IdOfStream(string requested, string stream) =>
        requested.Length > stream.Length + 1 && requested.StartsWith(stream, StringComparison.OrdinalIgnoreCase) && requested[stream.Length] == '.'
        && ulong.TryParse(requested.AsSpan(stream.Length + 1), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out ulong id) ? id : null;

    /// <summary>Kopyalayanın baştan bilmesi gerekenler: aynı dosyanın başka adı var mı, bilinen eksikler, gerçek delikler, kaynak çatalı.</summary>
    /// <param name="ForkSize"><see cref="GetForkSize"/>.</param>
    public sealed record Notes(bool Shared, IReadOnlyList<(ulong Start, ulong End)> Missing, IReadOnlyList<(ulong Start, ulong End)> Holes, ulong ForkSize = 0)
    {
        private const int Fixed = 4;

        public byte[] ToBytes()
        {
            var numbers = new List<ulong>(Fixed + 2 * (Missing.Count + Holes.Count)) { Shared ? 1UL : 0, (ulong)Missing.Count, (ulong)Holes.Count, ForkSize };
            foreach (var (start, end) in Missing.Concat(Holes)) numbers.AddRange([start, end]);
            return System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(numbers)).ToArray();
        }

        public static Notes Parse(ReadOnlySpan<byte> data)
        {
            var n = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data).ToArray();
            if (n.Length < Fixed || n[1] > int.MaxValue / 2 || n[2] > int.MaxValue / 2 || (ulong)n.Length != Fixed + 2 * (n[1] + n[2])) throw ApfsException.Corrupt(NotesStream);
            var ranges = Enumerable.Range(0, (n.Length - Fixed) / 2).Select(i => (n[Fixed + 2 * i], n[Fixed + 1 + 2 * i])).ToArray();
            return new Notes(n[0] != 0, ranges[..(int)n[1]], ranges[(int)n[1]..], n[3]);
        }
    }

    public Notes NotesOf(Inode inode)
    {
        var partial = (IPartialReader)OpenFile(inode);
        return new Notes(inode.ChildrenOrLinks > 1, partial.Missing, partial.Holes, GetForkSize(inode));
    }

    private sealed class Reader(IDataReader inner, ulong length, (ulong Start, ulong End)[] missing, (ulong Start, ulong End)[] holes) : IPartialReader
    {
        public ulong Length => length;
        public IReadOnlyList<(ulong Start, ulong End)> Missing => missing;
        public IReadOnlyList<(ulong Start, ulong End)> Holes => holes;

        public int Read(ulong offset, Span<byte> buffer)
        {
            if (offset >= length) return 0;
            buffer = buffer[..(int)Math.Min((ulong)buffer.Length, length - offset)];
            foreach (var (start, end) in missing)
                if (start < offset + (ulong)buffer.Length && offset < end) throw ApfsException.Corrupt(CoreText.T("Recovery.MissingRecord", start, end));
            return inner.Read(offset, buffer);
        }
    }

    public IEnumerable<(string Name, ushort Flags, byte[] Data)> ListXattrs(ulong id) => _virtual.ContainsKey(Real(id)) || Real(id) == LostId ? [] : _inner.ListXattrs(Real(id));
    public byte[]? ReadXattr(ulong id, string name, int maxSize = 64 * 1024 * 1024) => _inner.ReadXattr(Real(id), name, maxSize);
    public IDataReader? OpenXattrStream(ulong id, string name) => _inner.OpenXattrStream(Real(id), name);

    public void Dispose() => _tree.Dispose();
}
