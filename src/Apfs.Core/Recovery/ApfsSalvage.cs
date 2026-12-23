using System.Buffers.Binary;
using Apfs.Container;
using Apfs.Crypto;
using Apfs.IO;
using Apfs.Util;
using Apfs.Volume;
using Apfs.Write;

namespace Apfs.Recovery;

/// <summary>
/// Bozuk APFS kapsayıcısından okuma (1.9.8). Sırası: halkadaki bütün geçerli süper bloklar → birim başına haritası okunabilen ilk checkpoint →
/// ağaç hoşgörüyle gezilir (<see cref="ApfsNodes"/>) → istenirse kapsayıcının tamamı taranıp kayıp aralıklar eski yapraklarla doldurulur.
/// 🔴 Güncel sayılan her kayıt, en yeni olduğu KANITLANMIŞ checkpoint'in ağacından ya da nesne haritasından gelir (<see cref="IsNewest"/>);
/// kalan her şey "eski kayıt"tır: dosya verisinde sağlama yoktur, boşalmış bloklar başka dosyalarla dolmuş olabilir.
/// </summary>
internal sealed class ApfsSalvage
{
    /// <summary>Güvenilen en büyük tanımlayıcı halkası (blok), <see cref="ApfsContainer"/>'ınki gibi.</summary>
    private const uint MaxRing = 8192;
    private const int CacheBytes = 64 << 20;

    private readonly IBlockDevice _device;
    private readonly ObjectReader _reader;
    private readonly List<NxSuperblock> _superblocks; // yalnız bu kapsayıcınınkiler, en yeni önce
    private readonly bool _newestProven;
    private readonly Dictionary<ulong, (Dictionary<ulong, ApfsNodes.Place> Map, bool Complete)?> _containerMaps = [];

    /// <summary>Birimin seçilen hâli: süper bloğu ve nesne haritası (kimlik → yer).</summary>
    /// <param name="Newest">Kapsayıcının bilinen en yeni checkpoint'inden; false: daha yeni bir hâli diskte bulunabilir.</param>
    internal sealed record Found(NxSuperblock Container, ulong Address, byte[] Superblock, Dictionary<ulong, ApfsNodes.Place> Map, bool MapComplete, bool Old, bool Newest)
    {
        public ulong Xid => Bin.U64(Superblock, 16);
        public ulong RootOid => Bin.U64(Superblock, 136);
    }

    internal sealed class VolumeState(int index, ulong oid) : IDisposable
    {
        public int Index { get; } = index;
        public ulong Oid { get; } = oid;
        public Found? Found;
        public VolumeKey? Key;
        public VolumeCrypto? Crypto;
        public ApfsNodes.Walk? Walk;
        public List<FoundLeaf> OldLeaves = [];
        public bool Scanned;
        public void Dispose()
        {
            Key?.Dispose();
            Crypto?.Dispose();
        }
    }

    public List<VolumeState> Volumes { get; }
    /// <summary>Hangi birimin olduğu anlaşılamadığı için kullanılmayan eski yaprak sayısı.</summary>
    public int UnassignedLeaves { get; private set; }

    private ApfsSalvage(IBlockDevice device, List<NxSuperblock> superblocks, int cacheBytes)
    {
        _device = device;
        _superblocks = superblocks;
        _reader = new ObjectReader(device, superblocks[0].BlockSize, cacheBytes / (int)superblocks[0].BlockSize);
        _newestProven = IsNewest(superblocks[0]);
        Volumes = superblocks[0].FsOids.Distinct().Select((oid, i) => new VolumeState(i, oid)).ToList();
        foreach (var v in Volumes) v.Found = Locate(v.Oid);
    }

    /// <summary>Kapsayıcının hiçbir süper bloğu okunamıyorsa <see cref="ApfsErrorCode.NoValidCheckpoint"/>.</summary>
    /// <param name="cacheBytes">Yalnız testler küçültür.</param>
    public static ApfsSalvage Open(IBlockDevice device, int cacheBytes = CacheBytes)
    {
        var found = Superblocks(device);
        if (found.Count == 0) throw new ApfsException(ApfsErrorCode.NoValidCheckpoint);
        if ((found[0].IncompatibleFeatures & ApfsConstants.NxIncompatFusion) != 0)
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Container.FusionDrive"));
        if ((found[0].IncompatibleFeatures & ApfsConstants.NxIncompatVersion2) == 0)
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Container.OldApfsVersion"));
        return new ApfsSalvage(device, found, cacheBytes);
    }

    // ---- Checkpoint'ler ----

    private static byte[]? TryBlock(IBlockDevice device, long offset, uint size)
    {
        var b = new byte[size];
        try { device.Read(offset, b); return b; }
        catch (ApfsException) { return null; }
    }

