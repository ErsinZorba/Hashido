using System.Text;
using Apfs.Container;
using Apfs.Util;

namespace Apfs.Volume;

/// <summary>APFS birimi (apfs_superblock_t) ve dosya sistemi ağacı üzerinde salt okunur işlemler.</summary>
public sealed class ApfsVolume : IFileVolume
{
    private readonly ApfsContainer _container;
    private readonly ObjectMap _omap;
    private readonly BTree.BTree _fsTree;

    // Önbellekler (disk salt okunur açıldığı için hiç bayatlamaz; sınırlar yalnızca bellek içindir).
    // Anlık görüntüde (1.9.8) küçük: canlı birimle birlikte birkaçı açık durabilir.
    private readonly LruCache<ulong, Inode> _inodes;
    private int _dirCapacity;
    private LruCache<ulong, DirectoryIndex> _dirs; // toplam girdi sayısı
    /// <summary>
    /// Klasör önbelleğine sığmayan (500.000 ya da daha çok girdili) son klasörün sıkı dizini: tek yuva, yenisi eskisinin
    /// yerine geçer. Önceden böyle bir klasörde her ad araması klasörün tamamını yeniden tarayıp dizinliyordu (Gezgin'de O(n²)).
    /// <see cref="MaxLargeDirectoryEntries"/>'ten büyüğü tutulmaz (bellek sınırı; eskisi gibi her seferinde taranır).
    /// </summary>
    private volatile LargeDirectory? _largeDir;
    private sealed record LargeDirectory(ulong Id, DirectoryIndex Index);
    internal const int MaxLargeDirectoryEntries = 2_000_000;
    private readonly LruCache<ulong, FileExtent[]> _extents;    // toplam extent sayısı

    /// <summary>Nesne haritasından okunacak en yeni işlem: canlı birimde kapsayıcının checkpoint'i, anlık görüntüde onunki.</summary>
    private readonly ulong _xid;
    /// <summary>Anlık görüntüde canlı birim (<see cref="OpenSnapshot"/>): nesne haritası ve şifreleyici onundur.</summary>
    private readonly ApfsVolume? _live;
    private readonly bool _ownsLive;

    private ApfsVolume(ApfsContainer container, ulong oid, ulong paddr, byte[] sb, Func<VolumeLockInfo, string?>? passwordProvider,
        Apfs.Crypto.VolumeKey? key = null, ApfsVolume? live = null, ulong xid = 0, bool ownsLive = false, SalvageSource? salvage = null)
    {
        _container = container;
        _live = live;
        _ownsLive = ownsLive;
        _xid = live is null ? container.Xid : xid;
        _inodes = new(live is null ? 65_536 : 8_192);
        _dirCapacity = live is null ? DirectoryIndex.CompactThreshold : 100_000;
        _dirs = new(_dirCapacity, d => d.Entries.Count + 1);
        _extents = new(live is null ? 1_000_000 : 100_000, e => e.Length + 1);
        RawSuperblock = sb;
        Oid = oid;
        Paddr = paddr;
        Index = Bin.U32(sb, 36);
        Features = Bin.U64(sb, 40);
        IncompatibleFeatures = Bin.U64(sb, 56);
        RootTreeType = Bin.U32(sb, 116);
        OmapOid = Bin.U64(sb, 128);
        RootTreeOid = Bin.U64(sb, 136);
        NumFiles = Bin.U64(sb, 184);
        NumDirectories = Bin.U64(sb, 192);
        NumSymlinks = Bin.U64(sb, 200);
        AllocatedBlocks = Bin.U64(sb, 88);
        Uuid = Bin.Uuid(sb, 240);
        FsFlags = Bin.U64(sb, 264);
        Name = Bin.Utf8Z(Bin.Slice(sb, 704, 256));
        Role = Bin.U16(sb, 964);
        LastModTimeNs = (long)Bin.U64(sb, 256);
        // apfs_er_state_oid; dönüşüm blokların bugünkü hâlini değiştirir: anlık görüntüde de canlı birimin durumu geçerli
        Rolling = live is not null ? live.Rolling : EncryptionRolling.Read(container.Reader, Bin.U64(sb, 976), salvage is not null);

        if (IsSealed)
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Volume.SealedSystemVolume", Name));
        if ((RootTreeType & ApfsConstants.ObjectTypeFlagsMask) != ApfsConstants.ObjVirtual)
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Volume.PhysicalFsTree"));

        if (live is not null)
        {
            Crypto = live.Crypto;
            _omap = live._omap;
            var (snapRoot, snapEncrypted) = ResolveVirtual(RootTreeOid);
            _fsTree = new BTree.BTree(container.Reader, snapRoot, ApfsConstants.TypeFsTree, ResolveVirtual, snapEncrypted, Crypto);
            return;
        }

        if (IsEncrypted && key is not null)
        {
            if (key.VolumeUuid != Uuid) throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.T("Volume.KeyNotForVolume", Name));
            Crypto = key.CreateCrypto(container.BlockSize);
        }
        else if (IsEncrypted)
        {
            var info = new VolumeLockInfo(oid, Name, Uuid, Role, Apfs.Crypto.VolumeKeys.GetPasswordHint(container, Uuid));
            string? password = passwordProvider?.Invoke(info);
            if (password is null)
                throw new ApfsException(ApfsErrorCode.Encrypted,
                    CoreText.T("Volume.LockedName", Name, (info.Hint is null ? "" : CoreText.T("Volume.PasswordHintSuffix", info.Hint))));
            Crypto = new Apfs.Crypto.VolumeCrypto(Apfs.Crypto.VolumeKeys.Unlock(container, Uuid, password), container.BlockSize);
        }

