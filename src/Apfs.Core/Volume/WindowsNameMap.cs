using System.Globalization;
using Apfs.Util;

namespace Apfs.Volume;

/// <summary>
/// 1.8.2: bir klasörün Windows'ta görünen adları benzersiz ve geri çevrilebilir. SFM eşlemesi (<see cref="WindowsNames"/>)
/// macOS'ta geçerli olup Windows'ta yasak karakterleri U+F001–U+F029'a eşler. Adında bu aralıktan karakter TAŞIYAN Mac adı
/// ("tuhaf" ad; ör. bir SMB kopyasından kalma <c>ab</c>) eşlemeden geri dönmez: aynı klasörde <c>a:b</c> varsa ikisi aynı
/// Windows adına düşüyor, ikincisine ulaşılamıyordu (tek başına da aranınca bulunamıyordu).
/// <para>
/// Kural: Windows adı önce bugünkü gibi aranır (eşlemeden geri çevrilmiş ad, birimin ad kurallarıyla; tuhaf bir girdi bu yolla
/// asla bulunmaz); bulunamazsa klasörün haritasına bakılır. Tuhaf girdi kendi Windows adıyla görünür — o adın bugünkü araması bir
/// şey bulmuyorsa ve ad başka bir tuhaf girdiye verilmediyse (sıra: Mac adının sıralı karşılaştırması) —; yoksa adın
/// uzantısından önce <c>~2</c> eklenmiş adla (gerekirse artan: klasördeki bir adla ya da verilmiş bir adla çakışmayan ilk sayı).
/// Böylece her girdi görünür (kopyada sessiz eksik dosya yok) ve gösterilen ad doğru girdiye gider. Haritadan bulunan girdiye
/// yazılabilir sürücüde dokunulmaz (adla yapılan işlemler eşlemeden geri çevrilmiş adı hedefler).
/// </para>
/// <para>
/// 1.9.1: geçersiz UTF-8 baytlarının kaçış aralığı (U+F680–U+F6FF, <see cref="Bin.Utf8NameZ"/>) da tuhaf: aynı aralıktan
/// karakter taşıyan geçerli bir Mac adı geçersiz baytlı bir adla AYNI dizgeye düşebilir (ikiz). Bu aralık eşlemeden değişmediği için
/// adın kendisi bugünkü aramayla da bulunur; tuhaf girdiyi bulan arama yine haritaya bakar (kilitli), ikizlerden biri kendi adıyla,
/// öbürü <c>~2</c> ile görünür. Gösterilen ad girdinin kendisine bağlıdır (ada değil).
/// </para>
/// <para>
/// 1.9.3: Windows'un aygıt saydığı ad (<c>CON</c>, <c>aux.txt</c>, <c>COM1</c>…; <see cref="WindowsNames.DeviceNameLength"/>) da
/// haritadan gösterilir: Windows böyle bir yolu dosya sistemine hiç göndermez (dosya listelenir ama açılamazdı). Aygıt adının
/// ardına <c>_</c> eklenir (<c>CON_</c>, <c>aux_.txt</c>); o ad doluysa tuhaf adlardaki gibi <c>~2</c>. Girdi haritadan bulunduğu
/// için yazılabilir sürücüde kilitlidir; asıl adıyla (uzun yol öneki) bulunmaz.
/// </para>
/// <para>
/// 1.9.4: harf DUYARLI birimde yalnız harf büyüklüğüyle ayrılan adlar (<c>Rapor.txt</c>, <c>rapor.txt</c>; katlanmış anahtar
/// <see cref="ApfsNames.FoldKey"/> aynı) Windows'ta aynı addır: listede ikisi görünüyordu ama NTFS'e kopyada biri öbürünün üzerine
/// yazılıyordu. Ordinal sırada ilki adını korur, ötekiler aynı <c>~2</c> düzeneğiyle (yazılabilirde kilitli; asıl adıyla bulunmaz).
/// "Eşlenmiş" bu yüzden yalnız addan değil klasörden de belirlenir (<see cref="IsMapped(DirectoryIndex, DirEntry)"/>); gösterilen
/// adlar her birimde harf büyüklüğünden bağımsız benzersizdir.
/// </para>
/// Harita klasör dizini başına ilk gerekince bir kez kurulur (yalnız haritalı adlar için; çoğu klasörde boş), yazma oturumu dizini
/// değiştirince yeniden.
/// </summary>
public sealed class WindowsNameMap
{
    /// <summary>Windows'ta bir ad bileşeninin en çok uzunluğu (sürücülerin MaxComponentLength'i).</summary>
    private const int MaxComponentLength = 255;

