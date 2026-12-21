using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Diagnostics;

/// <summary>
/// Tam denetimin dosya sistemi tabloları (1.9.5): nesne başına belleği düşürmek için inode, dizin girdisi ve extent'ler
/// nesne yerine düz struct dizilerinde; adlar UTF-16 string yerine diskteki UTF-8 baytlarıyla tek bir alanda (<see cref="NameArena"/>).
/// Kurallar değişmedi: denetimin raporu eski düzenin raporuyla satır satır aynıdır (test projesinde <c>LegacyFullCheck</c> kehaneti).
/// </summary>
public static partial class FullCheck
{
    /// <summary>
    /// Parça parça büyüyen dizi: büyürken kopyalanmaz (List'in iki katına çıkarken bir süre tuttuğu eski dizi tepe belleğe girmez),
    /// boşluk en çok bir parça.
    /// </summary>
    private sealed class ChunkList<T> where T : struct
    {
        private const int Shift = 12, Size = 1 << Shift, Mask = Size - 1;
        private T[][] _chunks = [];

        public int Count { get; private set; }

        public ref T this[int i] => ref _chunks[i >> Shift][i & Mask];

        /// <summary>Sona ekler, sırasını döndürür.</summary>
        public int Add(T item)
        {
            int c = Count >> Shift;
            if ((Count & Mask) == 0)
            {
                if (c == _chunks.Length) Array.Resize(ref _chunks, Math.Max(4, c * 2));
                _chunks[c] = new T[Size];
            }
            _chunks[c][Count & Mask] = item;
            return Count++;
        }
    }

    /// <summary>
    /// Kimlik → sıra eşlemesi; sıra ilk eklenme sırasıdır (Dictionary'nin silmesiz gezinme sırası gibi). Kimlikler artan sırayla
    /// geldikçe (sağlam ağaçta kayıtlar anahtar sırasıyla gelir) yalnız kimlik dizisi tutulur, arama ikili; sıra dışı yeni bir kimlik
    /// gelince bir kez sözlüğe geçilir (bozuk ağaçta da sonuç aynı).
    /// </summary>
    private sealed class IdIndex
    {
        private readonly ChunkList<ulong> _keys = new();
        private Dictionary<ulong, int>? _map;

        public int Count => _keys.Count;

        public ulong KeyAt(int i) => _keys[i];

        public bool Contains(ulong key) => TryGet(key, out _);

        public bool TryGet(ulong key, out int index)
        {
            if (_map is not null) return _map.TryGetValue(key, out index);
            int lo = 0, hi = _keys.Count - 1;
            while (lo <= hi)
            {
                int mid = (int)((uint)(lo + hi) >> 1);
                ulong k = _keys[mid];
                if (k == key) { index = mid; return true; }
                if (k < key) lo = mid + 1; else hi = mid - 1;
            }
            index = -1;
            return false;
        }

        /// <summary>Kimliğin sırası; yoksa sona eklenir (<paramref name="added"/>) — çağıran değer dizisine de aynı sırada ekler.</summary>
        public int GetOrAdd(ulong key, out bool added)
        {
            added = true;
            if (_map is null && (_keys.Count == 0 || key > _keys[_keys.Count - 1])) return _keys.Add(key);
            if (TryGet(key, out int index)) { added = false; return index; }
            if (_map is null)
            {
                _map = new Dictionary<ulong, int>(_keys.Count + 1);
                for (int k = 0; k < _keys.Count; k++) _map[_keys[k]] = k;
            }
            index = _keys.Add(key);
            _map[key] = index;
            return index;
        }
    }

    /// <summary>Kimliğe bağlı sayaç (dstream başvuru sayısı, veri akışı sahibi sayısı); gezinme ilk eklenme sırasıyla.</summary>
    private sealed class IdCounts
    {
        private readonly IdIndex _ids = new();
        private readonly ChunkList<uint> _values = new();

        public int Count => _ids.Count;
        public ulong KeyAt(int i) => _ids.KeyAt(i);
        public uint ValueAt(int i) => _values[i];
        public bool Contains(ulong key) => _ids.Contains(key);

