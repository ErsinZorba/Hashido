using Apfs.Hfs;
using Apfs.Util;
using Apfs.Volume;
using static Apfs.BTree.BTree;
using HfsNode = Apfs.Hfs.HfsBTree.Node;

namespace Apfs.Recovery;

/// <summary>
/// HFS+ B-ağacı dosyasının bulunan yaprakları (1.9.8). Düğümlerde sağlama ve işlem numarası yoktur: dosya baştan sona okunur, iç yapısı tutan
/// düğümler alınır. Bir yaprak ancak kökten inilerek ya da güncel bir komşusunun çift yönlü bağıyla ulaşılıyorsa GÜNCELDİR; ulaşılamayan ya da
/// ağacın ayırma haritasında boş görünen yaprak silinmiş kayıtlar taşıyabilir → "eski kayıt", yalnız kopuk aralıklarda kullanılır.
/// </summary>
internal sealed class HfsNodes : IHfsTree
{
    private const int CacheBytes = 32 << 20;

    private readonly IDataReader _file;
    private readonly int _nodeSize;
    private readonly LruCache<ulong, HfsNode> _cache;

    /// <summary>Düğümün gezinti için gereken özeti.</summary>
    private sealed record Info(sbyte Kind, int Height, uint Next, uint Previous, byte[] First, byte[] Last, uint[] Children);

    public SalvagedLeaves Leaves { get; }
    /// <summary>Kopuk aralık vardı (eski yapraklarla dolmuş olsa da).</summary>
    public bool Lossy { get; }
    /// <summary>Ağacın başlığı okundu: yaprakların hepsinin bu ağaçtan olduğu biliniyor.</summary>
    public bool IsProven { get; }
    public byte KeyCompareType { get; } = 0xBC;

    /// <summary>B-ağacının ilk düğümü (başlık) mü: tür, düğüm boyu ve derinlik.</summary>
    public static bool IsHeaderNode(ReadOnlySpan<byte> b) =>
        b.Length >= HfsBTree.DescriptorSize + 42 && (sbyte)b[8] == HfsBTree.KindHeader && b[9] == 0 && Be.U16(b, 10) == 3
        && Be.U16(b, 32) is >= 512 and <= 32768 and var size && System.Numerics.BitOperations.IsPow2(size)
        && Be.U16(b, 14) <= HfsBTree.MaxDepth && (Be.U32(b, 14 + 38) & HfsBTree.AttrBigKeys) != 0;