    private static readonly WindowsNameMap Empty = new(new Dictionary<string, DirEntry>(), new Dictionary<DirEntry, string>(), 0, null);

    private readonly Dictionary<string, DirEntry> _byWindows; // gösterilen ad (katlanmış anahtarla) → haritadaki girdi
    private readonly Dictionary<DirEntry, string> _display;   // haritadaki girdi → gösterilen ad (kaçış ikizleri aynı ada sahip olabilir)

    private WindowsNameMap(Dictionary<string, DirEntry> byWindows, Dictionary<DirEntry, string> display, int suffixed, string? firstSuffixed)
    {
        _byWindows = byWindows;
        _display = display;
        SuffixedCount = suffixed;
        FirstSuffixed = firstSuffixed;
    }

    /// <summary>
    /// Harita boş değil mi: klasörde tuhaf ad ya da (duyarlı birimde) harf büyüklüğü ikizi var. Boş harita sıradan ad silinince boş
    /// kalır; sıradan ad eklenince de — duyarlı birimde ikiz doğurmadıkça (<see cref="DirectoryIndex.SessionAdd"/>).
    /// </summary>
    internal bool HasOdd => !ReferenceEquals(this, Empty);

    /// <summary>Ek alarak gösterilen girdi sayısı (günlük için).</summary>
    public int SuffixedCount { get; }

    /// <summary>Ek alarak gösterilen ilk girdinin gösterilen adı (günlük için).</summary>
    public string? FirstSuffixed { get; }

    /// <summary>
    /// Adında SFM aralığından (U+F001–U+F029; böyle bir ad eşlemeden geri dönmez) ya da geçersiz UTF-8 kaçış aralığından
    /// (U+F680–U+F6FF; ikiz olabilir) karakter var mı.
    /// </summary>
    public static bool IsOdd(string apfsName)
    {
        foreach (char c in apfsName)
            if (c is >= (char)0xF001 and <= (char)0xF029 or >= Bin.NameEscapeFirst and <= Bin.NameEscapeLast) return true;
        return false;
    }

    /// <summary>
    /// Girdi haritadan mı gösterilir: tuhaf ad (<see cref="IsOdd"/>), Windows adı aygıt adı sayılan ad ya da (1.9.6) Windows'un
    /// bileşen sınırından (255 UTF-16 birimi) uzun Mac adı — Windows listede böyle adı kesiyordu (ölçüldü: 200 emojilik ad yarım vekil
    /// karakterle 255 birime kesildi, açılamadı); ek düzeneği onu sınıra sığan "~2"li adla gösterir. Böyle girdi bugünkü aramayla bulunsa
    /// da "bulundu" sayılmaz (yazılabilir sürücüde kilitli).
    /// </summary>
    public static bool IsMapped(string apfsName) =>
        IsOdd(apfsName) || apfsName.Length > MaxComponentLength || WindowsNames.IsReserved(WindowsNames.ToWindows(apfsName));

    /// <summary>
    /// Girdi bu klasörde haritadan mı gösterilir: adından (<see cref="IsMapped(string)"/>) ya da duyarlı birimde harf büyüklüğü
    /// ikizi olarak (1.9.4; ilki değil). Duyarlı klasörde haritayı kurar.
    /// </summary>
    public static bool IsMapped(DirectoryIndex dir, DirEntry e) =>
        IsMapped(e.Name) || (!dir.CaseInsensitive && Of(dir)._display.ContainsKey(e));

