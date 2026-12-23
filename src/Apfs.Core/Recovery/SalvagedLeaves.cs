using static Apfs.BTree.BTree;

namespace Apfs.Recovery;

/// <summary>Anahtar sırasında bir yer: <paramref name="Key"/>'in hemen öncesi ya da (<paramref name="After"/>) hemen sonrası.</summary>
internal readonly record struct KeyPosition(byte[] Key, bool After);

/// <summary>Anahtar sırasında kayıt kaybolmuş olabilecek aralık; null uç sınırsız.</summary>
/// <param name="Oid">Kaybolan düğümün kimliği (bilinmiyorsa 0).</param>
internal readonly record struct KeyGap(KeyPosition? From, KeyPosition? To, ulong Oid = 0);

/// <summary>Bulunan bir yaprak: yeri, ilk ve son anahtarı.</summary>
/// <param name="Rank">Aynı aralığı birden çok eski yaprak kaplıyorsa büyüğü yeğlenir.</param>
/// <param name="Old">Ağaçtaki yeri biliniyor ama güncel olduğu kanıtlanamıyor.</param>
/// <param name="Encrypted">Düğüm şifreli (şifrelemesi yarım birimde ikisi bir arada olabilir).</param>
internal sealed record FoundLeaf(ulong Address, ulong Oid, ulong Rank, byte[] First, byte[] Last, bool Old = false, bool Encrypted = false);

/// <summary>
/// Ağaç yerine geçen sıralı yaprak dizisi (1.9.8). Güncel yapraklar olduğu gibi, eski kayıttan gelenler yalnız KAYIP aralıklarda ve oraya
/// kırpılmış durur; hangi kaydın eski olduğu ve hangi aralığın hâlâ kayıp olduğu bilinir. APFS'in ve HFS+'ın ağaçları için ortak.
/// </summary>
/// <param name="read">Yaprağın kayıtları, sırayla; artık okunamıyorsa <see cref="ApfsException"/> (boş sayılmaz: ölmekte olan diskte kayıtlar sessizce kaybolurdu).</param>
internal sealed class SalvagedLeaves(KeyComparison compare, Func<ulong, IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, int Index)>> read)
{
    private readonly record struct Segment(ulong Address, byte[] Start, KeyPosition? From, KeyPosition? To, bool Old);

    internal readonly record struct Record(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, ulong Address, int Index, bool Old);

    private Segment[] _segments = [];
    private KeyGap[] _gaps = [];

    /// <summary>
    /// Kaydı kaybolmuş olabilecek aralıklar, sıralı. Eski yaprakla doldurulan aralık da buradadır: eski yaprak, kaybolan yaprağa sonradan eklenen
    /// kayıtları bilmez.
    /// </summary>
    public IReadOnlyList<KeyGap> Gaps => _gaps;
    /// <summary>Gezinti sırasında bulunan bir yaprak sonradan okunamadı (<see cref="All"/>).</summary>
    public bool LostLater { get; private set; }
    public bool HasOld { get; private set; }
    public int LeafCount => _segments.Length;

    // Yer ile anahtar: yer anahtardan önceyse negatif, sonraysa pozitif (hiç 0 değil)
    private int At(KeyPosition p, ReadOnlySpan<byte> key) => compare(p.Key, key) is var c && c != 0 ? c : p.After ? 1 : -1;
    private int At(KeyPosition a, KeyPosition b) => compare(a.Key, b.Key) is var c && c != 0 ? c : a.After.CompareTo(b.After);
    private KeyPosition? Later(KeyPosition? a, KeyPosition? b) => a is null ? b : b is null ? a : At(a.Value, b.Value) >= 0 ? a : b;
    private KeyPosition? Earlier(KeyPosition? a, KeyPosition? b) => a is null ? b : b is null ? a : At(a.Value, b.Value) <= 0 ? a : b;
    private bool IsEmpty(KeyPosition? from, KeyPosition? to) => from is { } f && to is { } t && At(f, t) >= 0;
    private int CompareStart(KeyPosition? a, KeyPosition? b) => a is null ? b is null ? 0 : -1 : b is null ? 1 : At(a.Value, b.Value);