    /// <param name="order">Anahtarların tam sırası (katalogda ad için yaklaşık: yalnız eski yaprakların kırpılmasında önemli).</param>
    /// <param name="ascending">Komşu anahtarların kesin bilinen sırası (katalogda yalnız üst klasör kimliği).</param>
    public HfsNodes(IDataReader file, KeyComparison order, KeyComparison ascending)
    {
        _file = file;
        var head = new byte[512];
        bool hasHeader = TryRead(0, head) && IsHeaderNode(head);
        _nodeSize = hasHeader ? Be.U16(head, 32) : GuessNodeSize(file, ascending);
        _cache = new LruCache<ulong, HfsNode>(CacheBytes / _nodeSize);
        Leaves = new SalvagedLeaves(order, Records);
        int indexKeyLength = 0;
        uint root = 0, firstLeaf = 0, lastLeaf = 0;
        int depth = 0;
        if (hasHeader)
        {
            depth = Be.U16(head, 14);
            root = Be.U32(head, 16);
            (firstLeaf, lastLeaf) = (Be.U32(head, 24), Be.U32(head, 28));
            if ((Be.U32(head, 14 + 38) & HfsBTree.AttrVariableIndexKeys) == 0) indexKeyLength = Be.U16(head, 34);
            KeyCompareType = head[14 + 37];
        }

        var nodes = ReadAll(indexKeyLength, ascending);
        var isFree = hasHeader ? FreeNodes(nodes) : _ => false;
        var current = new HashSet<uint>();
        if (hasHeader) Descend(root, depth);
        if (current.Count == 0) WholeChain();
        Follow();
        current.RemoveWhere(n => isFree(n));

        var gaps = new List<KeyGap>();
        var chain = Ordered(gaps, isEmpty: hasHeader && depth == 0);
        Lossy = gaps.Count > 0;
        IsProven = hasHeader;
        var old = Lossy ? nodes.Where(x => x.Value.Kind == HfsBTree.KindLeaf && !current.Contains(x.Key)).Select(x => Found(x.Key, isFree(x.Key) ? 0u : 1u)).ToList() : [];
        Leaves.Build(chain, gaps, old, ordered: true);

        FoundLeaf Found(uint n, ulong rank) => new(n, 0, rank, nodes[n].First, nodes[n].Last);

        bool IsLeaf(uint n) => nodes.TryGetValue(n, out var i) && i.Kind == HfsBTree.KindLeaf;

        // Kökten iniş: her inişte seviye tam bir azalır
        void Descend(uint number, int height)
        {
            var level = new List<uint> { number };
            for (; height >= 1 && level.Count > 0; height--)
            {
                var next = new List<uint>();
                foreach (uint n in level.Distinct())
                {
                    if (!nodes.TryGetValue(n, out var i) || i.Height != height) continue;
                    if (i.Kind == HfsBTree.KindLeaf) current.Add(n); else next.AddRange(i.Children);
                }
                level = next;
            }
        }

        // Kökten hiçbir yaprağa ulaşılamıyorsa (başlık ya da dizin düğümleri kayıp): iki ucu da kapalı (öncesi ve sonrası olmayan), çift bağları tutan
        // yaprak zinciri günceldir. Gerçek zincir de kopuksa ağaçtan düşmüş bir yaprak tek başına "kapalı" görünür → uçlar başlıktakilerle aynı olmalı;
        // başlık yoksa zincir yaprakların çoğunu tutmalı ve sağlam dizin düğümlerinin gösterdiği her yaprağı içermeli
        void WholeChain()
        {
            HashSet<uint> best = [];
            foreach (var (n, i) in nodes)
            {
                if (i.Kind != HfsBTree.KindLeaf || i.Previous != 0) continue;
                var seen = new HashSet<uint> { n };
                uint at = n;
                while (Linked(at, nodes[at].Next) && seen.Add(nodes[at].Next)) at = nodes[at].Next;
                if (nodes[at].Next != 0 || seen.Count <= best.Count || hasHeader && (n != firstLeaf || at != lastLeaf)) continue;
                best = seen;
            }
            if (!hasHeader)
            {
                int leaves = nodes.Values.Count(i => i.Kind == HfsBTree.KindLeaf);
                if (best.Count < 2 || best.Count * 2 <= leaves
                    || nodes.Values.Any(i => i.Kind == HfsBTree.KindIndex && i.Height == 2 && i.Children.Any(c => !best.Contains(c)))) return;
            }
            current.UnionWith(best);
        }

        bool Linked(uint a, uint b) => b != 0 && a != b && IsLeaf(b) && nodes[b].Previous == a && nodes[a].Next == b && ascending(nodes[a].Last, nodes[b].First) <= 0;

        // Güncel yaprağın komşusu, bağ iki yönde de tutuyorsa günceldir (üstündeki dizin düğümü kayıp olabilir)
        void Follow()
        {
            var queue = new Queue<uint>(current);
            while (queue.TryDequeue(out uint n))
            {
                if (Linked(n, nodes[n].Next) && current.Add(nodes[n].Next)) queue.Enqueue(nodes[n].Next);
                uint p = nodes[n].Previous;
                if (p != 0 && IsLeaf(p) && Linked(p, n) && current.Add(p)) queue.Enqueue(p);
            }
        }

        // Güncel yapraklar bağ sırasıyla; bağın koptuğu her yer kayıp aralıktır
        List<FoundLeaf> Ordered(List<KeyGap> lost, bool isEmpty)
        {
            var result = new List<FoundLeaf>(current.Count);
            if (current.Count == 0)
            {
                if (!isEmpty) lost.Add(new KeyGap(null, null));
                return result;
            }
            var heads = current.Where(n => !(current.Contains(nodes[n].Previous) && Linked(nodes[n].Previous, n))).ToList();
            if (heads.Count == 0)
            {
                // Başı olmayan halka: bağlar bozuk
                current.Clear();
                lost.Add(new KeyGap(null, null));
                return result;
            }
            heads.Sort((a, b) => order(nodes[a].First, nodes[b].First));
            uint tail = 0;
            foreach (uint head in heads)
            {
                if (tail != 0) lost.Add(new KeyGap(new KeyPosition(nodes[tail].Last, true), new KeyPosition(nodes[head].First, false)));
                else if (nodes[head].Previous != 0) lost.Add(new KeyGap(null, new KeyPosition(nodes[head].First, false)));
                for (tail = head; ; tail = nodes[tail].Next)
                {
                    result.Add(Found(tail, 0));
                    if (!Linked(tail, nodes[tail].Next) || !current.Contains(nodes[tail].Next)) break;
                }
            }
            if (nodes[tail].Next != 0) lost.Add(new KeyGap(new KeyPosition(nodes[tail].Last, true), null));
            if (result.Count < current.Count)
            {
                // Sağlam zincirin yanında kendi içine dönen yapraklar: güncel sayılmaz, aralıkları kayıptır
                var kept = result.Select(l => (uint)l.Address).ToHashSet();
                foreach (uint n in current.Where(n => !kept.Contains(n)).ToList())
                {
                    lost.Add(new KeyGap(new KeyPosition(nodes[n].First, false), new KeyPosition(nodes[n].Last, true)));
                    current.Remove(n);
                }
            }
            return result;
        }
    }