    /// <summary>Klasörün haritası (ilk çağrıda kurulur; aynı anda iki kez kurulması zararsızdır).</summary>
    public static WindowsNameMap Of(DirectoryIndex dir) => dir.WindowsMap ??= Build(dir);

    /// <summary>
    /// Windows adının girdisi; <paramref name="canonical"/> = bugünkü yolla bulundu (Mac adı eşlemeden geri çevrilmiş ad: adla yapılan
    /// işlemler bu girdiyi hedefler). false: haritadan (tuhaf ad; yazılabilir sürücüde dokunulmaz) ya da (1.9.6) Mac'in 255
    /// bayttan uzun adla yazdığı girdi (<see cref="ApfsNames.IsLongerThanWritable"/>): asıl adıyla görünür ve bulunur ama yazılabilir
    /// sürücüde eşlenmiş adlar gibi KİLİTLİ (yazıcı böyle adın anahtarını kurmaz); klasörse altı da.
    /// </summary>
    public static DirEntry? Find(DirectoryIndex dir, string windowsName, out bool canonical)
    {
        if (dir.Find(WindowsNames.FromWindows(windowsName)) is { } e && !IsMapped(dir, e))
        {
            canonical = !ApfsNames.IsLongerThanWritable(e.Name);
            return e;
        }
        canonical = false;
        return Of(dir)._byWindows.TryGetValue(windowsName, out var odd) ? odd : null;
    }

    /// <summary>Girdinin Windows'ta gösterilen adı.</summary>
    public static string Display(DirectoryIndex dir, DirEntry e) =>
        (IsMapped(e.Name) || !dir.CaseInsensitive) && Of(dir)._display.TryGetValue(e, out var shown) ? shown : WindowsNames.ToWindows(e.Name);

    private static WindowsNameMap Build(DirectoryIndex dir)
    {
        List<DirEntry>? odd = null;
        foreach (var e in dir.Entries)
            if (IsMapped(e.Name)) (odd ??= []).Add(e);
        // 1.9.4: duyarlı birimde yalnız harf büyüklüğüyle ayrılan sıradan adlar: grubun Ordinal sırada ilki adını korur, ötekiler "~k"
        HashSet<DirEntry>? twins = null;
        if (!dir.CaseInsensitive)
            foreach (var group in dir.FoldGroups())
            {
                DirEntry? first = null;
                foreach (var e in group)
                    if (!IsMapped(e.Name) && (first is null || string.CompareOrdinal(e.Name, first.Name) < 0)) first = e;
                foreach (var e in group)
                    if (!IsMapped(e.Name) && !ReferenceEquals(e, first)) (twins ??= new(ReferenceEqualityComparer.Instance)).Add(e);
            }
        if (odd is null && twins is null) return Empty;
        odd ??= [];
        odd.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        // Gösterilen adlar her birimde katlanmış anahtarla karşılaştırılır (1.9.4: Windows harf büyüklüğüne duyarsız; 1.9.3'e dek
        // duyarlı birimde bayt bayt — "Ab~2" ile "ab~2" ikisi de verilebiliyordu)
        IEqualityComparer<string> cmp = FoldComparer.Instance;
        var byWindows = new Dictionary<string, DirEntry>(cmp);
        var display = new Dictionary<DirEntry, string>();
        var shadowed = new List<(DirEntry Entry, string Windows)>();
        foreach (var e in odd)
        {
            string w = WindowsNames.Unreserve(WindowsNames.ToWindows(e.Name)); // aygıt adı "_" ile; öbürleri olduğu gibi
            // Adın bugünkü araması başka bir girdi bulmuyorsa (kaçış aralıklı ad kendini bulur; ikizinden yalnız dizindeki ilki) ve
            // duyarlı birimde adını koruyan bir sıradan girdi aynı ada harf büyüklüğü dışında düşmüyorsa
            var same = dir.Find(WindowsNames.FromWindows(w));
            if (w.Length <= MaxComponentLength && (same is null || ReferenceEquals(same, e)) && !HeldByKeptEntry(dir, w, e, twins)
                && byWindows.TryAdd(w, e)) display[e] = w;
            else shadowed.Add((e, w));
        }
        if (twins is not null)
        {
            foreach (var e in twins) shadowed.Add((e, WindowsNames.ToWindows(e.Name)));
            shadowed.Sort((a, b) => string.CompareOrdinal(a.Entry.Name, b.Entry.Name));
        }
        var next = new Dictionary<string, int>(cmp);
        foreach (var (e, w) in shadowed)
        {
            int k = next.TryGetValue(w, out int n) ? n : 2;
            string candidate;
            do candidate = WithSuffix(w, k++);
            while (byWindows.ContainsKey(candidate) || Taken(dir, WindowsNames.FromWindows(candidate)));
            next[w] = k;
            byWindows[candidate] = e;
            display[e] = candidate;
        }
        return new WindowsNameMap(byWindows, display, shadowed.Count, shadowed.Count > 0 ? display[shadowed[0].Entry] : null);
    }