    /// <summary>
    /// Diziyi kurar: <paramref name="current"/> güncel yapraklar (çakışmasız), <paramref name="gaps"/> kayıp aralıklar. <paramref name="old"/>
    /// yaprakları kayıp aralıklara yerleştirilir: önce kaybolan düğümün kendisinin eski hâli, sonra en yenisi.
    /// </summary>
    /// <param name="ordered">Güncel yaprakların verildiği sıra korunur (sıra zaten biliniyor); yoksa ilk anahtara göre dizilir.</param>
    /// <param name="uncertain">Yaprağı bulunan ama en yeni hâli olduğu bilinmeyen aralıklar: doldurulmaz, kayıp olabilir sayılır.</param>
    public void Build(IReadOnlyCollection<FoundLeaf> current, List<KeyGap> gaps, List<FoundLeaf> old, bool ordered = false, List<KeyGap>? uncertain = null)
    {
        var segments = new List<Segment>(current.Count);
        foreach (var l in current) segments.Add(new Segment(l.Address, l.First, null, null, l.Old));
        gaps.Sort((a, b) => CompareStart(a.From, b.From));
        if (old.Count > 0 && gaps.Count > 0)
        {
            old.Sort((a, b) => compare(a.First, b.First));
            // Buraya dek görülen en büyük son anahtar: aralığın solunda nerede durulacağı
            var furthest = new byte[old.Count][];
            for (int i = 0; i < old.Count; i++) furthest[i] = i > 0 && compare(furthest[i - 1], old[i].Last) > 0 ? furthest[i - 1] : old[i].Last;
            foreach (var gap in gaps) Fill(gap, old, furthest, segments);
        }
        if (!ordered) segments.Sort((a, b) => compare(a.Start, b.Start));
        else if (segments.Count > current.Count)
        {
            // Güncel yaprakların bilinen sırası korunur, eskiler aralarına girer
            var added = segments.GetRange(current.Count, segments.Count - current.Count);
            added.Sort((a, b) => compare(a.Start, b.Start));
            var merged = new List<Segment>(segments.Count);
            int next = 0;
            foreach (var s in segments.Take(current.Count))
            {
                while (next < added.Count && compare(added[next].Start, s.Start) < 0) merged.Add(added[next++]);
                merged.Add(s);
            }
            merged.AddRange(added.Skip(next));
            segments = merged;
        }
        _segments = segments.ToArray();
        if (uncertain is { Count: > 0 })
        {
            gaps = [.. gaps, .. uncertain];
            gaps.Sort((a, b) => CompareStart(a.From, b.From));
        }
        _gaps = Merge(gaps);
        HasOld = segments.Exists(s => s.Old);
    }

    /// <summary>Sıralı aralıklardan çakışmasız dizi (ikili arama için).</summary>
    private KeyGap[] Merge(List<KeyGap> gaps)
    {
        var result = new List<KeyGap>(gaps.Count);
        foreach (var g in gaps)
        {
            if (result.Count > 0 && result[^1] is var last && (last.To is null || g.From is null || At(last.To.Value, g.From.Value) >= 0))
                result[^1] = new KeyGap(last.From, last.To is null || g.To is null ? null : Later(last.To, g.To));
            else result.Add(g);
        }
        return result.ToArray();
    }

    /// <summary>
    /// Aralığı süpürür: her yerde, orayı kaplayan yapraklardan en öncelikli olan geçerlidir (n log n: büyük kayıpta yüz binlerce aday olabilir).
    /// </summary>
    private void Fill(KeyGap gap, List<FoundLeaf> old, byte[][] furthest, List<Segment> segments)
    {
        int lo = 0, hi = old.Count; // başı aralığın sonundan önce olan yapraklar
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (gap.To is null || At(gap.To.Value, old[mid].First) > 0) lo = mid + 1; else hi = mid;
        }
        int end = lo, start = lo;
        while (start > 0 && (gap.From is null || At(gap.From.Value, furthest[start - 1]) < 0)) start--;

