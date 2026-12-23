using Apfs.Util;

namespace Apfs.Hfs;

/// <summary>Bir yaprak kaydının yeri.</summary>
internal readonly record struct HfsRecordPosition(uint Node, ushort Record);

/// <summary>Yaprak kaydı: anahtar (uzunluk alanı atılmış) ve değer.</summary>
internal readonly record struct HfsRecord(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, HfsRecordPosition Position);

/// <summary>Bir ağacın kayıtlarına erişim: diskteki ağaç (<see cref="HfsBTree"/>) ya da kurtarmanın topladığı yapraklar.</summary>
internal interface IHfsTree
{
    /// <summary>Anahtar karşılaştırma türü (yalnız HFSX kataloğunda anlamlı): 0xBC ikili = harf duyarlı.</summary>
    byte KeyCompareType { get; }

    /// <summary>
    /// <paramref name="compare"/>'in 0 verdiği ardışık kayıtlar, ağaç sırasıyla. compare: anahtar aralıktan önceyse negatif, sonraysa
    /// pozitif.
    /// </summary>
    IEnumerable<HfsRecord> Scan(Func<ReadOnlySpan<byte>, int> compare);

    /// <summary>Daha önce taramada görülmüş kaydı yerinden okur.</summary>
    HfsRecord At(HfsRecordPosition position);
}

/// <summary>
/// HFS+ B-ağacı (Apple TN1150 "B-Trees"): katalog, taşan parçalar ve öznitelikler aynı yapıda. Yalnız okur.
/// <para>
/// Aralık taraması: iniş, aralıktan KESİN KÜÇÜK son anahtarın çocuğuna yapılır ("küçük ya da eşit" ile inmek, birden çok yaprağa yayılan
/// klasörün başını atlardı), sonra yaprak zinciri izlenir. Karşılaştırma çağıranın verdiği sayısal alanlarla yapılır: Apple'ın ad
/// sıralama tablosu gerekmez.
/// </para>
/// Bozuk veri: düğüm boyu, tür, seviye (her inişte tam bir azalır), kayıt ofsetleri ve zincir (aynı yaprağa dönüş) denetlenir.
/// </summary>
internal sealed class HfsBTree : IHfsTree
{
    internal const sbyte KindLeaf = -1, KindIndex = 0, KindHeader = 1;
    internal const int DescriptorSize = 14, MaxDepth = 16;
    private const int CacheBytes = 16 << 20;
    internal const uint AttrBigKeys = 2, AttrVariableIndexKeys = 4;

    private readonly HfsFork _file;
    private readonly string _name;
    private readonly int _nodeSize;
    private readonly uint _nodeCount;
    private readonly uint _root;
    private readonly int _depth;
    private readonly int _maxKeyLength;
    private readonly bool _variableIndexKeys;
    private readonly LruCache<uint, Node> _nodes;

    internal sealed record Node(byte[] Data, sbyte Kind, int Height, int Count, uint Next, uint Previous);

    /// <summary>Düğümün tanımlayıcısı ve kayıt ofsetleri; tutarsızsa null ve <paramref name="problem"/>.</summary>
    internal static Node? Parse(byte[] data, out string problem)
    {
        int count = Be.U16(data, 10);
        // Kayıt ofsetleri düğümün sonunda, tersten: ilk kayıt tanımlayıcının hemen ardında, sonrakiler artan, sonuncusu boş yerin başı
        int table = data.Length - 2 * (count + 1);
        problem = "records";
        if (count == 0 || table < DescriptorSize) return null;
        problem = "offsets";
        int previous = DescriptorSize - 1;
        for (int i = 0; i <= count; i++)
        {
            int at = Be.U16(data, data.Length - 2 * (i + 1));
            if (at <= previous || at > table || (at & 1) != 0) return null;
            previous = at;
        }
        return new Node(data, (sbyte)data[8], data[9], count, Be.U32(data, 0), Be.U32(data, 4));
    }