        if (salvage is not null)
        {
            (_omap, _fsTree) = (null!, null!); // kayıtlar ağaçtan değil, kurtarma motorunun topladığı yapraklardan
            _sessionScan = salvage.Scan;
            _reviewExtents = salvage.ReviewExtents;
            return;
        }

        try
        {
            _omap = new ObjectMap(container.Reader, OmapOid);
            var (rootPaddr, rootEncrypted) = ResolveVirtual(RootTreeOid);
            _fsTree = new BTree.BTree(container.Reader, rootPaddr, ApfsConstants.TypeFsTree, ResolveVirtual, rootEncrypted, Crypto);
        }
        catch
        {
            Crypto?.Dispose(); // açılamayan birimin şifreleyicisi bellekte kalmasın
            throw;
        }
    }

    /// <summary>
    /// Şifreli birimin şifreleyicisini (VEK'ten türetilmiş AES anahtarları) atar — 1.9.1; önceden GC'ye dek bellekte kalıyordu
    /// ("anahtar bellekte kalmasın" amacına ters). Birimi açan atar: salt okunur sürücü ayrılınca (<c>ApfsMount</c>), yazma oturumu
    /// biterken oturumun görüntüsü (<c>VolumeWriter.ReleaseKey</c>), tam denetim ve komut satırı işi bitince. Atıldıktan sonra şifreli
    /// düğüm ve veri okunamaz. Şifresiz birimde etkisiz; birden çok çağrı zararsız. Anlık görüntünün şifreleyicisi canlı birimindir: onu atmak
    /// yalnız <see cref="OpenSnapshot"/> öyle istendiyse canlı birimi de atar.
    /// </summary>
    public void Dispose()
    {
        if (_live is null) Crypto?.Dispose();
        else if (_ownsLive) _live.Dispose();
    }

    /// <summary>Süren şifreleme dönüşümü (macOS birimi şifrelerken yarıda kaldıysa); yoksa null.</summary>
    public EncryptionRolling? Rolling { get; }

    /// <summary>Kilidi açılmış şifreli birimin şifre çözücüsü; şifresiz birimde null.</summary>
    public Apfs.Crypto.VolumeCrypto? Crypto { get; }

    public ulong Oid { get; }
    public ulong Paddr { get; }
    public uint Index { get; }
    public string Name { get; }
    public Guid Uuid { get; }
    public ushort Role { get; }
    public ulong Features { get; }
    public ulong IncompatibleFeatures { get; }
    public ulong FsFlags { get; }
    public uint RootTreeType { get; }
    public ulong OmapOid { get; }
    public ulong RootTreeOid { get; }
    public ulong NumFiles { get; }
    public ulong NumDirectories { get; }
    public ulong NumSymlinks { get; }
    public ulong AllocatedBlocks { get; }
    public long LastModTimeNs { get; }

    public ApfsContainer Container => _container;
    public string FormatName => "APFS";
    public long TotalBytes => (long)_container.Superblock.BlockCount * _container.BlockSize;
    public long FreeBytes => _container.FreeBytes;
    public bool IsCaseInsensitive => (IncompatibleFeatures & ApfsConstants.ApfsIncompatCaseInsensitive) != 0;
    public bool IsNormalizationInsensitive => (IncompatibleFeatures & ApfsConstants.ApfsIncompatNormalizationInsensitive) != 0;
    public bool IsSealed => (IncompatibleFeatures & ApfsConstants.ApfsIncompatSealedVolume) != 0;
    /// <summary>Yazılımla şifrelenmiş birim (apfs_fs_flags'in alt iki biti APFS_FS_UNENCRYPTED değilse; apfs-fuse ile aynı kural).</summary>
    public bool IsEncrypted => (FsFlags & 3) != ApfsConstants.ApfsFsUnencrypted;

    /// <summary>
    /// Kullanıcının dosyalarını taşıyan birim mi? Rolsüz, Kullanıcı, Veri ve Yedek birimleri varsayılan olarak bağlanır;
    /// Sistem, Önyükleme, Kurtarma, VM gibi macOS'un iç birimleri gizlenir (CLI'da --all ile bağlanabilir).
    /// </summary>
    public bool IsUserVisible => IsUserVisibleRole(Role);

    public static bool IsUserVisibleRole(ushort role) =>
        role is ApfsConstants.RoleNone or ApfsConstants.RoleUser or ApfsConstants.RoleData or ApfsConstants.RoleBackup;

    public string RoleName => RoleNameOf(Role);

    /// <summary>Rolün kullanıcı dilindeki adı (rolsüz birimde boş).</summary>
    public static string RoleNameOf(ushort role) => role switch
    {
        ApfsConstants.RoleNone => "",
        ApfsConstants.RoleSystem => CoreText.U("Volume.RoleSystem"),
        ApfsConstants.RoleUser => CoreText.U("Volume.RoleUser"),
        ApfsConstants.RoleRecovery => CoreText.U("Volume.RoleRecovery"),
        ApfsConstants.RoleVm => CoreText.U("Volume.RoleVm"),
        ApfsConstants.RolePreboot => CoreText.U("Volume.RolePreboot"),
        ApfsConstants.RoleInstaller => CoreText.U("Volume.RoleInstaller"),
        ApfsConstants.RoleData => CoreText.U("Volume.RoleData"),
        ApfsConstants.RoleUpdate => CoreText.U("Volume.RoleUpdate"),
        ApfsConstants.RoleBackup => CoreText.U("Volume.RoleBackup"),
        _ => $"0x{role:x}",
    };

    /// <summary>
    /// Açılamayan birimin rolünü yalnız süper bloğundan okur (kilit, ağaç ya da mühür denetimi yok). Süper blok okunamazsa ya da
    /// APSB değilse null: rolü bilinmeyen birim hata olarak kalır.
    /// </summary>
    public static ushort? TryReadRole(ApfsContainer container, ulong oid)
    {
        try
        {
            var sb = container.Reader.ReadObject(container.Omap.Resolve(oid, container.Xid).Paddr, ApfsConstants.TypeFs, oid);
            return Bin.U32(sb, 32) == ApfsConstants.ApfsMagic ? Bin.U16(sb, 964) : null;
        }
        catch (ApfsException) { return null; }
    }

    /// <summary>
    /// Birimi açar. Şifreli birimde <paramref name="passwordProvider"/> çağrılır (null dönerse veya verilmemişse Encrypted hatası,
    /// parola yanlışsa WrongPassword hatası; ikisi de ipucunu içerir).
    /// </summary>
    public static ApfsVolume Open(ApfsContainer container, ulong oid, Func<VolumeLockInfo, string?>? passwordProvider = null)
    {
        var loc = container.Omap.Resolve(oid, container.Xid);
        var sb = container.Reader.ReadObject(loc.Paddr, ApfsConstants.TypeFs, oid);
        if (Bin.U32(sb, 32) != ApfsConstants.ApfsMagic)
            throw ApfsException.Corrupt(CoreText.T("Volume.NoApsbMagic", oid));
        return new ApfsVolume(container, oid, loc.Paddr, sb, passwordProvider);
    }

    /// <summary>
    /// Birimi kilidi önceden açılmış anahtarla açar (parola sorulmaz). Şifresiz birimde anahtar yok sayılır; anahtar başka birimin
    /// ise InvalidArgument, yanlışsa ilk düğümde sağlama hatası.
    /// </summary>
    public static ApfsVolume Open(ApfsContainer container, ulong oid, Apfs.Crypto.VolumeKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var loc = container.Omap.Resolve(oid, container.Xid);
        var sb = container.Reader.ReadObject(loc.Paddr, ApfsConstants.TypeFs, oid);
        if (Bin.U32(sb, 32) != ApfsConstants.ApfsMagic)
            throw ApfsException.Corrupt(CoreText.T("Volume.NoApsbMagic", oid));
        return new ApfsVolume(container, oid, loc.Paddr, sb, null, key);
    }

    // ---- Kurtarma (1.9.8; okuma yolu bunları kullanmaz) ----

    /// <summary>Kayıtların ağaç dışındaki kaynağı: tarama işlevi ve okunan parça listesine eksikleri ekleyen işlev (akış kimliği, sıralı liste).</summary>
    internal sealed record SalvageSource(Func<Func<ReadOnlySpan<byte>, int>, IEnumerable<BTree.BTreeEntry>> Scan, Action<ulong, List<FileExtent>> ReviewExtents);

    private readonly Action<ulong, List<FileExtent>>? _reviewExtents;

    /// <summary>Kurtarma motorunun bulduğu süper bloktan birim: nesne haritası ve ağaç açılmaz, kayıtlar <paramref name="source"/>'tan.</summary>
    internal static ApfsVolume OpenSalvaged(ApfsContainer container, ulong oid, ulong paddr, byte[] sb, Apfs.Crypto.VolumeKey? key, SalvageSource source) =>
        new(container, oid, paddr, sb, null, key, salvage: source);

    private (ulong Paddr, bool Encrypted) ResolveVirtual(ulong oid)
    {
        var v = _omap.Resolve(oid, _xid);
        return (v.Paddr, v.IsEncrypted);
    }

    // ---- Anlık görüntüler (1.9.8) ----

    private readonly Lock _snapshotLock = new();
    private IReadOnlyList<ApfsSnapshot>? _snapshots;
    private readonly List<string> _snapshotWarnings = [];

    /// <summary>
    /// Birimin okunabilir anlık görüntüleri, eskiden yeniye (ilk çağrıda bir kez okunur). Liste okunamazsa boş, nedeni
    /// <see cref="SnapshotWarnings"/>'te; anlık görüntünün kendisinde boş.
    /// </summary>
    public IReadOnlyList<ApfsSnapshot> Snapshots
    {
        get
        {
            lock (_snapshotLock)
                return _snapshots ??= _live is not null ? [] : ApfsSnapshot.ReadAll(_container.Reader, SnapMetaTreeOid, _snapshotWarnings);
        }
    }

    /// <summary>Anlık görüntü listesinin uyarıları (günlük için).</summary>
    public IReadOnlyList<string> SnapshotWarnings
    {
        get { _ = Snapshots; return _snapshotWarnings; }
    }

    /// <summary>
    /// Anlık görüntüyü ayrı bir birim olarak açar: aynı kapsayıcı, bu birimin nesne haritası ve şifreleyicisi, o anın süper bloğu ve
    /// işlem numarası. Şifreleyici bu birimindir: bu birim atılınca şifreli anlık görüntü de okunamaz.
    /// </summary>
    /// <param name="ownsThis">true: anlık görüntü atılınca bu birim de atılır (yalnız anlık görüntüyle çalışan çağıran için).</param>
    public ApfsVolume OpenSnapshot(ApfsSnapshot snapshot, bool ownsThis = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_live is not null) throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.T("Volume.SnapshotMismatch", snapshot.Name));
        // Fiziksel nesne: kimliği kendi adresidir
        var sb = _container.Reader.ReadObject(snapshot.SuperblockPaddr, ApfsConstants.TypeFs, snapshot.SuperblockPaddr);
        if (Bin.U32(sb, 32) != ApfsConstants.ApfsMagic || Bin.Uuid(sb, 240) != Uuid || Bin.U64(sb, 16) > snapshot.Xid || snapshot.Xid > _container.Xid)
            throw ApfsException.Corrupt(CoreText.T("Volume.SnapshotMismatch", snapshot.Name));
        return new ApfsVolume(_container, Oid, snapshot.SuperblockPaddr, sb, null, live: this, xid: snapshot.Xid, ownsLive: ownsThis);
    }

    // ---- Kayıt erişimi ----

    private IEnumerable<BTree.BTreeEntry> Records(ulong oid, JType type) =>
        _sessionScan is { } scan ? scan(k => JKey.ComparePrefix(k, oid, type)) : _fsTree.Scan(k => JKey.ComparePrefix(k, oid, type));

    // ---- Yazma oturumunun görüntüsü (okuma yolu bunları kullanmaz) ----

    private Func<Func<ReadOnlySpan<byte>, int>, IEnumerable<BTree.BTreeEntry>>? _sessionScan;

    /// <summary>
    /// Bu birim nesnesini bir yazma oturumunun güncel görüntüsü yapar: kayıtlar diskteki ağaçtan değil oturumun bellekteki
    /// ağacından okunur. Değişen kayıtların önbellekleri <see cref="InvalidateRecord"/> ile düşürülür.
    /// </summary>
    internal void UseSessionSource(Func<Func<ReadOnlySpan<byte>, int>, IEnumerable<BTree.BTreeEntry>> scan)
    {
        _sessionScan = scan;
        _inodes.Clear();
        _dirs.Clear();
        _largeDir = null;
        _extents.Clear();
    }

    /// <summary>Test: klasör önbelleğinin sınırı (büyük klasör yolunu küçük görüntüyle denemek için).</summary>
    internal void LimitDirectoryCache(int entries)
    {
        _dirCapacity = entries;
        _dirs = new(entries, d => d.Entries.Count + 1);
        _largeDir = null;
    }

    /// <summary>Test: büyük klasör yuvasındaki klasör (yoksa null).</summary>
    internal ulong? LargeDirectoryId => _largeDir?.Id;

    /// <summary>Yazıcı bir dizin girdisi ekledi/değiştirdi: önbellekteki klasör dizini yerinde güncellenir (yeniden kurulmaz).</summary>
    internal void SessionDirAdd(ulong dirId, DirEntry e)
    {
        if (_dirs.TryGet(dirId, out var idx)) idx.SessionAdd(e);
        else if (_largeDir is { } big && big.Id == dirId) big.Index.SessionAdd(e);
    }

    /// <summary>Yazıcı bir dizin girdisini sildi.</summary>
    internal void SessionDirRemove(ulong dirId, string name)
    {
        if (_dirs.TryGet(dirId, out var idx)) idx.SessionRemove(name);
        else if (_largeDir is { } big && big.Id == dirId) big.Index.SessionRemove(name);
    }

    /// <summary>Dizin girdisi anahtarındaki ad (karmalı ya da karmasız).</summary>
    internal static string DrecKeyName(byte[] key)
    {
        int hashedLen = (int)(Bin.U32(key, 8) & 0x3FF);
        if (12 + hashedLen == key.Length) return Bin.Utf8NameZ(Bin.Slice(key, 12, hashedLen));
        return Bin.Utf8NameZ(Bin.Slice(key, 10, Bin.U16(key, 8)));
    }

    /// <summary>Yazıcı bir kaydı değiştirdiğinde: ilgili önbellek girdisini düşürür.</summary>
    internal void InvalidateRecord(JType type, ulong id)
    {
        switch (type)
        {
            case JType.Inode or JType.Xattr: _inodes.Remove(id); break; // xattr: inode'un Windows nitelikleri
            case JType.DirRec:
                _dirs.Remove(id);
                if (_largeDir?.Id == id) _largeDir = null;
                break;
            case JType.FileExtent: _extents.Remove(id); break;
        }
    }

    public Inode GetInode(ulong id) =>
        TryGetInode(id) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");

    public Inode? TryGetInode(ulong id)
    {
        if (_inodes.TryGet(id, out var cached)) return cached;
        // Inode ve xattr kayıtları anahtar sırasında ardışık (tür 3, 4): tek inişte inode ve Windows nitelik xattr'ı (1.9.4; klasör
        // listesinde dosya başına ikinci bir arama olmasın)
        Inode? ino = null;
        foreach (var e in RecordRange(id, JType.Inode, JType.Xattr))
        {
            if (JKey.Type(e.Key) == JType.Inode) { ino = Inode.Parse(id, e.Value); continue; }
            if (ino is null || e.Key.Length < 10 || e.Value.Length < 4) continue;
            if ((Bin.U16(e.Value, 0) & XattrDataEmbedded) == 0) continue;
            if (Bin.Utf8Z(Bin.Slice(e.Key, 10, Math.Min(Bin.U16(e.Key, 8), e.Key.Length - 10))) != WindowsStreams.AttributesXattr) continue;
            ino.WindowsAttributes = WindowsStreams.ParseAttributes(Bin.Slice(e.Value, 4, Math.Min(Bin.U16(e.Value, 2), e.Value.Length - 4)));
        }
        if (ino is not null) _inodes.Add(id, ino);
        return ino;
    }

    /// <summary>Nesnenin <paramref name="first"/>…<paramref name="last"/> türlerindeki kayıtları (anahtar sırasıyla).</summary>
    private IEnumerable<BTree.BTreeEntry> RecordRange(ulong oid, JType first, JType last)
    {
        int Compare(ReadOnlySpan<byte> k)
        {
            ulong kOid = JKey.ObjId(k);
            if (kOid != oid) return kOid < oid ? -1 : 1;
            var t = JKey.Type(k);
            return t < first ? -1 : t > last ? 1 : 0;
        }
        return _sessionScan is { } scan ? scan(Compare) : _fsTree.Scan(Compare);
    }

    public Inode Root => GetInode(Inode.RootDirId);

    /// <summary>Klasördeki girdiler (B-ağacı sırasıyla; önbellekten).</summary>
    public IReadOnlyList<DirEntry> ListDirectory(ulong dirId) => GetDirectory(dirId).Entries;

    /// <summary>
    /// Klasörün tamamı bir kez taranır ve ada göre dizinlenir; sonraki aramalar O(1). Önbelleğe sığmayan büyük klasör sıkı
    /// dizinle tek yuvada tutulur (<see cref="_largeDir"/>). Üretim kilit dışında: aynı klasör iki kez kurulabilir (zararsız).
    /// </summary>
    public DirectoryIndex GetDirectory(ulong dirId)
    {
        if (_dirs.TryGet(dirId, out var idx)) return idx;
        if (_largeDir is { } big && big.Id == dirId) return big.Index;
        var list = ScanDirectory(dirId).ToList();
        bool large = list.Count + 1 > _dirCapacity; // önbelleğin ağırlığıyla aynı ölçü: sığmayan büyük sayılır
        idx = new DirectoryIndex(list, IsCaseInsensitive, compact: large);
        if (!large) _dirs.Add(dirId, idx);
        else if (list.Count <= MaxLargeDirectoryEntries) _largeDir = new LargeDirectory(dirId, idx);
        return idx;
    }

    /// <summary>Teşhis: klasördeki karmalı anahtarların (ad, diskteki karma) çiftleri. Karmasız anahtarlı birimde boş.</summary>
    public IEnumerable<(string Name, uint StoredHash)> ListDirectoryHashes(ulong dirId)
    {
        foreach (var e in Records(dirId, JType.DirRec))
        {
            int hashedLen = (int)(Bin.U32(e.Key, 8) & 0x3FF);
            if (12 + hashedLen != e.Key.Length) continue;
            yield return (Bin.Utf8NameZ(Bin.Slice(e.Key, 12, hashedLen)), Bin.U32(e.Key, 8) >> 10);
        }
    }

    private IEnumerable<DirEntry> ScanDirectory(ulong dirId)
    {
        foreach (var e in Records(dirId, JType.DirRec))
        {
            var entry = ParseDirRec(e.Key, e.Value);
            if (entry is not null) yield return entry;
        }
    }

    /// <summary>
    /// j_drec_hashed_key_t (8 + 4 + ad) veya j_drec_key_t (8 + 2 + ad). Hangisi olduğu anahtar uzunluğundan çıkarılır;
    /// böylece birim bayrakları tuhaf olsa bile doğru okunur.
    /// </summary>
    internal static DirEntry? ParseDirRec(byte[] key, byte[] val)
    {
        string name;
        int hashedLen = (int)(Bin.U32(key, 8) & 0x3FF);
        int plainLen = Bin.U16(key, 8);
        if (12 + hashedLen == key.Length)
            name = Bin.Utf8NameZ(Bin.Slice(key, 12, hashedLen));
        else if (10 + plainLen == key.Length)
            name = Bin.Utf8NameZ(Bin.Slice(key, 10, plainLen));
        else
            throw ApfsException.Corrupt(CoreText.T("Volume.DirEntryKeyLength"));
        if (val.Length < 18) throw ApfsException.Corrupt(CoreText.T("Volume.DirEntryValueShort"));
        ulong fileId = Bin.U64(val, 0);
        long added = (long)Bin.U64(val, 8);
        var type = (DirEntryType)(Bin.U16(val, 16) & 0xF);
        if (name.Length == 0) return null;
        return new DirEntry(name, fileId, type, added);
    }

    /// <summary>Bir veri akışının extent'leri, mantıksal ofsete göre sıralı (önbellekten).</summary>
    public FileExtent[] GetExtents(ulong privateId) =>
        _extents.GetOrAdd(privateId, id => ScanExtents(id).ToArray());

    private List<FileExtent> ScanExtents(ulong privateId)
    {
        var list = new List<FileExtent>();
        foreach (var e in Records(privateId, JType.FileExtent))
        {
            if (e.Key.Length < 16 || e.Value.Length < 24) throw ApfsException.Corrupt(CoreText.T("Volume.FileExtentShort"));
            ulong logical = Bin.U64(e.Key, 8);
            ulong lenAndFlags = Bin.U64(e.Value, 0);
            ulong len = lenAndFlags & 0x00FFFFFFFFFFFFFF;
            list.Add(new FileExtent(logical, len, Bin.U64(e.Value, 8), Bin.U64(e.Value, 16)));
        }
        list.Sort((a, b) => a.LogicalOffset.CompareTo(b.LogicalOffset));
        _reviewExtents?.Invoke(privateId, list);
        return list;
    }

    /// <summary>Genişletilmiş öznitelikler: ad → (bayraklar, veri). Veri akışında tutulanlar için veri, j_xattr_dstream_t'dir.</summary>
    public IEnumerable<(string Name, ushort Flags, byte[] Data)> ListXattrs(ulong id)
    {
        foreach (var e in Records(id, JType.Xattr))
        {
            int nameLen = Bin.U16(e.Key, 8);
            string name = Bin.Utf8Z(Bin.Slice(e.Key, 10, nameLen));
            ushort flags = Bin.U16(e.Value, 0);
            int dataLen = Bin.U16(e.Value, 2);
            yield return (name, flags, Bin.Slice(e.Value, 4, dataLen).ToArray());
        }
    }

    public const ushort XattrDataStream = 0x1;
    public const ushort XattrDataEmbedded = 0x2;

    /// <summary>Bir özniteliğin içeriğini okur (gömülü veya veri akışında). Yoksa null.</summary>
    public byte[]? ReadXattr(ulong id, string name, int maxSize = 64 * 1024 * 1024)
    {
        foreach (var (n, flags, data) in ListXattrs(id))
        {
            if (!string.Equals(n, name, StringComparison.Ordinal)) continue;
            if ((flags & XattrDataEmbedded) != 0) return data;
            if ((flags & XattrDataStream) != 0)
            {
                if (data.Length < 16) throw ApfsException.Corrupt(CoreText.T("Volume.XattrDstreamShort"));
                ulong streamId = Bin.U64(data, 0);
                ulong size = Bin.U64(data, 8);
                if (size > (ulong)maxSize) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Volume.XattrTooLarge", size));
                var reader = new FileDataReader(this, GetExtents(streamId), size, streamId);
                // Ayırmadan önce: öznitelik akışı ayrılan alandan büyük olamaz (diskteki boy yüzünden boşuna büyük ayırma yok)
                if (size > reader.CoveredLength) throw ApfsException.Corrupt(CoreText.T("Volume.DataBeyondAllocation", size, reader.CoveredLength));
                var buf = new byte[size];
                reader.Read(0, buf);
                return buf;
            }
            throw ApfsException.Corrupt(CoreText.T("Volume.XattrUnknownStorage", name));
        }
        return null;
    }

    /// <summary>Sembolik bağ hedefinin üst sınırı (macOS'ta PATH_MAX 1024; önceden 64 MiB'a dek ayrılıyordu).</summary>
    public const int MaxSymlinkTarget = 4096;

    /// <summary>Sembolik bağın hedefi.</summary>
    public string? ReadSymlinkTarget(ulong id)
    {
        var data = ReadXattr(id, "com.apple.fs.symlink", MaxSymlinkTarget);
        return data is null ? null : Bin.Utf8Z(data);
    }

    /// <summary>
    /// "/" ayraçlı APFS yolunu çözümler. APFS adlarında "\" geçerli bir karakter olduğundan ayraç sayılmaz.
    /// Ad karşılaştırması birimin kurallarına uyar (bkz. <see cref="DirectoryIndex"/>).
    /// </summary>
    public Inode Lookup(string path) =>
        LookupComponents(path.Split('/', StringSplitOptions.RemoveEmptyEntries), out _);

    /// <summary>Ad bileşenlerinden yol çözümler; <paramref name="actualNames"/> diskteki gerçek adları döndürür.</summary>
    public Inode LookupComponents(IReadOnlyList<string> components, out List<string> actualNames)
    {
        actualNames = new List<string>(components.Count);
        var current = Root;
        foreach (var part in components)
        {
            if (!current.IsDirectory)
                throw new ApfsException(ApfsErrorCode.NotFound, string.Join('/', components));
            var entry = FindEntry(current.Id, part) ?? throw new ApfsException(ApfsErrorCode.NotFound, string.Join('/', components));
            actualNames.Add(entry.Name);
            current = GetInode(entry.FileId);
        }
        return current;
    }

    public DirEntry? FindEntry(ulong dirId, string name) => GetDirectory(dirId).Find(name);

    /// <summary>Dosyanın veri okuyucusu; sıkıştırılmış dosyalarda içerik okundukça açılır. İçeriği yalnız bulutta olan dosya açılmaz.</summary>
    public IDataReader OpenFile(Inode inode)
    {
        if (inode.IsDirectory)
            throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.T("Volume.DirectoryAsFile"));
        if (inode.IsDataless)
            throw ApfsException.ContentNotOnDisk();
        if (inode.IsCompressed)
            return Compression.Decmpfs.Open(this, inode);
        var extents = inode.HasDataStream ? GetExtents(inode.PrivateId) : [];
        return new FileDataReader(this, extents, inode.DataSize, inode.PrivateId);
    }

    /// <summary>
    /// Dosyanın kullanıcıya görünen boyutu. Sıkıştırılmış dosyada açılmış boyut: inode'daki uncompressed_size
    /// (INODE_HAS_UNCOMPRESSED_SIZE varsa) veya decmpfs başlığı. Okunamazsa 0 (dosya listede yine görünür).
    /// </summary>
    public ulong GetFileSize(Inode inode) => Math.Min(GetRawFileSize(inode), MaxFileSize);

    /// <summary>Görünen boyutun üst sınırı: Windows ve .NET boyutu işaretli 64 bit tutar (2^63 üstü negatif görünüyordu).
    /// Böyle bir dosya zaten bozuktur; okunabilen kısmı okuyucunun sınırlarıyla belirlenir.</summary>
    public const ulong MaxFileSize = long.MaxValue;

    private ulong GetRawFileSize(Inode inode)
    {
        if (!inode.IsCompressed) return inode.DataSize;
        if (inode.HasUncompressedSize) return inode.UncompressedSize;
        try
        {
            var attr = ReadXattr(inode.Id, Compression.Decmpfs.AttrName, maxSize: 64 * 1024);
            return attr is null ? 0 : Compression.Decmpfs.ParseHeader(attr).UncompressedSize;
        }
        catch (ApfsException e) when (e.Code is not ApfsErrorCode.IoError)
        {
            return 0;
        }
    }

    /// <summary>Veri akışında saklanan bir özniteliğin (ör. kaynak çatalı) okuyucusu; gömülü öznitelikler için bellek okuyucusu.</summary>
    public IDataReader? OpenXattrStream(ulong id, string name)
    {
        foreach (var (n, flags, data) in ListXattrs(id))
        {
            if (!string.Equals(n, name, StringComparison.Ordinal)) continue;
            if ((flags & XattrDataStream) != 0)
            {
                if (data.Length < 16) throw ApfsException.Corrupt(CoreText.T("Volume.XattrDstreamShort"));
                return new FileDataReader(this, GetExtents(Bin.U64(data, 0)), Bin.U64(data, 8), Bin.U64(data, 0));
            }
            if ((flags & XattrDataEmbedded) != 0) return new EmbeddedReader(data);
            throw ApfsException.Corrupt(CoreText.T("Volume.XattrUnknownStorage", name));
        }
        return null;
    }

    private sealed class EmbeddedReader(byte[] data) : IDataReader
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

    internal ObjectReader Reader => _container.Reader;

    // ---- Tam denetleyicinin erişimi (okuma yolu kullanmaz) ----

    /// <summary>apfs_superblock_t ham baytları.</summary>
    internal byte[] RawSuperblock { get; }
    internal ObjectMap Omap => _omap;
    internal BTree.BTree FsTree => _fsTree;
    internal ulong ExtentRefTreeOid => Bin.U64(RawSuperblock, 144);
    internal uint ExtentRefTreeType => Bin.U32(RawSuperblock, 120);
    internal ulong SnapMetaTreeOid => Bin.U64(RawSuperblock, 152);
    internal uint SnapMetaTreeType => Bin.U32(RawSuperblock, 124);
    internal ulong NextObjId => Bin.U64(RawSuperblock, 176);
    internal ulong NumOtherFsObjects => Bin.U64(RawSuperblock, 208);
    internal ulong NumSnapshots => Bin.U64(RawSuperblock, 216);

    /// <summary>Dosya sistemi ağacının bütün kayıtları, anahtar sırasıyla.</summary>
    internal IEnumerable<BTree.BTreeEntry> AllRecords() => _fsTree.Scan(_ => 0);
}