    private bool TryRead(ulong offset, Span<byte> buffer)
    {
        try { return _file.Read(offset, buffer) == buffer.Length; }
        catch (ApfsException) { return false; }
    }

    /// <summary>Dosyanın bütün düğümleri baştan sona; iç yapısı tutmayan atlanır.</summary>
    private Dictionary<uint, Info> ReadAll(int indexKeyLength, KeyComparison ascending)
    {
        var nodes = new Dictionary<uint, Info>();
        var buffer = new byte[Math.Max(TolerantDevice.Chunk, _nodeSize)];
        var holes = new List<(long, long)>();
        long length = (long)(_file.Length / (ulong)_nodeSize * (ulong)_nodeSize);
        var missing = new Queue<(ulong Start, ulong End)>((_file as HfsFork)?.Missing() ?? []);
        for (long at = 0; at < length;)
        {
            // Yeri bilinmeyen bölüm düğüm düğüm denenmez
            while (missing.TryPeek(out var gone) && gone.End <= (ulong)at) missing.Dequeue();
            if (missing.TryPeek(out var skip) && skip.Start <= (ulong)at)
            {
                at = (long)Math.Min((ulong)length, (skip.End + (ulong)_nodeSize - 1) / (ulong)_nodeSize * (ulong)_nodeSize);
                continue;
            }
            int n = (int)Math.Min(buffer.Length, length - at);
            holes.Clear();
            TolerantDevice.ReadAround((o, b) => { if (_file.Read((ulong)o, b) != b.Length) throw ApfsException.Corrupt(CoreText.T("Hfs.BTree", "", "short")); },
                at, buffer.AsSpan(0, n), holes, _nodeSize);
            for (int i = 0; i < n; i += _nodeSize)
                if (Examine(buffer.AsSpan(i, _nodeSize).ToArray(), indexKeyLength, ascending) is { } info) nodes[(uint)((at + i) / _nodeSize)] = info;
            at += n;
        }
        return nodes;
    }

    private static Info? Examine(byte[] data, int indexKeyLength, KeyComparison ascending)
    {
        try
        {
            if (HfsBTree.Parse(data, out _) is not { } node) return null;
            bool leaf = node.Kind == HfsBTree.KindLeaf && node.Height == 1, index = node.Kind == HfsBTree.KindIndex && node.Height is > 1 and <= HfsBTree.MaxDepth;
            if (!leaf && !index) return null;
            var children = index ? new uint[node.Count] : [];
            byte[] first = [], last = [];
            for (int i = 0; i < node.Count; i++)
            {
                if (HfsBTree.Record(node, i, indexKeyLength, out _) is not { } r) return null;
                if (index) children[i] = Be.U32(r.Value.Span, 0);
                var key = r.Key.ToArray();
                if (ascending(i == 0 ? key : last, key) > 0) return null;
                if (i == 0) first = key;
                last = key;
            }
            return new Info(node.Kind, node.Height, node.Next, node.Previous, first, last, children);
        }
        catch (ApfsException) { return null; }
    }