    /// <summary>Kaydın anahtarı ve değeri (dizin düğümünde çocuğun numarası); kayıt düğüme sığmıyorsa null ve <paramref name="problem"/>.</summary>
    /// <param name="indexKeyLength">Dizin düğümünde anahtara ayrılan en az yer (değişken boylu anahtarda 0).</param>
    internal static (ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value)? Record(Node node, int index, int indexKeyLength, out string problem)
    {
        var data = node.Data;
        int start = Be.U16(data, data.Length - 2 * (index + 1)), end = Be.U16(data, data.Length - 2 * (index + 2));
        problem = "record";
        if (end - start < 2) return null;
        int keyLength = Be.U16(data, start);
        int valueAt = start + 2 + (node.Kind == KindIndex ? Math.Max(keyLength, indexKeyLength) : keyLength);
        valueAt += valueAt & 1; // kayıtlar çift ofsette başlar
        problem = "key";
        if (start + 2 + keyLength > end || valueAt > end) return null;
        return (data.AsMemory(start + 2, keyLength), data.AsMemory(valueAt, end - valueAt));
    }

    /// <param name="name">Ağacın adı (hata metninde): catalog, extents, attributes.</param>
    public HfsBTree(HfsFork file, string name)
    {
        _file = file;
        _name = name;
        Span<byte> h = stackalloc byte[DescriptorSize + 106];
        file.ReadExactly(0, h);
        var rec = h[DescriptorSize..];
        _nodeSize = Be.U16(rec, 18);
        if ((sbyte)h[8] != KindHeader || _nodeSize is < 512 or > 32768 || !System.Numerics.BitOperations.IsPow2(_nodeSize))
            throw Bad("header");
        _depth = Be.U16(rec, 0);
        _root = Be.U32(rec, 2);
        _maxKeyLength = Be.U16(rec, 20);
        KeyCompareType = rec[37];
        uint attributes = Be.U32(rec, 38);
        _variableIndexKeys = (attributes & AttrVariableIndexKeys) != 0;
        _nodeCount = (uint)Math.Min(uint.MaxValue, file.Length / (uint)_nodeSize);
        if (_depth > MaxDepth || (attributes & AttrBigKeys) == 0) throw Bad("header");
        _nodes = new LruCache<uint, Node>(CacheBytes / _nodeSize);
    }

    public byte KeyCompareType { get; }

    private ApfsException Bad(string what) => ApfsException.Corrupt(CoreText.T("Hfs.BTree", _name, what));

    private Node Load(uint number, int expectedHeight)
    {
        if (!_nodes.TryGet(number, out var node))
        {
            if (number == 0 || number >= _nodeCount) throw Bad($"node {number}");
            var data = new byte[_nodeSize];
            _file.ReadExactly((ulong)number * (uint)_nodeSize, data);
            node = Parse(data, out string problem) ?? throw Bad($"node {number} {problem}");
            _nodes.Add(number, node);
        }
        if (node.Height != expectedHeight || node.Kind != (expectedHeight == 1 ? KindLeaf : KindIndex)) throw Bad($"node {number} level");
        return node;
    }

    /// <summary>Kaydın anahtarı ve değeri; dizin düğümünde değer çocuğun numarasıdır.</summary>
    private (ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value) Record(Node node, int index) =>
        Record(node, index, _variableIndexKeys ? 0 : _maxKeyLength, out string problem) ?? throw Bad(problem);

    public IEnumerable<HfsRecord> Scan(Func<ReadOnlySpan<byte>, int> compare)
    {
        if (_depth == 0) yield break; // boş ağaç
        uint number = _root;
        for (int height = _depth; height > 1; height--)
        {
            var node = Load(number, height);
            // Aralıktan önceki son anahtar (yoksa ilk kayıt): ikili arama
            int lo = 0, hi = node.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (compare(Record(node, mid).Key.Span) < 0) lo = mid + 1; else hi = mid;
            }
            number = Be.U32(Record(node, Math.Max(0, lo - 1)).Value.Span, 0);
        }

        HashSet<uint>? visited = null;
        for (var leaf = Load(number, 1); ;)
        {
            for (int i = 0; i < leaf.Count; i++)
            {
                var (key, value) = Record(leaf, i);
                int c = compare(key.Span);
                if (c < 0) continue;
                if (c > 0) yield break;
                yield return new HfsRecord(key, value, new HfsRecordPosition(number, (ushort)i));
            }
            if (leaf.Next == 0) yield break;
            (visited ??= []).Add(number);
            number = leaf.Next;
            if (visited.Contains(number)) throw Bad("leaf chain");
            leaf = Load(number, 1);
        }
    }

    public HfsRecord At(HfsRecordPosition position)
    {
        var leaf = Load(position.Node, 1);
        if (position.Record >= leaf.Count) throw Bad("record");
        var (key, value) = Record(leaf, position.Record);
        return new HfsRecord(key, value, position);
    }
}
