using System.Buffers.Binary;
using System.Text;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Write;

/// <summary>
/// Genişletilmiş öznitelikler (xattr) ve Windows nitelikleri (1.9.4, surum194Plan P3). Kurallar:
/// <list type="bullet">
/// <item>Yazılan xattr YALNIZ kayda gömülü (XATTR_DATA_EMBEDDED, en çok <see cref="WindowsStreams.MaxEmbedded"/> bayt): macOS ve
/// linux-apfs-rw'nin yazdığı biçim bayt bayt (anahtar: ad uzunluğu NUL dahil + ad + NUL; değer: bayrak 0x2, uzunluk, veri; inode'un
/// iç bayraklarına dokunulmaz). Büyüğü <see cref="ApfsErrorCode.TooLarge"/> (öznitelik veri akışı yazılmaz; kullanıcı kararı).</item>
/// <item>Ad <see cref="WindowsStreams.IsWritableName"/>'den geçmeli: sistemin xattr'ları (<c>com.apple.*</c>: decmpfs, sembolik bağ,
/// kaynak çatalı…) ve nitelik xattr'ımız bu yoldan yazılamaz/silinemez — yanlış yazılırsa dosya bozulur.</item>
/// <item>Değiştiren her işlem iki evreli (<see cref="Mutate"/>) ve yer denetimli; inode'un değişiklik zamanı güncellenir (macOS gibi).</item>
/// </list>
/// </summary>
public sealed partial class VolumeWriter
{
    /// <summary>Xattr kaydının boyu (bayt; anahtar + değer + içindekiler tablosu girdisi, cömert).</summary>
    private static ulong XattrRecordBytes(string name, int length) => (ulong)(10 + Encoding.UTF8.GetByteCount(name) + 1 + 4 + length + 8);

    /// <summary>Xattr koyma: kaydı (yeni ya da büyüyen) ve inode (değişiklik zamanı; boyu değişmez) — aynı nesnenin ardışık anahtarları.</summary>
    private static OpCost XattrPutCost(string name, int length) => new(2, 1, 1, XattrRecordBytes(name, length));

    /// <summary>Bir düğüme tek başına sığan en büyük kayıt (anahtar + değer; kök düğüm, en küçük içindekiler tablosu).</summary>
    private int MaxSingleRecord => (int)_s.Reader.BlockSize - TreeShape.HeaderSize - TreeShape.FooterSize - TreeShape.TocIncrement * 8;

    private static void RequireWritableXattrName(string name)
    {
        if (name.Contains('\0') || Encoding.UTF8.GetByteCount(name) > WindowsStreams.MaxNameBytes)
            throw new ApfsException(ApfsErrorCode.NameTooLong, CoreText.T("VolWriter.XattrNameInvalid", name));
        if (!WindowsStreams.IsWritableName(name))
            throw new ApfsException(ApfsErrorCode.InvalidName, CoreText.T("VolWriter.XattrNameInvalid", name));
    }

    /// <summary>Nesnenin bu adlı xattr kaydı (anahtar, değer) ya da null.</summary>
    private (byte[] Key, byte[] Val)? FindXattr(ulong id, string name)
    {
        var key = Records.XattrKey(id, name);
        return _fs.TryGet(key, out var val) ? (key, val) : null;
    }