    /// <summary>
    /// Ağacın ayırma haritasına göre boş düğümler: harita başlık düğümünün üçüncü kaydında, sığmayanı ona bağlı harita düğümlerinde (tür 2).
    /// Haritanın okunamayan bölümü "dolu" sayılır.
    /// </summary>
    private Func<uint, bool> FreeNodes(Dictionary<uint, Info> nodes)
    {
        var used = new List<byte>();
        var data = new byte[_nodeSize];
        uint number = 0;
        for (int step = 0; step < 4096 && TryRead((ulong)number * (uint)_nodeSize, data); step++)
        {
            if (HfsBTree.Parse(data, out _) is not { } node || step > 0 && node.Kind != 2) break;
            int record = step == 0 ? 2 : 0;
            if (node.Count <= record) break;
            int start = Be.U16(data, _nodeSize - 2 * (record + 1)), end = Be.U16(data, _nodeSize - 2 * (record + 2));
            used.AddRange(data.AsSpan(start, end - start));
            if (node.Next == 0) break;
            number = node.Next;
        }
        return n => n / 8 < (uint)used.Count && (used[(int)(n / 8)] & 0x80 >> (int)(n % 8)) == 0;
    }

    /// <summary>Başlık düğümü kayıpsa düğüm boyu: dosyanın başında en çok yer tutan geçerli düğümü veren boy.</summary>
    private static int GuessNodeSize(IDataReader file, KeyComparison ascending)
    {
        var buffer = new byte[(int)Math.Min(file.Length, 8UL << 20) / 32768 * 32768];
        if (buffer.Length == 0) return 4096;
        TolerantDevice.ReadAround((o, b) => file.Read((ulong)o, b), 0, buffer, [], 32768);
        int best = 4096, most = 0;
        for (int size = 512; size <= 32768; size *= 2)
        {
            int valid = 0;
            for (int at = 0; at < buffer.Length; at += size)
                if (Examine(buffer.AsSpan(at, size).ToArray(), 0, ascending) is not null) valid += size;
            if (valid > most) (best, most) = (size, valid);
        }
        return best;
    }

    // ---- Kayıtlar ----

    private HfsNode? Load(ulong number)
    {
        if (_cache.TryGet(number, out var node)) return node;
        var data = new byte[_nodeSize];
        if (!TryRead(number * (uint)_nodeSize, data) || HfsBTree.Parse(data, out _) is not { Kind: HfsBTree.KindLeaf } read) return null;
        _cache.Add(number, read);
        return read;
    }

    private IEnumerable<(ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, int)> Records(ulong number)
    {
        var node = Load(number) ?? throw ApfsException.Corrupt(CoreText.T("Recovery.LeafLostLater", number));
        for (int i = 0; i < node.Count; i++)
            if (HfsBTree.Record(node, i, 0, out _) is { } r) yield return (r.Key, r.Value, i);
    }

    public IEnumerable<HfsRecord> Scan(Func<ReadOnlySpan<byte>, int> compare) => Leaves.Scan(compare).Select(ToRecord);

    public static HfsRecord ToRecord(SalvagedLeaves.Record r) => new(r.Key, r.Value, new HfsRecordPosition((uint)r.Address, (ushort)r.Index));

    public HfsRecord At(HfsRecordPosition position)
    {
        if (Load(position.Node) is { } node && position.Record < node.Count && HfsBTree.Record(node, position.Record, 0, out _) is { } r)
            return new HfsRecord(r.Key, r.Value, position);
        throw ApfsException.Corrupt(CoreText.T("Hfs.BTree", "", $"node {position.Node}"));
    }
}