        // Öncelik: kaybolan düğümün kendisi, sonra en yenisi
        var active = new PriorityQueue<int, (int, ulong, int)>();
        KeyPosition? at = gap.From;
        int next = start;
        while (true)
        {
            while (active.TryPeek(out int done, out _) && at is { } reached && At(new KeyPosition(old[done].Last, true), reached) <= 0) active.Dequeue();
            if (active.Count == 0)
            {
                if (next >= end) return;
                at = Later(at, new KeyPosition(old[next].First, false));
            }
            for (; next < end && At(new KeyPosition(old[next].First, false), at!.Value) <= 0; next++)
                active.Enqueue(next, (gap.Oid != 0 && old[next].Oid == gap.Oid ? 0 : 1, ulong.MaxValue - old[next].Rank, next));
            if (!active.TryPeek(out int top, out _)) continue;
            if (At(new KeyPosition(old[top].Last, true), at!.Value) <= 0) continue;
            var to = Earlier(gap.To, new KeyPosition(old[top].Last, true));
            if (next < end) to = Earlier(to, new KeyPosition(old[next].First, false));
            if (IsEmpty(at, to)) return;
            // Aynı yaprağın sürmesi tek bölümdür
            if (segments.Count > 0 && segments[^1] is { Old: true } last && last.Address == old[top].Address && last.To is { } before && At(before, at.Value) == 0)
                segments[^1] = last with { To = to };
            else segments.Add(new Segment(old[top].Address, at.Value.Key, at, to, true));
            at = to;
        }
    }

    /// <summary><paramref name="range"/>'in 0 verdiği kayıtlar (anahtar aralıktan önceyse negatif, sonraysa pozitif).</summary>
    /// <param name="skipLost">Artık okunamayan yaprak atlanır ve <see cref="LostLater"/> olur (klasör listesi: gerisi yine gelsin).</param>
    public IEnumerable<Record> Scan(Func<ReadOnlySpan<byte>, int> range, bool skipLost = false)
    {
        int lo = 0, hi = _segments.Length; // başı aralıktan kesin önce olan son yaprak
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (range(_segments[mid].Start) < 0) lo = mid + 1; else hi = mid;
        }
        for (int i = Math.Max(0, lo - 1); i < _segments.Length; i++)
        {
            var s = _segments[i];
            if (range(s.Start) > 0) yield break;
            IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, int Index)> records;
            try { records = skipLost ? read(s.Address).ToList() : read(s.Address); }
            catch (ApfsException) when (skipLost)
            {
                LostLater = true;
                continue;
            }
            foreach (var (key, value, index) in records)
            {
                int c = range(key.Span);
                if (c < 0) continue;
                if (c > 0) break;
                if (s.From is { } f && At(f, key.Span) > 0 || s.To is { } t && At(t, key.Span) < 0) continue;
                yield return new Record(key, value, s.Address, index, s.Old);
            }
        }
    }

    /// <summary>Bütün kayıtlar; yapraklar diskteki sırayla okunur (kafa az gezer), kayıtlar yaprak içinde anahtar sırasıyla.</summary>
    public IEnumerable<Record> All()
    {
        foreach (var s in _segments.OrderBy(s => s.Address))
        {
            List<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, int Index)> records;
            try { records = read(s.Address).ToList(); }
            catch (ApfsException)
            {
                LostLater = true;
                continue;
            }
            foreach (var (key, value, index) in records)
                if (!(s.From is { } f && At(f, key.Span) > 0 || s.To is { } t && At(t, key.Span) < 0)) yield return new Record(key, value, s.Address, index, s.Old);
        }
    }

    /// <summary>[<paramref name="from"/>, <paramref name="to"/>) aralığından kayıt kaybolmuş olabilir mi.</summary>
    public bool MayBeLost(byte[] from, byte[] to)
    {
        int lo = 0, hi = _gaps.Length; // sonu from'dan sonra olan ilk aralık
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_gaps[mid].To is { } t && At(t, from) < 0) lo = mid + 1; else hi = mid;
        }
        return lo < _gaps.Length && (_gaps[lo].From is not { } f || compare(f.Key, to) < 0);
    }
}