    /// <summary>
    /// <paramref name="id"/>'nin <paramref name="name"/> xattr'ını <paramref name="data"/> yapar (yoksa oluşturur). Var olan xattr
    /// veri akışında saklanıyorsa (macOS'un 3 804 bayttan büyük xattr'ı) bu sürümde değiştirilmez (<see cref="ApfsErrorCode.Unsupported"/>).
    /// </summary>
    public void SetXattr(ulong id, string name, ReadOnlySpan<byte> data)
    {
        // Denetim (hiçbir şey değişmez; bkz. Mutate)
        RequireWritableXattrName(name);
        var ino = GetInode(id) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");
        if (data.Length > WindowsStreams.MaxEmbedded)
            throw new ApfsException(ApfsErrorCode.TooLarge, CoreText.T("VolWriter.XattrTooLarge", name, WindowsStreams.MaxEmbedded));
        var key = Records.XattrKey(id, name);
        // Kayıt tek başına bir B-ağacı düğümüne sığmalı (kök: başlık + bilgi + en küçük içindekiler tablosu); yoksa ekleme Mutate
        // içinde "tek kayıt sığmıyor" olur ve oturum düşer. Uzun adla 3 804 bayta yaklaşan değer burada reddedilir (Opus incelemesi).
        int maxValue = MaxSingleRecord - key.Length - 4;
        if (data.Length > maxValue)
            throw new ApfsException(ApfsErrorCode.TooLarge, CoreText.T("VolWriter.XattrTooLarge", name, Math.Max(0, maxValue)));
        var old = FindXattr(id, name);
        if (old is { } o)
        {
            if (o.Val.Length < 2 || (Bin.U16(o.Val, 0) & Records.XattrDataEmbedded) == 0)
                throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("VolWriter.XattrStreamReadOnly", name));
            if (o.Val.AsSpan(4).SequenceEqual(data) && o.Val.Length == 4 + data.Length) return; // değişiklik yok
        }
        var val = Records.XattrEmbeddedVal(data);
        EnsureSpace(Room.Metadata, XattrPutCost(name, data.Length));
        Mutate(() =>
        {
            FsPut(key, val);
            ino.ChangeNs = NowNs();
            PutInode(id, ino);
            Touch();
        });
    }

    /// <summary>
    /// <paramref name="id"/>'nin <paramref name="name"/> xattr'ını siler (gömülü ya da veri akışında; akışın blokları bırakılır).
    /// Yoksa <see cref="ApfsErrorCode.NotFound"/>.
    /// </summary>
    public void RemoveXattr(ulong id, string name)
    {
        RequireWritableXattrName(name);
        var ino = GetInode(id) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");
        var x = FindXattr(id, name) ?? throw new ApfsException(ApfsErrorCode.NotFound, name);
        RemoveXattrs(id, ino, [x]);
    }

    /// <summary>
    /// Windows'a akış olarak gösterilen bütün xattr'ları siler (<see cref="WindowsStreams.IsStream"/>; dosyanın üzerine yazılınca:
    /// NTFS CREATE_ALWAYS adlı akışları siler). Yalnız kayda gömülü olanlar (Windows'un yazabildiği tür): Mac'in veri akışında tuttuğu
    /// büyük xattr'ı Windows geri yazamaz, kalır. Sistemin xattr'ları (<c>com.apple.*</c>) ve nitelik xattr'ı da kalır (Mac'in xattr'ları
    /// korunur, 1.9.1 kararı). Tek işlem; silinecek yoksa hiçbir şey yapmaz.
    /// </summary>
    public void RemoveWindowsStreams(ulong id)
    {
        var ino = GetInode(id) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");
        var list = new List<(byte[] Key, byte[] Val)>();
        foreach (var e in _fs.Scan(k => JKey.ComparePrefix(k, id, JType.Xattr)))
            if (e.Key.Length > 10 && e.Value.Length >= 2 && (Bin.U16(e.Value, 0) & Records.XattrDataEmbedded) != 0
                && WindowsStreams.IsStream(Bin.Utf8Z(Bin.Slice(e.Key, 10, e.Key.Length - 10)))) list.Add((e.Key, e.Value));
        if (list.Count > 0) RemoveXattrs(id, ino, list);
    }

    private void RemoveXattrs(ulong id, InodeRecord ino, List<(byte[] Key, byte[] Val)> xattrs)
    {
        // Denetim: silinecek kayıtlar, inode, veri akışındakilerin extent'leri ve fiziksel kayıtları (silme payı kullanılabilir)
        var fsKeys = new List<byte[]> { Records.Key(id, JType.Inode) };
        var extKeys = new List<byte[]>();
        ulong ranges = 1, shared = 0, partial = 0;
        var streams = new List<ulong>();
        foreach (var (key, val) in xattrs)
        {
            fsKeys.Add(key);
            if (val.Length < 2 || (Bin.U16(val, 0) & Records.XattrDataStream) == 0) continue;
            if (val.Length < 4 + 8) throw ApfsException.Corrupt(CoreText.T("Volume.XattrDstreamShort"));
            ulong sid = Bin.U64(val, 4);
            streams.Add(sid);
            var (s, p) = CollectExtentKeys(sid, LoadExtents(sid), 0, fsKeys, extKeys);
            shared += s;
            partial += p;
            ranges++;
        }
        EnsureSpace(Room.Release, new OpCost(_fs.DistinctLeaves(fsKeys), 0, ranges, 0,
            _extRef.DistinctLeaves(extKeys) + partial, shared + partial, 2 * (shared + partial) * PhysRecordBytes));
        Mutate(() =>
        {
            foreach (var sid in streams) DeleteStream(sid);
            foreach (var (key, _) in xattrs) FsDelete(key);
            ino.ChangeNs = NowNs();
            PutInode(id, ino);
            Touch();
        });
    }

    /// <summary>
    /// Windows nitelikleri (1.9.4): gizli = UF_HIDDEN (macOS'un kendi bayrağı); salt okunur, sistem (arşiv saklanmaz)
    /// (<see cref="WindowsStreams.StoredMask"/>) nitelik xattr'ında — hiçbiri yoksa xattr silinir. UF_IMMUTABLE KULLANILMAZ (Mac'te
    /// dosyayı kilitler). Tek işlem (gizli bayrağı ve xattr birlikte değişir ya da hiçbiri).
    /// </summary>
    public void SetWindowsAttributes(ulong id, bool hidden, uint attributes)
    {
        var ino = GetInode(id) ?? throw new ApfsException(ApfsErrorCode.NotFound, $"inode {id}");
        attributes &= WindowsStreams.StoredMask;
        uint flags = hidden ? ino.BsdFlags | UfHidden : ino.BsdFlags & ~UfHidden;
        var old = FindXattr(id, WindowsStreams.AttributesXattr);
        if (old is { } o && (o.Val.Length < 2 || (Bin.U16(o.Val, 0) & Records.XattrDataEmbedded) == 0))
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("VolWriter.XattrStreamReadOnly", WindowsStreams.AttributesXattr));
        // İstenen durum: nitelik yoksa xattr yok, varsa tam bu değer
        var val = attributes == 0 ? null : Records.XattrEmbeddedVal(WindowsStreams.EncodeAttributes(attributes));
        bool xattrChanges = val is null ? old is not null : old is not { } p || !p.Val.AsSpan().SequenceEqual(val);
        if (flags == ino.BsdFlags && !xattrChanges) return;
        var key = Records.XattrKey(id, WindowsStreams.AttributesXattr);
        EnsureSpace(val is null && old is not null ? Room.Release : Room.Metadata, xattrChanges ? XattrPutCost(WindowsStreams.AttributesXattr, 4) : InodeOnlyCost);
        Mutate(() =>
        {
            if (xattrChanges)
            {
                if (val is null) FsDelete(key);
                else FsPut(key, val);
            }
            ino.BsdFlags = flags;
            ino.ChangeNs = NowNs();
            PutInode(id, ino);
            Touch();
        });
    }

    /// <summary>Nesnenin Windows nitelikleri xattr'ındaki bitler (yoksa 0).</summary>
    public uint GetWindowsAttributes(ulong id) =>
        FindXattr(id, WindowsStreams.AttributesXattr) is { } x && x.Val.Length >= 4 && (Bin.U16(x.Val, 0) & Records.XattrDataEmbedded) != 0
            ? WindowsStreams.ParseAttributes(x.Val.AsSpan(4, Math.Min(Bin.U16(x.Val, 2), x.Val.Length - 4))) : 0;
}
