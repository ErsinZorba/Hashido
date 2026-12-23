using Apfs.Container;
using Apfs.Crypto;
using Apfs.Util;
using static Apfs.BTree.BTree;

namespace Apfs.Recovery;

/// <summary>Sağlaması, türü, kimliği ve iç yapısı doğrulanmış bir B-ağacı düğümü.</summary>
internal sealed class ApfsNode
{
    private readonly byte[] _data;
    private readonly Node _node;

    private ApfsNode(byte[] data, Node node) => (_data, _node) = (data, node);

    public int Level => _node.Level;
    public int Count => _node.Count;
    public ulong Oid => Bin.U64(_data, 8);
    public ulong Xid => Bin.U64(_data, 16);
    public bool IsLeaf => (_node.Flags & ApfsConstants.BtNodeLeaf) != 0;

    public byte[] Key(int i) => _node.Entry(i, IsLeaf) is var e ? _data.AsSpan(e.KeyOff, e.KeyLen).ToArray() : [];

    /// <summary>İç düğümde i. çocuğun kimliği (fiziksel ağaçta adresi).</summary>
    public ulong Child(int i)
    {
        var e = _node.Entry(i, leaf: false);
        return e.ValLen >= 8 ? Bin.U64(_data, e.ValOff) : throw ApfsException.Corrupt(CoreText.T("BTree.InvalidIndexValue", Oid));
    }

    /// <summary>Yaprağın kayıtları; değeri olmayanlar (hayalet) atlanır.</summary>
    public IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, int Index)> Records()
    {
        for (int i = 0; i < Count; i++)
        {
            var e = _node.Entry(i, leaf: true);
            if (e.ValLen >= 0) yield return (_data.AsMemory(e.KeyOff, e.KeyLen), _data.AsMemory(e.ValOff, e.ValLen), i);
        }
    }

    /// <summary>Çözülmüş (şifreliyse açılmış) bloğu düğüm olarak okur; ağacın türüne uymuyorsa ya da içi tutarsızsa null.</summary>
    /// <param name="fixedSize">Sabit boylu ağaçta (nesne haritası) anahtar ve değer boyu; değişken boylu ağaçta 0.</param>
    /// <param name="compare">Ağacın anahtar sırası: sırası bozuk ya da anahtarı kısa düğüm de geçersizdir.</param>
    public static ApfsNode? Parse(byte[] data, uint subtype, int fixedSize, KeyComparison compare)
    {
        try
        {
            uint type = Bin.U32(data, 24) & ApfsConstants.ObjectTypeMask;
            if (type is not (ApfsConstants.TypeBTree or ApfsConstants.TypeBTreeNode) || (Bin.U32(data, 28) & ApfsConstants.ObjectTypeMask) != subtype) return null;
            var parsed = Node.Parse(data, Bin.U64(data, 8), fixedSize, fixedSize);
            bool root = (parsed.Flags & ApfsConstants.BtNodeRoot) != 0;
            var node = new ApfsNode(data, parsed);
            if (root != (type == ApfsConstants.TypeBTree) || node.IsLeaf != (parsed.Level == 0)) return null;
            var previous = default(EntryLoc);
            for (int i = 0; i < parsed.Count; i++)
            {
                var e = parsed.Entry(i, node.IsLeaf); // bütün ofsetler düğümün içinde mi
                if (compare(data.AsSpan(i == 0 ? e.KeyOff : previous.KeyOff, i == 0 ? e.KeyLen : previous.KeyLen), data.AsSpan(e.KeyOff, e.KeyLen)) > 0) return null;
                previous = e;
            }
            return node;
        }
        catch (ApfsException) { return null; }
    }
}

/// <summary>Bozuk düğümü hata değil "yok" sayan düğüm okuyucusu ve ağaç gezgini.</summary>
/// <param name="fixedSize"><see cref="ApfsNode.Parse"/>.</param>
internal sealed class ApfsNodes(ObjectReader reader, uint subtype, int fixedSize, VolumeCrypto? crypto, KeyComparison compare)
{
    /// <summary>Düğümün yeri; <paramref name="Xid"/> biliniyorsa düğümünki onunla aynı olmalı (diske hiç inmemiş yazmanın yerinde duran eski düğüm).</summary>
    /// <param name="Guessed">Haritadan değil, diskte bu kimliği taşıyan en yeni düğüm: güncel olduğu kanıtlanamaz.</param>
    internal readonly record struct Place(ulong Address, bool Encrypted, ulong? Xid, bool Guessed = false);

    public ApfsNode? Read(ulong oid, Place at)
    {
        if (at.Encrypted && crypto is null) return null;
        try
        {
            var data = reader.ReadObject(at.Address, 0, oid, at.Encrypted ? crypto : null);
            return at.Xid is { } xid && Bin.U64(data, 16) != xid ? null : ApfsNode.Parse(data, subtype, fixedSize, compare);
        }
        catch (ApfsException) { return null; }
    }

