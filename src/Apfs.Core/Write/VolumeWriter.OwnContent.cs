using Apfs.Compression;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Write;

/// <summary>
/// Klon ve macOS'un sıkıştırdığı dosyaya yazma (1.9.4, surum194Plan P5). İçeriği değişecek böyle bir dosya önce, içeriği
/// AYNEN kalarak, kendi düz veri akışına çevrilir; sonra olağan kopyala-yaz sürer. Kurallar:
/// <list type="bullet">
/// <item>Klon (macOS'un biçimi, P5.1 ölçümü: iki inode aynı <c>private_id</c>'yi paylaşır, dstream_id sayısı 2+): dosya yeni akış
/// kimliği alır, extent kayıtları aynı fiziksel bloklarla kopyalanır (fiziksel kayıtların başvurusu birer artar, sahibi değişmez),
/// eski akışın sayısı bir düşer (1'e inerse öbür dosya sıradan dosyadır). Veri bloğu yazılmaz. linux-apfs-rw'nin biçimi (ayrı akış,
/// paylaşılan fiziksel blok) zaten sıradan yazımdır: kopyala-yaz paylaşılan bloğun sayısını düşürür.</item>
/// <item>Sıkıştırılmış: içerik okuyucunun çözücüsüyle açılır ve düz akışa yazılır; decmpfs xattr'ı ve kaynak çatalı (akışıyla)
/// silinir, UF_COMPRESSED ve iç bayraklar (kaynak çatalı, açılmış boy) temizlenir. Dosya yeniden SIKIŞTIRILMAZ. LZBITMAP (okunur ama
/// çevrilmez), tekilleştirme ve bozuk sıkıştırma salt okunur kalır. İçerik DENETİM evresinde bir kez baştan sona çözülür: bozuk
/// blok değişiklik evresine gelmeden sıradan hata olur (oturum düşmez).</item>
/// <item>Dönüşüm kendi başına iki evreli ve yer denetimli bir işlemdir; ardından gelen yazım yer bulamazsa dosya düz hâliyle kalır
/// (içeriği aynı). Değiştirme zamanı dönüşümle değişmez. <paramref name="keep"/>: eski içeriğin korunacak baytları (dosyanın üzerine
/// yazmada ya da kısaltmada az; boşa çözme/kopyalama yapılmaz).</item>
/// </list>
/// </summary>
public sealed partial class VolumeWriter
{
    /// <summary>Açılan içeriğin bir seferde yazılan parçası (bellek sınırı; blok katı).</summary>
    private const int UnpackChunk = 1 << 20;

    /// <summary>
    /// Açılacak en büyük sıkıştırılmış dosya (açılmış boy). Açma tek kilit altında sürer, sürücünün öbür istekleri bekler ve WinFsp
    /// isteğe süre sınırı koyar: P5.4 ölçümünde LZVN ~100 MiB/sn (NVMe'de görüntü; denetim + yazım), yavaş USB diskte ~30 MiB/sn
    /// varsayımıyla 4 GiB ~2,5 dk. Daha büyüğü salt okunur kalır (1.9.3'teki gibi; açılışta "erişim engellendi", donma yok).
    /// </summary>
    internal const ulong MaxUnpackBytes = 4UL << 30;

    /// <summary>Dosya macOS'un sıkıştırdığı ve bu sürümün düz akışa çevirdiği türde ve boyda mı (değilse içeriği salt okunur kalır).</summary>
    private bool CanUnpack(ulong id)
    {
        try
        {
            var attr = _view!.ReadXattr(id, Decmpfs.AttrName, maxSize: 64 * 1024);
            if (attr is null) return false;
            var h = Decmpfs.ParseHeader(attr);
            return Decmpfs.CanRewrite(h.Type) && h.UncompressedSize <= MaxUnpackBytes;
        }
        catch (ApfsException) { return false; }
    }

    /// <summary>
    /// <paramref name="id"/> klon ya da sıkıştırılmışsa kendi düz akışına çevirir (bkz. sınıf açıklaması); değilse hiçbir şey yapmaz.
    /// Döner: dosyanın güncel inode'u.
    /// </summary>
    private InodeRecord OwnContent(ulong id, InodeRecord ino, ulong keep)
    {
        RequireContentOnDisk(ino);
        if ((ino.BsdFlags & Inode.BsdFlagCompressed) != 0) Unpack(id, ino, keep);
        else if (IsCloned(ino)) SplitClone(id, ino, keep);
        else if (MayShareStreamId(id, ino)) TakeFreshStreamId(id);
        else return ino;
        return GetInode(id)!;
    }