        public bool TryGet(ulong key, out uint value)
        {
            bool found = _ids.TryGet(key, out int i);
            value = found ? _values[i] : 0;
            return found;
        }

        public void Set(ulong key, uint value)
        {
            int i = _ids.GetOrAdd(key, out bool added);
            if (added) _values.Add(value); else _values[i] = value;
        }

        public void Increment(ulong key)
        {
            int i = _ids.GetOrAdd(key, out bool added);
            if (added) _values.Add(1); else _values[i]++;
        }
    }

    /// <summary>Dizin girdisi ve inode adlarının diskteki baytları, 64 KiB'lık parçalarda (bir ad parçaya bölünmez; ad ≤ 64 KiB - 1).</summary>
    private sealed class NameArena
    {
        private const int Size = 1 << 16;
        private readonly List<byte[]> _chunks = [];
        private int _used = Size;

        /// <summary>Eklenen ad sayısı ve toplam baytı (1.9.6: bütçe denetimi, <see cref="CheckNameBudget"/>).</summary>
        public long Count, Bytes;

        public long Add(ReadOnlySpan<byte> s)
        {
            Count++;
            if (s.Length == 0) return 0;
            Bytes += s.Length;
            if (Size - _used < s.Length) { _chunks.Add(new byte[Size]); _used = 0; CheckNameBudget(Bytes, Count); }
            long at = (long)(_chunks.Count - 1) * Size + _used;
            s.CopyTo(_chunks[^1].AsSpan(_used));
            _used += s.Length;
            return at;
        }

        public ReadOnlySpan<byte> Get(long at, int length) =>
            length == 0 ? default : _chunks[(int)(at / Size)].AsSpan((int)(at % Size), length);
    }

    /// <summary>Kuralların kullandığı inode alanları; adın baytları <see cref="NameArena"/>'da (NAME alanının değeri).</summary>
    private struct InodeRec
    {
        public ulong ParentId, PrivateId, DataSize, AllocatedSize;
        public long NameAt;
        public int ChildrenOrLinks, Drecs, Children;
        /// <summary>Anahtar sırasıyla ilk dizin girdisinin sırası (temizlenebilir klasördeki girdi sayılmaz); yoksa -1.</summary>
        public int FirstDrec;
        public ushort Mode, NameLength;
        public bool HasDataStream, HasName;

        public readonly bool IsDirectory => (Mode & Inode.ModeTypeMask) == Inode.ModeDir;
        public readonly bool IsRegularFile => (Mode & Inode.ModeTypeMask) == Inode.ModeRegular;
        public readonly bool IsSymlink => (Mode & Inode.ModeTypeMask) == Inode.ModeSymlink;
    }

    /// <summary>Dizin girdisi: üst, hedef, tür; adın baytları (anahtardaki ad, NUL dahil) <see cref="NameArena"/>'da.</summary>
    private struct DrecRec
    {
        public ulong Parent, FileId;
        public long NameAt;
        public ushort NameLength;
        public DirEntryType Type;
    }

    private struct ExtRec
    {
        public ulong Logical, Len, Phys;
    }

    /// <summary>Bir veri akışının extent'leri: <see cref="Start"/>'tan ardışık <see cref="Count"/> tane; akış ağaçta kesintili gelirse kalanı <see cref="More"/>'da (ekleme sırası korunur).</summary>
    private struct StreamRec
    {
        public int Start, Count;
        public List<ExtRec>? More;
    }

    /// <summary>Bir birimin dosya sistemi tabloları.</summary>
    private sealed class FsTables
    {
        public IdIndex InodeIds = new();
        public ChunkList<InodeRec> Inodes = new();
        public ChunkList<DrecRec> Drecs = new();
        /// <summary>SIBLING_ID taşıyan dizin girdileri (sert bağ; az).</summary>
        public Dictionary<int, ulong> DrecSiblings = [];
        public NameArena Names = new();
        public readonly IdIndex StreamIds = new();
        public readonly ChunkList<StreamRec> Streams = new();
        public readonly ChunkList<ExtRec> Exts = new();
        public IdCounts DstreamRefs = new();
        /// <summary>Veri akışı kimliği → onu gösteren inode sayısı.</summary>
        public IdCounts Owners = new();