    /// <summary>Kaybolan düğüm: kimliği, seviyesi (0 yaprak; kök okunamadıysa -1) ve kapsadığı aralık.</summary>
    internal readonly record struct Lost(ulong Oid, int Level, KeyGap Gap);

    internal sealed class Walk
    {
        public Dictionary<ulong, FoundLeaf> Leaves { get; } = [];
        public List<Lost> Lost { get; } = [];
        /// <summary>Görülen (okunan ya da kaybolan) bütün düğümler.</summary>
        public HashSet<ulong> Seen { get; } = [];
        /// <summary>Yaprak kaybolmuş olabilecek aralıklar.</summary>
        public List<KeyGap> Gaps { get; set; } = [];
        /// <summary>Yaprağı haritadan değil taramadan bulunan aralıklar: kaybolan daha yeni bir hâli olabilir.</summary>
        public List<KeyGap> Uncertain { get; } = [];
    }

    private readonly record struct Pending(ulong Oid, Place? At, KeyPosition? From, KeyPosition? To, int Level, bool Guessed = false);

    /// <summary>
    /// Ağacı düzey düzey gezer; her düzey diskteki sırayla okunur (kafa az gezer). Okunamayan, sağlaması ya da kimliği tutmayan, seviyesi ya
    /// da anahtar aralığı üst düğümle uyuşmayan düğüm <see cref="Walk.Lost"/>'a yazılır, kardeşleri okunur. Aynı düğüme ikinci kez inilmez.
    /// </summary>
    /// <param name="locate">Kimliğin yeri; fiziksel ağaçta kimlik adrestir.</param>
    public Walk Run(ulong root, Func<ulong, Place?> locate, Action<long>? progress = null)
    {
        var walk = new Walk();
        var level = new List<Pending> { new(root, locate(root), null, null, -1) };
        walk.Seen.Add(root);
        while (level.Count > 0)
        {
            level.Sort((a, b) => (a.At?.Address ?? 0).CompareTo(b.At?.Address ?? 0));
            var next = new List<Pending>();
            foreach (var p in level)
            {
                progress?.Invoke(walk.Leaves.Count);
                var node = p.At is { } at ? Read(p.Oid, at) : null;
                if (node is null || p.Level >= 0 && node.Level != p.Level || !InRange(node, p.From, p.To))
                {
                    walk.Lost.Add(new Lost(p.Oid, p.Level, new KeyGap(p.From, p.To, p.Oid)));
                    continue;
                }
                if (node.Count == 0) continue; // boş birimin kökü
                if (node.IsLeaf)
                {
                    bool guessed = p.Guessed || p.At!.Value.Guessed;
                    walk.Leaves[p.Oid] = Leaf(node, p.At!.Value, guessed);
                    if (guessed) walk.Uncertain.Add(new KeyGap(p.From, p.To));
                    continue;
                }
                foreach (var c in Children(node, p.From, p.To))
                {
                    if (walk.Seen.Add(c.Oid)) next.Add(c with { At = locate(c.Oid), Guessed = p.Guessed || p.At!.Value.Guessed });
                    else walk.Lost.Add(new Lost(0, c.Level, new KeyGap(c.From, c.To))); // iki üst düğümün aynı çocuğu: bozuk
                }
            }
            level = next;
        }
        walk.Gaps = Disjoint(walk.Lost.ConvertAll(l => l.Gap));
        return walk;
    }

    public static FoundLeaf Leaf(ApfsNode node, Place at, bool old = false) => new(at.Address, node.Oid, node.Xid, node.Key(0), node.Key(node.Count - 1), old, at.Encrypted);

    private bool InRange(ApfsNode node, KeyPosition? from, KeyPosition? to) =>
        node.Count == 0 || (from is not { } f || compare(f.Key, node.Key(0)) <= 0) && (to is not { } t || compare(node.Key(node.Count - 1), t.Key) < 0);

    private static List<Pending> Children(ApfsNode node, KeyPosition? from, KeyPosition? to)
    {
        var list = new List<Pending>(node.Count);
        for (int i = 0; i < node.Count; i++)
        {
            // İlk çocuğun aralığı üst düğümünkiyle başlar: ondan küçük anahtar da oraya eklenmiş olabilir
            KeyPosition? lo = i == 0 ? from : new KeyPosition(node.Key(i), false), hi = i + 1 < node.Count ? new KeyPosition(node.Key(i + 1), false) : to;
            list.Add(new Pending(node.Child(i), null, lo, hi, node.Level - 1));
        }
        return list;
    }