    /// <summary>Sağlaması tutan kapsayıcı süper bloğu; değilse null.</summary>
    internal static NxSuperblock? ValidSuperblock(byte[]? b, ulong address)
    {
        try
        {
            if (b is null || Bin.U32(b, 32) != ApfsConstants.NxMagic || Bin.U32(b, 36) != b.Length || !Fletcher64.Verify(b)) return null;
            return (Bin.U32(b, 24) & ApfsConstants.ObjectTypeMask) == ApfsConstants.TypeNxSuperblock ? NxSuperblock.Parse(b, address) : null;
        }
        catch (ApfsException) { return null; }
    }

    internal static bool IsBlockSize(uint size) => size is >= ApfsConstants.MinBlockSize and <= ApfsConstants.MaxBlockSize && uint.IsPow2(size);

    /// <summary>
    /// Blok 0 ve tanımlayıcı halkasındaki süper bloklar, en yeni önce. Blok 0 silikse halka bölümün başında aranır (4 KB adımla; macOS onu
    /// hemen ardına koyar). Başka kapsayıcının (yeniden biçimlendirmeden kalan) süper blokları ayıklanır.
    /// </summary>
    private static List<NxSuperblock> Superblocks(IBlockDevice device)
    {
        var head = TryBlock(device, 0, ApfsConstants.MinBlockSize);
        NxSuperblock? first = null, hint = null;
        if (head is not null && Bin.U32(head, 32) == ApfsConstants.NxMagic && IsBlockSize(Bin.U32(head, 36)))
        {
            var block = TryBlock(device, 0, Bin.U32(head, 36));
            first = ValidSuperblock(block, 0);
            if (first is null && block is not null) hint = NxSuperblock.Parse(block, 0); // sağlaması tutmasa da halkanın yerini söyleyebilir
        }
        var ring = Ring(device, first ?? hint);
        if (ring.Count == 0 && RecoveryLocator.FirstSuperblock(device) is { } any) ring = Ring(device, any);
        if (first is not null) ring.Add(first);
        if (ring.Count == 0) return ring;
        var own = first?.Uuid ?? ring.GroupBy(s => s.Uuid).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Max(s => s.Xid)).First().Key;
        return ring.Where(s => s.Uuid == own && s.BlockSize == ring[0].BlockSize)
            .OrderByDescending(s => s.Xid).ThenBy(s => s.Paddr == 0 ? 1 : 0).DistinctBy(s => s.Xid).ToList();
    }

    private static List<NxSuperblock> Ring(IBlockDevice device, NxSuperblock? from)
    {
        var list = new List<NxSuperblock>();
        if (from is null || !HasRing(from)) return list;
        for (uint i = 0; i < from.XpDescBlocks; i++)
        {
            ulong at = from.XpDescBase + i;
            if (at < (ulong)device.Length / from.BlockSize && ValidSuperblock(TryBlock(device, (long)(at * from.BlockSize), from.BlockSize), at) is { } sb) list.Add(sb);
        }
        return list;
    }

    private static bool HasRing(NxSuperblock sb) => sb.XpDescBlocks is > 0 and <= MaxRing;

    /// <summary>
    /// En yeni checkpoint gerçekten bu mu: halkada daha yeni bir eşleme bloğu yok ve sıradaki checkpoint'in yazılacağı blok ya hiç yazılmamış
    /// ya da eski. O blok okunamıyor ya da sağlaması tutmuyorsa orada bozulmuş daha yeni bir checkpoint olabilir.
    /// </summary>
    private bool IsNewest(NxSuperblock sb)
    {
        if (!HasRing(sb)) return false;
        for (uint i = 0; i < sb.XpDescBlocks; i++)
        {
            if (Read(i) is not { } b || !Fletcher64.Verify(b) || Type(b) != ApfsConstants.TypeCheckpointMap || Bin.U64(b, 16) <= sb.Xid) continue;
            if (!BelongsToOther(i)) return false;
        }
        uint next = sb.XpDescNext % sb.XpDescBlocks;
        if (Read(next) is not { } n) return false;
        if (IsZero(n))
        {
            // Hiç yazılmamış olması için halkanın kalanı da boş olmalı: halka bir tur dönmüşse sıradaki yer dolu olurdu, sıfırlanmıştır
            for (uint i = next + 1; i < sb.XpDescBlocks; i++)
                if (Read(i) is not { } rest || !IsZero(rest)) return false;
            // Tanımlayıcısı silinmiş daha yeni bir checkpoint, geçici nesnelerini veri halkasında bırakmış olabilir
            return sb.XpDataBlocks is 0 or > int.MaxValue || TryBlock(_device, (long)(Checkpoint.DataBlock(sb, sb.XpDataNext) * sb.BlockSize), sb.BlockSize) is not { } data
                || (Bin.U32(data, 24) & ApfsConstants.ObjectTypeFlagsMask) != ApfsConstants.ObjEphemeral || Bin.U64(data, 16) <= sb.Xid;
        }
        return Fletcher64.Verify(n) && (Bin.U64(n, 16) <= sb.Xid || BelongsToOther(next));

        byte[]? Read(uint i) => TryBlock(_device, (long)(Checkpoint.DescBlock(sb, i) * sb.BlockSize), sb.BlockSize);
        static bool IsZero(byte[] b) => !b.AsSpan().ContainsAnyExcept((byte)0);
        static uint Type(byte[] b) => Bin.U32(b, 24) & ApfsConstants.ObjectTypeMask;

        // Eşleme bloğunun kapsayıcısı, ardından gelen süper bloktan anlaşılır; bozuksa bizimki sayılır
        bool BelongsToOther(uint i)
        {
            for (uint k = i; k < i + sb.XpDescBlocks; k++)
            {
                if (Read(k) is not { } b || !Fletcher64.Verify(b)) return false;
                if (Type(b) != ApfsConstants.TypeCheckpointMap) return ValidSuperblock(b, 0) is { } other && other.Uuid != sb.Uuid;
            }
            return false;
        }
    }

    // ---- Birimler ----

    /// <summary>Nesne haritasında anahtarın da değerin de boyu.</summary>
    private const int OmapEntry = 16;

    /// <summary>Nesne haritasının <paramref name="maxXid"/>'e dek geçerli kayıtları; ağacın kökü okunamıyorsa null.</summary>
    private (Dictionary<ulong, ApfsNodes.Place> Map, bool Complete)? ReadMap(ulong omap, ulong maxXid)
    {
        byte[] header;
        try { header = _reader.ReadObject(omap, ApfsConstants.TypeOmap, omap); }
        catch (ApfsException) { return null; }
        var nodes = new ApfsNodes(_reader, ApfsConstants.TypeOmap, OmapEntry, null, KeyOrder.Omap);
        var walk = nodes.Run(Bin.U64(header, 48), a => new ApfsNodes.Place(a, false, null));
        if (walk.Lost.Exists(l => l.Level < 0)) return null;
        var latest = new Dictionary<ulong, (ulong Xid, uint Flags, ulong Address)>();
        foreach (var (oid, leaf) in walk.Leaves)
        {
            if (nodes.Read(oid, new ApfsNodes.Place(leaf.Address, false, null)) is not { } node)
            {
                walk.Gaps.Add(new KeyGap(new KeyPosition(leaf.First, false), new KeyPosition(leaf.Last, true))); // az önce okunuyordu
                continue;
            }
            foreach (var (key, value, _) in node.Records())
            {
                ulong id = Bin.U64(key.Span, 0), xid = Bin.U64(key.Span, 8);
                if (xid <= maxXid && (!latest.TryGetValue(id, out var old) || old.Xid < xid)) latest[id] = (xid, Bin.U32(value.Span, 0), Bin.U64(value.Span, 8));
            }
        }
        // Anlık görüntülü birimde bir kimliğin birden çok kaydı olur. En yenisi kayıp yaprakta kalmış olabilirse eldeki kayda güvenilmez: eski hâli
        // güncel sanılırdı
        if (walk.Gaps.Count > 0)
        {
            walk.Gaps = nodes.Disjoint(walk.Gaps);
            foreach (var (id, v) in latest.ToList())
                if (v.Xid < maxXid && nodes.FirstOverlapping(walk.Gaps, OmapKey(id, v.Xid + 1), OmapKey(id, maxXid)) is not null) latest.Remove(id);
        }
        var map = new Dictionary<ulong, ApfsNodes.Place>(latest.Count);
        foreach (var (id, v) in latest)
            if ((v.Flags & ApfsConstants.OmapValDeleted) == 0) map[id] = new ApfsNodes.Place(v.Address, (v.Flags & ApfsConstants.OmapValEncrypted) != 0, v.Xid);
        return (map, walk.Gaps.Count == 0);

        static byte[] OmapKey(ulong oid, ulong xid)
        {
            var k = new byte[OmapEntry];
            BinaryPrimitives.WriteUInt64LittleEndian(k, oid);
            BinaryPrimitives.WriteUInt64LittleEndian(k.AsSpan(8), xid);
            return k;
        }
    }

    private (Dictionary<ulong, ApfsNodes.Place> Map, bool Complete)? ContainerMap(NxSuperblock sb) =>
        _containerMaps.TryGetValue(sb.Xid, out var map) ? map : _containerMaps[sb.Xid] = ReadMap(sb.OmapOid, sb.Xid);

    private Found? At(NxSuperblock sb, ulong oid, bool old)
    {
        if (ContainerMap(sb) is not { } container || !container.Map.TryGetValue(oid, out var place)) return null;
        return FromSuperblock(sb, oid, place.Address, sb.Xid, old, place.Xid);
    }

    /// <param name="xid">Haritanın söylediği işlem: süper bloktaki başkaysa son yazma diske inmemiş, yerinde eskisi duruyor.</param>
    private Found? FromSuperblock(NxSuperblock sb, ulong oid, ulong address, ulong maxXid, bool old, ulong? xid = null)
    {
        try
        {
            var b = _reader.ReadObject(address, ApfsConstants.TypeFs, oid);
            if (Bin.U32(b, 32) != ApfsConstants.ApfsMagic || xid is { } expected && Bin.U64(b, 16) != expected || ReadMap(Bin.U64(b, 128), maxXid) is not { } map) return null;
            return new Found(sb, address, b, map.Map, map.Complete, old, ReferenceEquals(sb, _superblocks[0]));
        }
        catch (ApfsException) { return null; }
    }

    /// <summary>Birimin haritası okunabilen en yeni checkpoint'teki hâli.</summary>
    private Found? Locate(ulong oid)
    {
        for (int i = 0; i < _superblocks.Count; i++)
            if (At(_superblocks[i], oid, old: i > 0 || !_newestProven) is { } found) return found;
        return null;
    }

    public static (string Name, Guid Uuid, ushort Role, bool Encrypted)? Describe(VolumeState v)
    {
        if (v.Found is not { } f) return null;
        var b = f.Superblock;
        return (Bin.Utf8Z(Bin.Slice(b, 704, 256)), Bin.Uuid(b, 240), Bin.U16(b, 964), (Bin.U64(b, 264) & 3) != ApfsConstants.ApfsFsUnencrypted);
    }

    /// <summary>Anahtar deposunun bütün süper bloklarda denenen yeriyle işlem: ilk okunabilen geçerli.</summary>
    private T WithKeybag<T>(Func<ApfsContainer, T> use)
    {
        ApfsException? first = null;
        foreach (var sb in _superblocks.DistinctBy(s => (s.KeylockerStart, s.KeylockerBlockCount)))
        {
            try { return use(ApfsContainer.ForSalvage(_reader, sb)); }
            catch (ApfsException e) when (e.Code is not ApfsErrorCode.WrongPassword) { first ??= e; }
        }
        throw first!;
    }

    public string? Hint(VolumeState v) => WithKeybag(c => VolumeKeys.GetPasswordHint(c, Describe(v)!.Value.Uuid));

    /// <summary>Kilidi açar (yanlış parolada <see cref="ApfsErrorCode.WrongPassword"/>).</summary>
    public void Unlock(VolumeState v, string password) => UseKey(v, WithKeybag(c => VolumeKey.Unlock(c, Describe(v)!.Value.Uuid, password)));

    /// <param name="key">Birim sahiplenir.</param>
    public void UseKey(VolumeState v, VolumeKey key)
    {
        v.Dispose();
        v.Key = key;
        v.Crypto = key.CreateCrypto(_reader.BlockSize);
    }

    private ApfsNodes FsNodes(VolumeState v) => new(_reader, ApfsConstants.TypeFsTree, 0, v.Crypto, KeyOrder.Fs);

    /// <summary>Birimin ağacını gezer (hızlı tur).</summary>
    public void ReadTree(VolumeState v, Action<long, long>? progress = null)
    {
        var f = v.Found!;
        if ((Bin.U64(f.Superblock, 56) & ApfsConstants.ApfsIncompatSealedVolume) != 0)
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Volume.SealedSystemVolume", Describe(v)!.Value.Name));
        var nodes = FsNodes(v);
        void Report(long leaves) => progress?.Invoke(leaves, f.Map.Count);
        v.Walk = nodes.Run(f.RootOid, oid => f.Map.TryGetValue(oid, out var p) ? p : null, Report);
        nodes.Sweep(v.Walk, f.Map, f.MapComplete, Report);
    }

    // ---- Derin tarama ----

    public Guid ContainerId => _superblocks[0].Uuid;
    public long ScanBytes => (long)Math.Min(_reader.BlockCount, _superblocks[0].BlockCount) * _reader.BlockSize;

    /// <summary>Taramanın işe yarayacağı, henüz taranmamış birim: bulunamamış, en yeni hâli ya da haritası eksik, ya da kayıp aralığı var.</summary>
    public static bool NeedsScan(VolumeState v) =>
        !v.Scanned && (v.Found is not { Newest: true, MapComplete: true } || v.Walk is { Gaps.Count: > 0 });

    /// <summary>
    /// Kapsayıcının bütün bloklarını okur. En yeni hâli bulunamamış birimin süper bloğu aranır; haritası okunamıyorsa yerine, her düğüm kimliği için
    /// diskteki en yeni sağlam düğüm konur (yaşayan düğümün üstüne yazılmaz: ağaçtaki hâli odur; yine de kanıtsız olduğu için eski sayılır).
    /// Kayıp aralığı olan birimlerin o aralığa düşen, ağaçtan düşmüş yaprakları toplanır. Bilinen en yeni işlemden yeni olan her şey önceki
    /// biçimlendirmeden kalmadır, atılır. Hâli değişen birim yeniden okunmalıdır (<see cref="VolumeState.Walk"/> null).
    /// </summary>
    /// <param name="retrySkipped">Ölü bölgede denenmeden atlanan yerleri yeniden okunabilir yapar (<see cref="TolerantDevice.RetrySkipped"/>).</param>
    public void Scan(Action<long, long>? progress = null, Func<bool>? retrySkipped = null)
    {
        uint bs = _reader.BlockSize;
        ulong newest = _superblocks[0].Xid;
        var scanned = Volumes.Where(NeedsScan).ToList();
        var gapped = scanned.Where(v => v.Walk is { Gaps.Count: > 0 }).ToList();
        var unlocked = scanned.Where(v => v.Crypto is not null).ToList();
        var owners = gapped.Count > 0 && Volumes.Count > 1 ? KnownNodes() : null;
        var superblocks = scanned.Where(v => v.Found is not { Newest: true }).ToDictionary(v => v.Oid, _ => new List<(ulong Xid, ulong Address)>());
        var inUse = gapped.SelectMany(v => v.Walk!.Leaves.Values).Select(l => l.Address).ToHashSet();
        // Kimlik → en yeni düğüm; düz düğümler ortak (kimlikler kapsayıcıda tektir), şifreliler birim başına
        var plain = new Dictionary<ulong, (ulong Xid, ulong Address)>();
        var secret = unlocked.ToDictionary(v => v, _ => new Dictionary<ulong, (ulong Xid, ulong Address)>());
        var buffer = new byte[TolerantDevice.Chunk];
        var block = new byte[bs];
        var search = new ApfsNodes(_reader, ApfsConstants.TypeFsTree, 0, null, KeyOrder.Fs);
        long found = 0;
        ulong total = Math.Min(_reader.BlockCount, _superblocks[0].BlockCount);
        var holes = new List<(long Start, long End)>();
        var missed = new List<(long Start, long End)>(); // okunmayan bloklar, sıralı
        for (ulong at = 0; at < total;)
        {
            int count = (int)Math.Min((ulong)(buffer.Length / bs), total - at);
            var span = buffer.AsSpan(0, count * (int)bs);
            holes.Clear();
            using (TolerantDevice.Bulk()) TolerantDevice.ReadAround(_device.Read, (long)(at * bs), span, holes);
            foreach (var (start, end) in holes)
            {
                long first = start / bs * bs, last = (end + bs - 1) / bs * bs;
                if (missed.Count > 0 && missed[^1].End >= first) missed[^1] = (missed[^1].Start, Math.Max(missed[^1].End, last));
                else missed.Add((first, last));
            }
            for (int i = 0; i < count; i++) Examine(at + (ulong)i, buffer.AsSpan(i * (int)bs, (int)bs));
            at += (ulong)count;
            progress?.Invoke((long)(at * bs), (long)(total * bs));
        }
        // Atlananların arasında sağlam kayıtlar da var: bir tur daha, sondan başa
        if (missed.Count > 0 && retrySkipped?.Invoke() == true)
            for (int m = missed.Count - 1; m >= 0; m--)
                for (long end = missed[m].End; end > missed[m].Start;)
                {
                    int n = (int)Math.Min((end - 1) % buffer.Length + 1, end - missed[m].Start);
                    end -= n;
                    holes.Clear();
                    using (TolerantDevice.Bulk()) TolerantDevice.ReadAroundFromEnd(_device.Read, end, buffer.AsSpan(0, n), holes);
                    for (int i = 0; i < n; i += (int)bs) Examine((ulong)(end + i) / bs, buffer.AsSpan(i, (int)bs));
                }
        foreach (var v in scanned) v.Scanned = !Improve(v);

        void Examine(ulong address, ReadOnlySpan<byte> raw)
        {
            uint type = Bin.U32(raw, 24) & ApfsConstants.ObjectTypeMask;
            if (type == ApfsConstants.TypeFs && Bin.U32(raw, 32) == ApfsConstants.ApfsMagic)
            {
                if (superblocks.TryGetValue(Bin.U64(raw, 8), out var list) && Bin.U64(raw, 16) <= newest && Fletcher64.Verify(raw)) list.Add((Bin.U64(raw, 16), address));
                return;
            }
            if (IsNodeHeader(raw))
            {
                if (Bin.U64(raw, 16) <= newest && Fletcher64.Verify(raw)) Add(raw, address, plain, null);
                return;
            }
            foreach (var v in unlocked)
            {
                // Önce yalnız başlığın olduğu 512 bayt çözülür
                raw[..AesXts.UnitSize].CopyTo(block);
                v.Crypto!.DecryptBlock(block.AsSpan(0, AesXts.UnitSize), address);
                if (!IsNodeHeader(block)) continue;
                raw.CopyTo(block);
                v.Crypto.DecryptBlock(block, address);
                if (!Fletcher64.Verify(block)) continue;
                if (Bin.U64(block, 16) <= newest) Add(block, address, secret[v], v);
                return;
            }
        }

        void Add(ReadOnlySpan<byte> node, ulong address, Dictionary<ulong, (ulong Xid, ulong Address)> versions, VolumeState? owner)
        {
            ulong oid = Bin.U64(node, 8), xid = Bin.U64(node, 16);
            if (!versions.TryGetValue(oid, out var seen) || seen.Xid < xid) versions[oid] = (xid, address);
            if ((++found & 0xFFFF) == 0) RecoveryMemory.Require(found * 160);
            if (Bin.U16(node, 34) != 0 || gapped.Count == 0 || inUse.Contains(address)) return;
            owner ??= Owner(oid);
            if (owner?.Walk is not { Gaps.Count: > 0 } walk) return;
            if (ApfsNode.Parse(node.ToArray(), ApfsConstants.TypeFsTree, 0, KeyOrder.Fs) is not { IsLeaf: true, Count: > 0 } parsed) return;
            var leaf = ApfsNodes.Leaf(parsed, new ApfsNodes.Place(address, owner.Crypto is not null, null));
            if (search.FirstOverlapping(walk.Gaps, leaf.First, leaf.Last) is not null) owner.OldLeaves.Add(leaf);
        }

        // Düz yaprağın birimi: tek birimli kapsayıcıda o; çok birimlide kimliği haritalarında geçen tek birim
        VolumeState? Owner(ulong oid)
        {
            if (owners is null) return Volumes[0].Crypto is null ? Volumes[0] : null;
            if (owners.TryGetValue(oid, out var owner)) return owner is { Crypto: null } ? owner : null;
            UnassignedLeaves++;
            return null;
        }

        // Taramada bulunanlarla birimin daha iyi bir hâli kurulabildi mi
        bool Improve(VolumeState v)
        {
            Dictionary<ulong, ApfsNodes.Place> Versions() =>
                (v.Crypto is null ? plain : secret.GetValueOrDefault(v) ?? []).ToDictionary(x => x.Key, x => new ApfsNodes.Place(x.Value.Address, v.Crypto is not null, x.Value.Xid, true));

            if (superblocks.TryGetValue(v.Oid, out var list))
                foreach (var (xid, address) in list.OrderByDescending(s => s.Xid).TakeWhile(s => s.Xid > (v.Found?.Xid ?? 0)))
                {
                    var better = FromSuperblock(_superblocks[0], v.Oid, address, xid, old: true);
                    if (better is null)
                    {
                        // Haritası okunamıyor. Kökü taramada yoksa sıradaki (daha eski) hâl; şifreli birimin düğümleri anahtar girilince aranır
                        better = new Found(_superblocks[0], address, _reader.ReadObject(address, ApfsConstants.TypeFs, v.Oid), Versions(), false, true, true);
                        bool locked = (Bin.U64(better.Superblock, 264) & 3) != ApfsConstants.ApfsFsUnencrypted && v.Crypto is null;
                        if (!locked && !better.Map.ContainsKey(better.RootOid)) continue;
                        if (locked) better = better with { Map = [] };
                    }
                    (v.Found, v.Walk, v.OldLeaves) = (better, null, []);
                    return true;
                }
            if (v.Found is not { MapComplete: false } f || v.Walk is null) return false;
            var map = Versions();
            foreach (var (oid, place) in f.Map) map[oid] = place;
            if (map.Count == f.Map.Count) return false;
            (v.Found, v.Walk) = (f with { Map = map }, null);
            return false;
        }
    }

    /// <summary>Fs ağacının düğümü gibi görünüyor mu: tür, alt tür ve seviye; sağlama ayrıca denetlenir.</summary>
    private static bool IsNodeHeader(ReadOnlySpan<byte> b) =>
        (Bin.U32(b, 24) & ApfsConstants.ObjectTypeMask) is ApfsConstants.TypeBTree or ApfsConstants.TypeBTreeNode
        && (Bin.U32(b, 28) & ApfsConstants.ObjectTypeMask) == ApfsConstants.TypeFsTree && Bin.U16(b, 34) < BTree.BTree.MaxDepth && Bin.U32(b, 36) > 0;

    /// <summary>Düğüm kimliği → haritalarında (okunabilen bütün checkpoint'lerde) geçen birim; ikisinde birden geçiyorsa null.</summary>
    private Dictionary<ulong, VolumeState?> KnownNodes()
    {
        var owners = new Dictionary<ulong, VolumeState?>();
        foreach (var v in Volumes)
        {
            var maps = _superblocks.Select(sb => At(sb, v.Oid, old: true)?.Map).Append(v.Found?.Map).OfType<Dictionary<ulong, ApfsNodes.Place>>();
            foreach (ulong oid in maps.SelectMany(m => m.Keys).Distinct())
                owners[oid] = owners.TryGetValue(oid, out var other) && other != v ? null : v;
        }
        return owners;
    }

    // ---- Sonuç ----

    /// <summary>Toplanan kayıtlardan birim (<see cref="ReadTree"/> sonrası).</summary>
    public ISalvagedTree Build(VolumeState v)
    {
        var f = v.Found!;
        var nodes = FsNodes(v);
        var plain = v.Walk!.Leaves.Values.Concat(v.OldLeaves).Where(l => !l.Encrypted).Select(l => l.Address).ToHashSet();
        var leaves = new SalvagedLeaves(KeyOrder.Fs, address => ReadLeaf(nodes, address, !plain.Contains(address)));
        leaves.Build(v.Walk.Leaves.Values, [.. v.Walk.Gaps], v.OldLeaves, uncertain: v.Walk.Uncertain);
        var tree = new Tree(leaves, v.Walk.Lost.Count > 0 || leaves.HasOld, f.Old);
        tree.Attach(ApfsVolume.OpenSalvaged(ApfsContainer.ForSalvage(_reader, f.Container), v.Oid, f.Address, f.Superblock, v.Key,
            new ApfsVolume.SalvageSource(tree.Scan, tree.ReviewExtents)));
        return tree;
    }

    private IEnumerable<(ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, int)> ReadLeaf(ApfsNodes nodes, ulong address, bool encrypted) =>
        nodes.Read(0, new ApfsNodes.Place(address, encrypted, null))?.Records() ?? throw ApfsException.Corrupt(CoreText.T("Recovery.LeafLostLater", address));

    private sealed class Tree(SalvagedLeaves leaves, bool lossy, bool allOld) : ISalvagedTree
    {
        private const ulong PrivateDirId = 3; // silinmeyi bekleyen açık dosyalar
        /// <summary>Kaydı kayıp parçanın "adresi": diskin dışında, okunması hata verir (sessiz sıfır değil).</summary>
        private const ulong MissingBlock = 1UL << 62;

        private ApfsVolume _volume = null!;
        private bool _badRecords;
        public void Attach(ApfsVolume volume) => _volume = volume;

        public IFileVolume Volume => _volume;
        public bool AllOld => allOld;
        public bool HasOld => leaves.HasOld;
        public bool HasLosses => lossy;
        public bool RecordsLost => leaves.Gaps.Count > 0 || leaves.LostLater || _badRecords;
        public bool RecordMayBeLost(ulong id) => leaves.MayBeLost(Key(id, JType.Inode), Key(id, JType.Xattr));
        public IReadOnlyList<ulong> InternalFolders => [PrivateDirId];

        public IEnumerable<BTree.BTreeEntry> Scan(Func<ReadOnlySpan<byte>, int> range) =>
            leaves.Scan(range).Select(r => new BTree.BTreeEntry(r.Key.ToArray(), r.Value.ToArray()));

        private static byte[] Key(ulong id, JType type, ulong? number = null)
        {
            var k = new byte[number is null ? 8 : 16];
            BinaryPrimitives.WriteUInt64LittleEndian(k, id | (ulong)type << JKey.TypeShift);
            if (number is { } n) BinaryPrimitives.WriteUInt64LittleEndian(k.AsSpan(8), n);
            return k;
        }

        /// <summary>Parçalar arasındaki boşluk kayıp aralığa düşüyorsa delik değil, kaydı kayıp parçadır. Çakışan parçanın da yeri bilinmiyor sayılır.</summary>
        public void ReviewExtents(ulong stream, List<FileExtent> list)
        {
            if (leaves.Gaps.Count == 0 && !leaves.HasOld) return;
            var result = new List<FileExtent>(list.Count);
            ulong end = 0;
            foreach (var e in list)
            {
                ulong last = e.LogicalOffset + e.Length;
                if (last < e.LogicalOffset || last <= end && e.Length > 0) continue;
                if (e.LogicalOffset > end && leaves.MayBeLost(Key(stream, JType.FileExtent, end), Key(stream, JType.FileExtent, e.LogicalOffset)))
                    result.Add(new FileExtent(end, e.LogicalOffset - end, MissingBlock, 0));
                result.Add(e.LogicalOffset >= end ? e : new FileExtent(end, last - end, MissingBlock, 0));
                end = last;
            }
            list.Clear();
            list.AddRange(result);
        }

        public IEnumerable<SalvagedNode> Nodes()
        {
            RecoveryMemory.Require(leaves.LeafCount * 4096L);
            foreach (var r in leaves.All())
                if (JKey.Type(r.Key.Span) == JType.Inode && r.Value.Length >= 92)
                    yield return new SalvagedNode(JKey.ObjId(r.Key.Span), Bin.U64(r.Value.Span, 0), (Bin.U16(r.Value.Span, 80) & Inode.ModeTypeMask) == Inode.ModeDir, r.Old);
        }

        public IEnumerable<(DirEntry Entry, bool Old)> Entries(ulong folder)
        {
            foreach (var r in leaves.Scan(k => JKey.ComparePrefix(k, folder, JType.DirRec), skipLost: true))
            {
                DirEntry? entry = null;
                try { entry = ApfsVolume.ParseDirRec(r.Key.ToArray(), r.Value.ToArray()); }
                catch (ApfsException) { _badRecords = true; } // okunamayan tek girdi listeyi düşürmez
                if (entry is not null) yield return (entry, r.Old);
            }
        }

        public ulong TargetOf(ulong id) => id;
        public bool? RecordIsOld(ulong id)
        {
            foreach (var r in leaves.Scan(k => JKey.ComparePrefix(k, id, JType.Inode))) return r.Old;
            return null;
        }

        public string? NameOf(ulong id) => _volume.TryGetInode(id)?.Name;
        public (ulong Parent, string Name)? FolderPlace(ulong id) => null;
        public bool ListingMayBeIncomplete(ulong folder) => leaves.MayBeLost(Key(folder, JType.DirRec), Key(folder, JType.DirStats));

        private bool AnyOld(ulong id, JType type) => leaves.Scan(k => JKey.ComparePrefix(k, id, type)).Any(r => r.Old);

        public bool ContentIsOld(ulong id)
        {
            if (!leaves.HasOld) return false;
            if (AnyOld(id, JType.Inode)) return true;
            if (_volume.TryGetInode(id) is not { } inode) return true;
            if (inode.HasDataStream && AnyOld(inode.PrivateId, JType.FileExtent)) return true;
            // Veri çatalı boş dosyanın içeriği kaynak çatalındadır: onun kaydı da eski olabilir
            bool inFork = inode.IsRegularFile && inode.DataSize == 0 && (inode.InternalFlags & Inode.InternalHasRsrcFork) != 0;
            if (!inode.IsCompressed && !inode.IsSymlink && !inFork) return false;
            return AnyOld(id, JType.Xattr)
                || _volume.ListXattrs(id).Any(x => (x.Flags & ApfsVolume.XattrDataStream) != 0 && x.Data.Length >= 8 && AnyOld(Bin.U64(x.Data, 0), JType.FileExtent));
        }

        public List<(ulong Start, ulong End)> Holes(Inode inode)
        {
            var list = new List<(ulong, ulong)>();
            if (inode.IsCompressed || (inode.InternalFlags & Inode.InternalIsSparse) == 0) return list;
            ulong end = 0;
            foreach (var e in _volume.GetExtents(inode.PrivateId))
            {
                if (e.LogicalOffset > end) Add(end, e.LogicalOffset);
                end = e.LogicalOffset + e.Length;
                if (e.PhysBlock == 0) Add(e.LogicalOffset, end);
            }
            return list;

            void Add(ulong start, ulong stop)
            {
                stop = Math.Min(stop, inode.DataSize);
                if (start >= stop) return;
                if (list.Count > 0 && list[^1].Item2 == start) list[^1] = (list[^1].Item1, stop);
                else list.Add((start, stop));
            }
        }

        public List<(ulong Start, ulong End)> Missing(Inode inode) =>
            inode.IsCompressed || inode.DataSize == 0 ? [] : MissingIn(inode.PrivateId, inode.DataSize, (inode.InternalFlags & Inode.InternalIsSparse) != 0);

        /// <summary>Çatal kendi veri akışındaysa onun, dosyanınki gibi; kaydın içine gömülüyse eksiği olamaz.</summary>
        public List<(ulong Start, ulong End)> MissingFork(Inode inode)
        {
            foreach (var (name, flags, data) in _volume.ListXattrs(inode.Id))
                if (name == Compression.Decmpfs.ResourceForkName && (flags & ApfsVolume.XattrDataStream) != 0 && data.Length >= 16) return MissingIn(Bin.U64(data, 0), Bin.U64(data, 8), sparse: false);
            return [];
        }

        private List<(ulong Start, ulong End)> MissingIn(ulong stream, ulong size, bool sparse)
        {
            var list = new List<(ulong, ulong)>();
            ulong end = 0, blocks = _volume.Container.Reader.BlockCount;
            foreach (var e in _volume.GetExtents(stream))
            {
                if (e.LogicalOffset > end && !sparse) Add(end, e.LogicalOffset); // deliği olmayan dosyada boşluk = eksik kayıt
                end = e.LogicalOffset + e.Length;
                if (e.PhysBlock != 0 && (e.PhysBlock >= blocks || e.Length / _volume.Container.BlockSize > blocks - e.PhysBlock)) Add(e.LogicalOffset, end);
            }
            Add(end, size);
            return list;

            void Add(ulong start, ulong stop)
            {
                stop = Math.Min(stop, size);
                if (start >= stop) return;
                if (list.Count > 0 && list[^1].Item2 == start) list[^1] = (list[^1].Item1, stop);
                else list.Add((start, stop));
            }
        }

        public void Dispose() => _volume.Dispose();
    }
}