        public string DrecName(int k)
        {
            ref var d = ref Drecs[k];
            return Bin.Utf8NameZ(Names.Get(d.NameAt, d.NameLength));
        }

        /// <summary>Inode'un adı, <see cref="Inode.Parse"/>'ın çözdüğü gibi (adı yoksa null).</summary>
        public string? InodeName(int i)
        {
            ref var n = ref Inodes[i];
            return n.HasName ? Bin.Utf8NameZ(Names.Get(n.NameAt, n.NameLength)) : null;
        }

        /// <summary>
        /// Inode'un adı ilk dizin girdisininkiyle aynı mı — eski düzendeki çözülmüş iki string'in sıralı (ordinal) eşitliği.
        /// Baytlar aynıysa çözülmüşleri de aynıdır (aynı işlev); değilse çözülüp karşılaştırılır (geçersiz UTF-8 kaçışı iki
        /// farklı bayt dizisini aynı string'e götürebilir).
        /// </summary>
        public bool InodeNameEqualsDrec(int i, int k)
        {
            ref var n = ref Inodes[i];
            ref var d = ref Drecs[k];
            var a = Names.Get(n.NameAt, n.NameLength);
            var b = Names.Get(d.NameAt, d.NameLength);
            return a.SequenceEqual(b) || string.Equals(Bin.Utf8NameZ(a), Bin.Utf8NameZ(b), StringComparison.Ordinal);
        }

        public void AddExtent(ulong streamId, ExtRec x)
        {
            int s = StreamIds.GetOrAdd(streamId, out bool added);
            if (added) Streams.Add(new StreamRec { Start = Exts.Count });
            ref var st = ref Streams[s];
            if (st.More is null && st.Start + st.Count == Exts.Count)
            {
                Exts.Add(x);
                st.Count++;
            }
            else (st.More ??= []).Add(x);
        }

        public int ExtentCount(int s) => Streams[s].Count + (Streams[s].More?.Count ?? 0);

        public ExtRec ExtentAt(int s, int j)
        {
            ref var st = ref Streams[s];
            return j < st.Count ? Exts[st.Start + j] : st.More![j - st.Count];
        }

        private void SetExtentAt(int s, int j, ExtRec x)
        {
            ref var st = ref Streams[s];
            if (j < st.Count) Exts[st.Start + j] = x; else st.More![j - st.Count] = x;
        }

        /// <summary>
        /// Akışın extent'lerini mantıksal ofsete göre YERİNDE sıralar — eski düzende <c>List.Sort</c> ile aynı algoritma
        /// (<c>MemoryExtensions.Sort</c> ve <c>List.Sort</c> aynı içe dönük sıralamayı kullanır), eşit ofsetler de aynı sırada kalır.
        /// Zaten kesin artan sıradaysa sıralamanın sonucu girdinin kendisidir.
        /// </summary>
        public void SortStream(int s)
        {
            int n = ExtentCount(s);
            bool strict = true;
            for (int j = 1; j < n && strict; j++) strict = ExtentAt(s, j - 1).Logical < ExtentAt(s, j).Logical;
            if (strict) return;
            var tmp = new ExtRec[n];
            for (int j = 0; j < n; j++) tmp[j] = ExtentAt(s, j);
            tmp.AsSpan().Sort((a, b) => a.Logical.CompareTo(b.Logical));
            for (int j = 0; j < n; j++) SetExtentAt(s, j, tmp[j]);
        }

        /// <summary>Inode ve ad tabloları artık gerekmiyor (fiziksel extent karşılaştırmasından önce bırakılır).</summary>
        public void ReleaseInodes()
        {
            InodeIds = null!;
            Inodes = null!;
            Drecs = null!;
            DrecSiblings = null!;
            Names = null!;
        }

        /// <summary>Başvuru ve sahip sayıları artık gerekmiyor.</summary>
        public void ReleaseCounts()
        {
            DstreamRefs = null!;
            Owners = null!;
        }
    }
}