    /// <summary>
    /// Kaybolan İÇ düğümlerin altındaki yapraklar: nesne haritası birimin yaşayan bütün düğümlerini bilir, ağaçta ulaşılamayanlar oradan
    /// okunur (güncel hâlleriyle). Haritadaki her düğüm okunabildiyse iç düğümün aralığında kayıp yoktur; okunamayanın aralığı bilinmiyorsa
    /// bulunan yaprakların arası kayıp sayılır.
    /// </summary>
    /// <param name="all">Haritadaki düğümler. <paramref name="mapComplete"/>: haritanın kendisi eksiksiz okundu mu.</param>
    public void Sweep(Walk walk, IReadOnlyDictionary<ulong, Place> all, bool mapComplete, Action<long>? progress = null)
    {
        if (walk.Lost.TrueForAll(l => l.Level == 0)) return;
        var interior = Disjoint(walk.Lost.Where(l => l.Level != 0).Select(l => l.Gap).ToList());
        var broken = new List<ulong>();
        var ranges = new Dictionary<ulong, KeyGap>(); // iç düğümlerden: çocuğun aralığı
        foreach (var (oid, at) in all.Where(x => !walk.Seen.Contains(x.Key) && !x.Value.Guessed).OrderBy(x => x.Value.Address))
        {
            progress?.Invoke(walk.Leaves.Count);
            var node = Read(oid, at);
            if (node is null) { broken.Add(oid); continue; }
            if (node.Count == 0) continue;
            if (node.IsLeaf)
            {
                // Yalnız kaybolan bir iç düğümün altındakiler: haritada kalmış başka bir düğüm güncel yapraklarla çakışırdı
                var leaf = Leaf(node, at);
                if (FirstOverlapping(interior, leaf.First, leaf.Last) is { } gap && InGap(leaf, gap)) walk.Leaves[oid] = leaf;
            }
            else foreach (var c in Children(node, new KeyPosition(node.Key(0), false), null)) ranges[c.Oid] = new KeyGap(c.From, c.To, c.Oid);
        }
        bool unknown = !mapComplete;
        var gaps = new List<KeyGap>();
        foreach (ulong oid in broken)
        {
            if (ranges.TryGetValue(oid, out var range) && range.To is not null) gaps.Add(range);
            else unknown = true;
        }
        if (unknown) gaps.Clear();
        foreach (var lost in walk.Lost)
        {
            // Haritada kökten başka düğüm yoksa kökün kendisi yapraktı: bütün kayıtlar onunla gitti
            if (lost.Level == 0 || lost.Oid == 0 || lost.Level < 0 && all.Count <= 1) gaps.Add(lost.Gap);
        }
        if (unknown) AddBetween(walk, interior, gaps);
        walk.Gaps = Disjoint(gaps);
    }

    /// <summary>Aralıkların (sıralı) bulunan yapraklarca kaplanmayan bölümleri.</summary>
    private void AddBetween(Walk walk, List<KeyGap> lost, List<KeyGap> gaps)
    {
        var leaves = walk.Leaves.Values.ToArray();
        Array.Sort(leaves, (a, b) => compare(a.First, b.First));
        int i = 0;
        foreach (var gap in lost)
        {
            while (i < leaves.Length && gap.From is { } f && compare(leaves[i].First, f.Key) < 0) i++;
            var from = gap.From;
            for (; i < leaves.Length && InGap(leaves[i], gap); i++)
            {
                gaps.Add(new KeyGap(from, new KeyPosition(leaves[i].First, false)));
                from = new KeyPosition(leaves[i].Last, true);
            }
            gaps.Add(new KeyGap(from, gap.To));
        }
    }

    /// <summary>Sıralı, çakışmasız aralıklardan [<paramref name="first"/>, <paramref name="last"/>] ile kesişen ilki; yoksa null.</summary>
    public KeyGap? FirstOverlapping(List<KeyGap> gaps, byte[] first, byte[] last)
    {
        int lo = 0, hi = gaps.Count; // sonu first'ten önce olmayan olan ilk aralık
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (gaps[mid].To is { } t && compare(t.Key, first) < 0) lo = mid + 1; else hi = mid;
        }
        return lo < gaps.Count && (gaps[lo].From is not { } f || compare(f.Key, last) <= 0) ? gaps[lo] : null;
    }

    private bool InGap(FoundLeaf l, KeyGap gap) =>
        (gap.From is not { } f || compare(f.Key, l.First) <= 0) && (gap.To is not { } t || compare(l.Last, t.Key) < 0);

    /// <summary>İç içe düşen aralıklar (kayıp iç düğümün içindeki kayıp yaprak) bir kez kalır.</summary>
    public List<KeyGap> Disjoint(List<KeyGap> gaps)
    {
        int Start(KeyGap a, KeyGap b) => a.From is not { } x ? b.From is null ? 0 : -1 : b.From is not { } y ? 1
            : compare(x.Key, y.Key) is var c && c != 0 ? c : x.After.CompareTo(y.After);
        gaps.Sort(Start);
        var result = new List<KeyGap>(gaps.Count);
        foreach (var g in gaps)
        {
            if (result.Count > 0 && (result[^1].To is not { } end || g.From is not { } from || compare(end.Key, from.Key) > 0))
            {
                // Çakışan ikisi birleşir; kimlik artık tek düğümü göstermez
                var last = result[^1];
                bool longer = last.To is null || g.To is { } t && compare(last.To.Value.Key, t.Key) >= 0;
                result[^1] = new KeyGap(last.From, longer ? last.To : g.To);
            }
            else result.Add(g);
        }
        return result;
    }
}