    /// <summary>
    /// Duyarlı birimde: <paramref name="windowsName"/>'e harf büyüklüğü dışında düşen, adını koruyan (haritada olmayan) başka bir girdi
    /// var mı. Harf duyarsız birimde <see cref="DirectoryIndex.Find"/> bunu zaten bulur.
    /// </summary>
    private static bool HeldByKeptEntry(DirectoryIndex dir, string windowsName, DirEntry self, HashSet<DirEntry>? twins)
    {
        if (dir.CaseInsensitive) return false;
        foreach (var x in dir.FoldCandidates(WindowsNames.FromWindows(windowsName)))
            if (!ReferenceEquals(x, self) && !IsMapped(x.Name) && twins?.Contains(x) != true) return true;
        return false;
    }

    /// <summary>Ek adayı klasördeki bir girdinin adına düşüyor mu (duyarlı birimde harf büyüklüğü dışında da).</summary>
    private static bool Taken(DirectoryIndex dir, string apfsName) =>
        dir.CaseInsensitive ? dir.Find(apfsName) is not null : dir.FoldCandidates(apfsName).Count > 0;

    /// <summary>
    /// Windows adlarının karşılaştırması (1.9.4'ten beri her birimde; önce yalnız harf duyarsız birimde): katlanmış anahtar (<see cref="ApfsNames.FoldKey"/>;
    /// NFD + tam Unicode katlaması). OrdinalIgnoreCase değil (mimari kuralı): uzunluk değiştiren katlamaları ("İ" → "i̇", "ß" → "ss")
    /// ve Kelvin işaretini birimin aynı saydığı biçimle eşleştirmiyordu (1.9.1).
    /// </summary>
    private sealed class FoldComparer : IEqualityComparer<string>
    {
        public static readonly FoldComparer Instance = new();

        public bool Equals(string? a, string? b) =>
            a is null ? b is null : b is not null && string.Equals(ApfsNames.FoldKey(a), ApfsNames.FoldKey(b), StringComparison.Ordinal);

        public int GetHashCode(string s) => string.GetHashCode(ApfsNames.FoldKey(s), StringComparison.Ordinal);
    }

    /// <summary>
    /// <paramref name="windowsName"/>'e uzantısından önce <c>~k</c> ekler (uzantı: baştaki nokta sayılmadan son noktadan sonrası);
    /// sonuç 255 karakteri aşarsa adın gövdesi kısaltılır (vekil çifti bölünmez).
    /// </summary>
    internal static string WithSuffix(string windowsName, int k)
    {
        string suffix = "~" + k.ToString(CultureInfo.InvariantCulture);
        int dot = windowsName.LastIndexOf('.');
        bool hasExt = dot > 0 && dot < windowsName.Length - 1;
        string stem = hasExt ? windowsName[..dot] : windowsName, ext = hasExt ? windowsName[dot..] : "";
        if (ext.Length + suffix.Length >= MaxComponentLength) { stem = windowsName; ext = ""; }
        int room = MaxComponentLength - ext.Length - suffix.Length;
        if (stem.Length > room)
        {
            stem = stem[..room];
            if (char.IsHighSurrogate(stem[^1])) stem = stem[..^1];
        }
        return stem + suffix + ext;
    }
}