    /// <summary>
    /// İçeriği yalnız bulutta olan dosyanın içeriği değiştirilmez: bayrak kalırdı ve Mac buluttaki hâlini indirip değişikliği ezebilirdi.
    /// </summary>
    private static void RequireContentOnDisk(InodeRecord ino)
    {
        if ((ino.BsdFlags & Inode.BsdFlagDataless) != 0) throw ApfsException.ContentNotOnDisk();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Klon

    /// <summary>
    /// Veri akışı alanı olmayan, <c>private_id</c>'si paylaşılmış olabilecek dosyaya (macOS'un boş dosya klonu) ilk içerikten önce
    /// kendi akış kimliği verilir; yoksa yazım öbür dosyanın akışına giderdi. Yalnız inode değişir.
    /// </summary>
    private void TakeFreshStreamId(ulong id)
    {
        EnsureSpace(Room.Metadata, new OpCost(1, 0, 1, 0));
        MutateContent(keepModTime: true, () =>
        {
            var now = GetInode(id)!;
            now.PrivateId = NextObjId();
            PutInode(id, now);
        });
    }

    private void SplitClone(ulong id, InodeRecord ino, ulong keep)
    {
        // Denetim (hiçbir şey değişmez)
        ulong size = ino.Dstream?.Size ?? 0;
        ulong keepBlocks = (Math.Min(keep, size) + Bs - 1) / Bs;
        var copied = LoadExtents(ino.PrivateId).Where(x => x.Start < keepBlocks).ToList();
        ulong phys = 0, partial = 0;
        foreach (var x in copied)
        {
            if (x.Phys == 0) continue;
            ulong covered = 0;
            foreach (var p in PhysOverlapping(x.Phys, x.Blocks))
            {
                phys++;
                ulong a = Math.Max(p.Start, x.Phys), b = Math.Min(p.End, x.Phys + x.Blocks);
                covered += b - a;
                if (p.Start < a || p.End > b) partial++;
            }
            if (covered != x.Blocks) throw ApfsException.Corrupt(CoreText.T("VolWriter.PhysExtentMissing", x.Phys, x.Blocks));
        }
        var oldKey = Records.Key(ino.PrivateId, JType.DstreamId);
        if (!_fs.TryGet(oldKey, out var ds) || Bin.U32(ds, 0) < 2) throw new InvalidOperationException("not a clone");
        uint refcnt = Bin.U32(ds, 0);
        ulong n = (ulong)copied.Count;
        // fs: inode, eski dstream_id, yeni akışın extent'leri ve dstream_id (yeni kimlik: kendi aralığı). Extentref: her kayıt aynı
        // anahtarla yeniden konur (sayı +1), kısmen kaplananın kalan parçaları eklenir
        var cost = new OpCost(3 + n, 2 + n, 3, (n + 1) * ExtentRecordBytes + InodeGrowthBytes,
            2 * phys + partial, phys + 2 * partial, (phys + 2 * partial) * PhysRecordBytes);
        EnsureSpace(Room.Metadata, cost);
        MutateContent(keepModTime: true, () =>
        {
            _windowed.Remove(ino.PrivateId);
            ulong pid = NextObjId();
            foreach (var x in copied)
            {
                PutExtent(pid, x);
                if (x.Phys != 0) IncRef(x.Phys, x.Blocks);
            }
            FsPut(Records.Key(pid, JType.DstreamId), Records.DstreamIdVal(1));
            FsPut(oldKey, Records.DstreamIdVal(refcnt - 1));
            var now = GetInode(id)!;
            now.PrivateId = pid;
            UpdateStream(id, now, Math.Min(size, (copied.Count == 0 ? 0 : copied[^1].End) * Bs), copied);
        });
    }

    /// <summary>
    /// Testler: macOS'un klonunu (<c>cp -c</c>, clonefile) taklit eder — P5.1 ölçümündeki biçim (mac-duz.img): yeni inode kaynakla
    /// aynı <c>private_id</c>'yi ve dstream alanını taşır, dstream_id sayısı bir artar, iki inode'da INODE_WAS_CLONED ve
    /// INODE_WAS_EVER_CLONED; fiziksel extent sayısı değişmez (tek akış). Xattr'lar kopyalanmaz. Ürün kodu kullanmaz. Kaynağın veri
    /// akışı yoksa (hiç yazılmamış ya da sıkıştırılmış) 0 döner, hiçbir şey değişmez.
    /// </summary>
    internal ulong CloneForTest(ulong srcId, ulong parentId, string name)
    {
        var src = GetInode(srcId)!;
        var parent = GetInode(parentId)!;
        if ((src.BsdFlags & Inode.BsdFlagCompressed) != 0 || !_fs.TryGet(Records.Key(src.PrivateId, JType.DstreamId), out _)) return 0;
        // Oluşturma + kaynağın inode'u ve dstream_id'si (kendi aralıkları)
        EnsureSpace(Room.Metadata, CreateCost + new OpCost(2, 0, 2, 2 * NamedRecordBytes));
        return Mutate(() =>
        {
            const ulong WasCloned = 0x10, WasEverCloned = 0x400;
            long now = NowNs();
            ulong id = NextObjId();
            var dsKey = Records.Key(src.PrivateId, JType.DstreamId);
            uint refcnt = _fs.TryGet(dsKey, out var ds) ? Bin.U32(ds, 0) : throw new InvalidOperationException("source has no stream");
            FsPut(dsKey, Records.DstreamIdVal(refcnt + 1));
            src.InternalFlags |= WasCloned | WasEverCloned;
            PutInode(srcId, src);
            var c = InodeRecord.Parse(src.Encode());
            c.ParentId = parentId;
            c.CreateNs = c.ChangeNs = c.AccessNs = now;
            c.ChildrenOrLinks = 1;
            c.Set(Records.XtName, Records.XfDoNotCopy, Records.NameXField(name));
            PutInode(id, c);
            FsPut(Records.DrecKey(parentId, name, Hashed, CaseInsensitive), Records.DrecVal(id, now, DirEntryType.Regular));
            parent.ChildrenOrLinks++;
            parent.ModNs = parent.ChangeNs = now;
            PutInode(parentId, parent);
            Counter(184, +1);
            Touch();
            return id;
        });
    }

    /// <summary>
    /// Testler: veri akışı alanı OLMAYAN dosyanın (hiç yazılmamış boş dosya ya da öznitelik içi sıkıştırılmış dosya) klonunu, en
    /// tehlikeli biçimde taklit eder: yeni inode kaynağın <c>private_id</c>'sini taşır, dstream_id kaydı açılmaz/değişmez, öznitelik
    /// içi decmpfs kopyalanır (P5 Opus incelemesi; macOS'un bu durumdaki biçimi ölçülmedi). Kaynağın veri akışı alanı ya da kaynak
    /// çatalı varsa 0 döner. Ürün kodu kullanmaz.
    /// </summary>
    internal ulong CloneWithoutStreamForTest(ulong srcId, ulong parentId, string name)
    {
        var src = GetInode(srcId)!;
        var parent = GetInode(parentId)!;
        if (src.Dstream is not null || FindXattr(srcId, Decmpfs.ResourceForkName) is not null) return 0;
        var decmpfs = FindXattr(srcId, Decmpfs.AttrName);
        if (decmpfs is { } x && (Bin.U16(x.Val, 0) & Records.XattrDataStream) != 0) return 0;
        EnsureSpace(Room.Metadata, CreateCost + new OpCost(1, 0, 1, NamedRecordBytes) + (decmpfs is { } d ? XattrPutCost(Decmpfs.AttrName, d.Val.Length) : default));
        return Mutate(() =>
        {
            const ulong WasCloned = 0x10, WasEverCloned = 0x400;
            long now = NowNs();
            ulong id = NextObjId();
            src.InternalFlags |= WasCloned | WasEverCloned;
            PutInode(srcId, src);
            var c = InodeRecord.Parse(src.Encode());
            c.ParentId = parentId;
            c.CreateNs = c.ChangeNs = c.AccessNs = now;
            c.ChildrenOrLinks = 1;
            c.Set(Records.XtName, Records.XfDoNotCopy, Records.NameXField(name));
            PutInode(id, c);
            if (decmpfs is { } y) FsPut(Records.XattrKey(id, Decmpfs.AttrName), y.Val);
            FsPut(Records.DrecKey(parentId, name, Hashed, CaseInsensitive), Records.DrecVal(id, now, DirEntryType.Regular));
            parent.ChildrenOrLinks++;
            parent.ModNs = parent.ChangeNs = now;
            PutInode(parentId, parent);
            Counter(184, +1);
            Touch();
            return id;
        });
    }

    /// <summary>
    /// Testler: macOS'un öznitelik içi sıkıştırmasını taklit eder (decmpfs tür 3, zlib): bkz. <see cref="InstallCompressedForTest"/>.
    /// Klon, sıkıştırılmış ya da sıkıştırılmışı kayda sığmayan dosyada false (hiçbir şey değişmez). Ürün kodu kullanmaz.
    /// </summary>
    internal bool CompressForTest(ulong id)
    {
        var ino = GetInode(id)!;
        // Boş dosyayı macOS sıkıştırmaz (.NET boş girdide zlib başlığı da yazmaz; apfsck "invalid header for zlib" der); öznitelik içi
        // sıkıştırma en çok 64 KiB açılmış boyda (büyüğü kaynak çatalına gider; linux-apfs-rw "file too big for inline compression")
        if ((ino.BsdFlags & Inode.BsdFlagCompressed) != 0 || IsCloned(ino) || (ino.Dstream?.Size ?? 0) is 0 or > Decmpfs.BlockSize) return false;
        var content = new byte[ino.Dstream?.Size ?? 0];
        Read(id, 0, content);
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(content);
        var attr = new byte[Decmpfs.HeaderSize + ms.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(attr, Decmpfs.Magic);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(attr.AsSpan(4), 3);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(attr.AsSpan(8), (ulong)content.Length);
        ms.ToArray().CopyTo(attr, Decmpfs.HeaderSize);
        if (attr[Decmpfs.HeaderSize] != 0x78) throw new InvalidOperationException("no zlib header");
        if (attr.Length > MaxSingleRecord - Records.XattrKey(id, Decmpfs.AttrName).Length - 4 || attr.Length > WindowsStreams.MaxEmbedded) return false;
        InstallCompressedForTest(id, attr, null, (ulong)content.Length);
        return true;
    }

    /// <summary>
    /// Testler: dosyayı macOS'un sıkıştırdığı biçime çevirir — ImageBuilder'ın ve macOS'un biçimi (P5.1, mac-duz.img): veri akışı
    /// (extent'ler, dstream_id, dstream alanı) silinir, <paramref name="decmpfs"/> gömülü <c>com.apple.decmpfs</c> olur, varsa
    /// <paramref name="resourceFork"/> yeni bloklara yazılıp <c>com.apple.ResourceFork</c> öznitelik akışı olur (dstream_id kaydı yok;
    /// şifreli birimde crypto_id = fiziksel blok), UF_COMPRESSED, INODE_HAS_UNCOMPRESSED_SIZE (+ çatalda INODE_HAS_RSRC_FORK) ve açılmış
    /// boy konur. Klonda kullanılmaz. Ürün kodu kullanmaz; içerik denetlenmez.
    /// </summary>
    internal void InstallCompressedForTest(ulong id, byte[] decmpfs, byte[]? resourceFork, ulong uncompressedSize)
    {
        var ino = GetInode(id)!;
        if (IsCloned(ino) || (ino.BsdFlags & Inode.BsdFlagCompressed) != 0) throw new InvalidOperationException("cloned or compressed");
        var exts = LoadExtents(ino.PrivateId);
        var fsKeys = new List<byte[]> { Records.Key(id, JType.Inode), Records.Key(ino.PrivateId, JType.DstreamId) };
        var extKeys = new List<byte[]>();
        var (shared, partial) = CollectExtentKeys(ino.PrivateId, exts, 0, fsKeys, extKeys);
        ulong forkBlocks = resourceFork is null ? 0 : ((ulong)resourceFork.Length + Bs - 1) / Bs;
        var cost = new OpCost(_fs.DistinctLeaves(fsKeys) + 3, 3, 4, XattrRecordBytes(Decmpfs.AttrName, decmpfs.Length) + XattrRecordBytes(Decmpfs.ResourceForkName, 48),
            _extRef.DistinctLeaves(extKeys) + partial, shared + partial, 2 * (shared + partial) * PhysRecordBytes);
        if (forkBlocks > 0) cost += WriteCost(forkBlocks > _s.FreeBlocks ? 1 : _s.Spaceman.CountRuns(forkBlocks), default);
        EnsureSpace(forkBlocks > 0 ? Room.Data : Room.Metadata, cost, forkBlocks);
        Mutate(() =>
        {
            DeleteStream(ino.PrivateId);
            FsDelete(Records.Key(ino.PrivateId, JType.DstreamId));
            FsPut(Records.XattrKey(id, Decmpfs.AttrName), Records.XattrEmbeddedVal(decmpfs));
            var now = GetInode(id)!;
            if (resourceFork is not null)
            {
                ulong sid = NextObjId();
                var padded = new byte[forkBlocks * Bs];
                resourceFork.CopyTo(padded, 0);
                ulong blk = 0;
                while (blk < forkBlocks)
                {
                    var (p, cnt) = AllocData(forkBlocks - blk);
                    _s.WriteData(this, p, padded.AsSpan((int)(blk * Bs), (int)(cnt * Bs)), NewCryptoId(p));
                    PutExtent(sid, new Ext(blk, cnt, p, NewCryptoId(p), NewExtentFlags));
                    AddPhys(p, cnt, sid);
                    blk += cnt;
                }
                var val = new byte[4 + 48];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(val, Records.XattrDataStream);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(val.AsSpan(2), 48);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(val.AsSpan(4), sid);
                Records.Dstream((ulong)resourceFork.Length, forkBlocks * Bs, NewDefaultCryptoId, (ulong)resourceFork.Length).CopyTo(val, 12);
                FsPut(Records.XattrKey(id, Decmpfs.ResourceForkName), val);
                now.InternalFlags = (now.InternalFlags & ~Records.InodeNoRsrcFork) | Inode.InternalHasRsrcFork;
            }
            now.Remove(Records.XtDstream);
            now.Remove(Records.XtSparseBytes);
            now.InternalFlags = (now.InternalFlags & ~Records.InodeIsSparse) | Inode.InternalHasUncompressedSize;
            now.BsdFlags |= Inode.BsdFlagCompressed;
            now.UncompressedSize = uncompressedSize;
            PutInode(id, now);
            Touch();
        });
    }

    /// <summary>[start, start+n) bloklarının başvuru sayısını bir artırır; kayıtlar gerektiğinde bölünür (sahip ve tür korunur).</summary>
    private void IncRef(ulong start, ulong n)
    {
        ulong end = start + n;
        foreach (var p in PhysOverlapping(start, n))
        {
            _extRef.Delete(Records.PhysExtKey(p.Start));
            ulong a = Math.Max(p.Start, start), b = Math.Min(p.End, end);
            if (p.Start < a) PutPhys(p with { Blocks = a - p.Start });
            if (b < p.End) PutPhys(p with { Start = b, Blocks = p.End - b });
            PutPhys(p with { Start = a, Blocks = b - a, Refcnt = p.Refcnt + 1 });
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Sıkıştırılmış

    private void Unpack(ulong id, InodeRecord ino, ulong keep)
    {
        // Denetim (hiçbir şey değişmez): okuyucu açılır (desteklenmeyen tür → Unsupported, bozuk başlık → Corrupt), içerik bir kez
        // baştan sona çözülür (bozuk blok burada çıkar). Hiçbir bayt korunmayacaksa (üzerine yazma, boyu 0'a indirme) okuyucu
        // açılmaz: eski içerik gerekmez.
        if (!CanUnpack(id))
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("VolWriter.CompressedReadOnly"));
        IDataReader? reader = keep == 0 ? null : _view!.OpenFile(_view.GetInode(id));
        ulong length = reader is null ? 0 : Math.Min(keep, reader.Length);
        RequireWithinMaxSize(length);
        var chunk = new byte[UnpackChunk];
        for (ulong pos = 0; pos < length; pos += UnpackChunk)
        {
            int len = (int)Math.Min(UnpackChunk, length - pos);
            if (reader!.Read(pos, chunk.AsSpan(0, len)) != len) throw ApfsException.Corrupt(CoreText.T("VolWriter.UnpackShort", pos));
        }
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(chunk);

        // Silinecek xattr'lar (decmpfs, kaynak çatalı ve akışı) ve dosyanın kendi (varsa) akışı
        var fsKeys = new List<byte[]> { Records.Key(id, JType.Inode) };
        var extKeys = new List<byte[]>();
        ulong ranges = 1, shared = 0, partial = 0;
        var xattrs = new List<(byte[] Key, ulong Stream)>();
        foreach (string name in new[] { Decmpfs.AttrName, Decmpfs.ResourceForkName })
        {
            if (FindXattr(id, name) is not { } x) continue;
            ulong sid = 0;
            if (x.Val.Length >= 2 && (Bin.U16(x.Val, 0) & Records.XattrDataStream) != 0)
            {
                if (x.Val.Length < 4 + 8) throw ApfsException.Corrupt(CoreText.T("Volume.XattrDstreamShort"));
                sid = Bin.U64(x.Val, 4);
                var (s, p) = CollectExtentKeys(sid, LoadExtents(sid), 0, fsKeys, extKeys);
                shared += s;
                partial += p;
                ranges++;
            }
            fsKeys.Add(x.Key);
            xattrs.Add((x.Key, sid));
        }
        // Akışın sahibi yalnız veri akışı alanı olan inode'dur: sıkıştırılmış dosyada çoğunlukla alan yoktur ve private_id macOS'un
        // klonunda kaynakla paylaşılmış olabilir → bu dosya her zaman taze akış kimliği alır, o akışa dokunulmaz.
        bool cloned = IsCloned(ino), fresh = cloned || MayShareStreamId(id, ino);
        List<Ext> own = fresh ? [] : LoadExtents(ino.PrivateId);
        if (own.Count > 0)
        {
            var (s, p) = CollectExtentKeys(ino.PrivateId, own, 0, fsKeys, extKeys);
            shared += s;
            partial += p;
        }
        fsKeys.Add(Records.Key(ino.PrivateId, JType.DstreamId));
        ulong blocks = (length + Bs - 1) / Bs;
        // Yazım: bir büyük yazım gibi (her parça kendi ayırması; parçalar ve boş alanın bölünmesi kadar extent)
        ulong runs = blocks == 0 ? 0 : (blocks > _s.FreeBlocks ? 1 : _s.Spaceman.CountRuns(blocks)) + (blocks * Bs + UnpackChunk - 1) / UnpackChunk;
        var cost = new OpCost(_fs.DistinctLeaves(fsKeys), 0, ranges + 1, 0,
            _extRef.DistinctLeaves(extKeys) + partial, shared + partial, 2 * (shared + partial) * PhysRecordBytes);
        if (blocks > 0) cost += WriteCost(runs, default);
        EnsureSpace(blocks > 0 ? Room.Data : Room.Release, cost, blocks);

        MutateContent(keepModTime: true, () =>
        {
            _windowed.Remove(ino.PrivateId);
            var now = GetInode(id)!;
            if (fresh)
            {
                // Paylaşılan (ya da paylaşılmış olabilecek) akış: bu dosya kendi boş akışını alır; sahibiyse eski akışın sayısı düşer
                if (cloned)
                {
                    var oldKey = Records.Key(now.PrivateId, JType.DstreamId);
                    FsPut(oldKey, Records.DstreamIdVal(Bin.U32(_fs.TryGet(oldKey, out var d) ? d : throw new InvalidOperationException(), 0) - 1));
                }
                now.PrivateId = NextObjId();
                now.Remove(Records.XtDstream);
            }
            else if (own.Count > 0) TruncateExtents(now.PrivateId, own, 0);
            now.BsdFlags &= ~Inode.BsdFlagCompressed;
            now.InternalFlags = (now.InternalFlags & ~(Inode.InternalHasRsrcFork | Inode.InternalHasUncompressedSize)) | Records.InodeNoRsrcFork;
            now.UncompressedSize = 0;
            var exts = new List<Ext>();
            UpdateStream(id, now, 0, exts);
            // Açılan içerik parça parça yeni bloklara (okuyucu değişiklikten önce açıldı: çatalın blokları bu işlemde bırakılsa da
            // commit'e dek karantinada, üzerlerine yazılmaz)
            var buf = new byte[UnpackChunk];
            for (ulong pos = 0; pos < length; pos += UnpackChunk)
            {
                int len = (int)Math.Min(UnpackChunk, length - pos);
                int padded = (int)(((ulong)len + Bs - 1) / Bs * Bs);
                buf.AsSpan(len, padded - len).Clear();
                if (reader!.Read(pos, buf.AsSpan(0, len)) != len) throw ApfsException.Corrupt(CoreText.T("VolWriter.UnpackShort", pos));
                ReplaceBlocks(id, now.PrivateId, exts, pos / Bs, padded == buf.Length ? buf : buf[..padded], pos + (ulong)len);
            }
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buf);
            foreach (var (key, sid) in xattrs)
            {
                if (sid != 0) DeleteStream(sid);
                FsDelete(key);
            }
        });
    }
}
