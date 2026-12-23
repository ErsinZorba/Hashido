using System.Globalization;
using System.Text.RegularExpressions;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Mount;

/// <summary>
/// Birimin anlık görüntülerini gösteren sanal kök klasörü (1.9.8, salt okunur sürücü): <c>X:\Time Machine\2026-12-21 10.30\…</c>. Klasör ve
/// tarih klasörleri diskte yoktur; anlık görüntü ancak tarih klasörü açılınca açılır, en çok <see cref="MaxOpen"/>'i bellekte tutulur
/// (açık bir dosyanın birimi bırakılsa da kendi düğümünde yaşar).
/// </summary>
internal sealed partial class SnapshotFolder
{
    /// <summary>Time Machine anlık görüntüsü olan birimde klasörün adı; her dilde aynı (yollar dile göre değişmesin).</summary>
    public const string TimeMachineName = "Time Machine";
    /// <summary>Yalnız başka anlık görüntüler varsa.</summary>
    public const string OtherName = "Snapshots";

    internal const int MaxOpen = 4;

    private readonly ApfsVolume _live;
    private readonly Dictionary<string, Entry> _byName = new(StringComparer.Ordinal); // katlanmış ad → girdi
    private readonly Lock _lock = new();
    private readonly LinkedList<(Entry Entry, View View)> _open = new(); // en son kullanılan başta

    /// <summary>Bir tarih klasörü. <paramref name="Ordinal"/> 1'den başlar (0 canlı birim).</summary>
    public sealed record Entry(string Name, int Ordinal, ApfsSnapshot Snapshot);

    /// <summary>Düğümün okunduğu birim ve sırası; <paramref name="Start"/> anlık görüntüde tarih klasörünün gösterdiği klasör (canlı birimde null).</summary>
    public sealed record View(IFileVolume Volume, int Ordinal, Inode? Start = null);

    private SnapshotFolder(ApfsVolume live, string name, List<Entry> entries)
    {
        _live = live;
        Name = name;
        Entries = entries;
        foreach (var e in entries) _byName[ApfsNames.FoldKey(e.Name)] = e;
        // Mac başlangıç diskinde listelenmez, yalnız yoluyla açılır: sürücünün tamamını kopyalayan kullanıcı verinin katlarını kopyalardı
        IsListed = live.Role == Container.ApfsConstants.RoleBackup;
        Inode = Virtual(FolderId, entries.Max(e => e.Snapshot.CreateTimeNs));
    }

    public string Name { get; }
    public IReadOnlyList<Entry> Entries { get; }
    /// <summary>Kök listesinde görünür mü (yalnız yedek rolündeki birimde); görünmese de yoluyla açılır.</summary>
    public bool IsListed { get; }
    /// <summary>Klasörün sanal inode'u.</summary>
    public Inode Inode { get; }

    // Sanal kimlikler: 1 (kökün üstü) hiçbir dosyanın kimliği değildir; sıra üst bitlerde (IndexNumber)
    private const ulong VirtualId = 1;
    private const ulong FolderId = (0x7FFFUL << 48) | VirtualId;

    /// <summary>Windows'a bildirilen dosya kimliği: aynı dosya iki anlık görüntüde aynı inode kimliğini taşır, sıra üst bitlerde ayırır
    /// (canlı birimde kimliğin kendisi).</summary>
    public static ulong IndexNumber(ulong inodeId, int ordinal) => inodeId ^ ((ulong)ordinal << 48);

    private static Inode Virtual(ulong id, long timeNs) =>
        Inode.VirtualDirectory(id, Inode.RootDirId, timeNs);

    /// <summary>Tarih klasörünün sanal inode'u (anlık görüntü açılmadan listelenir).</summary>
    public static Inode InodeOf(Entry e) => Virtual(IndexNumber(VirtualId, e.Ordinal), e.Snapshot.CreateTimeNs);

    /// <summary>Birimin klasörü; anlık görüntüsü yoksa (ya da birim APFS değilse) null. Kök okunamazsa null: sürücü yine bağlanır.</summary>
    public static SnapshotFolder? Create(IFileVolume volume)
    {
        if (volume is not ApfsVolume { Snapshots.Count: > 0 } live) return null;
        try
        {
            var root = live.GetDirectory(Inode.RootDirId);
            var taken = root.Entries.Select(e => ApfsNames.FoldKey(WindowsNameMap.Display(root, e))).ToHashSet(StringComparer.Ordinal);
            string wanted = live.Snapshots.Any(s => s.IsTimeMachine) ? TimeMachineName : OtherName, name = wanted;
            for (int k = 2; taken.Contains(ApfsNames.FoldKey(name)); k++) name = $"{wanted} ({k})";
            return new SnapshotFolder(live, name, NameAll(live.Snapshots));
        }
        catch (ApfsException) { return null; }
    }

    [GeneratedRegex(@"^com\.apple\.TimeMachine\.(\d{4}-\d{2}-\d{2}-\d{6})\.")]
    private static partial Regex TimeMachineDate();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}-\d{6}\.backup$")]
    private static partial Regex BackupDirectory();

    /// <summary>
    /// Klasör adları: Time Machine'de adın taşıdığı tarih (Mac'in yerel saati) "2026-12-21 10.30", aynı dakikada birden çoksa hepsi saniyeyle
    /// "10.30.07"; ötekiler kendi adıyla (Windows'a eşlenmiş). Adlar harf büyüklüğü dışında da tektir ("~2").
    /// </summary>
    internal static List<Entry> NameAll(IReadOnlyList<ApfsSnapshot> snapshots)
    {
        var dates = snapshots.Select(DateOf).ToList();
        var minutes = dates.OfType<DateTime>().GroupBy(Minute).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<Entry>(snapshots.Count);
        for (int i = 0; i < snapshots.Count; i++)
        {
            string name = dates[i] is { } d
                ? minutes.Contains(Minute(d)) ? d.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture) : Minute(d)
                : OwnName(snapshots[i]);
            string shown = name;
            for (int k = 2; !used.Add(ApfsNames.FoldKey(shown)); k++) shown = WindowsNameMap.WithSuffix(name, k);
            list.Add(new Entry(shown, i + 1, snapshots[i]));
        }
        return list;
    }

    private static string Minute(DateTime d) => d.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);

    private static DateTime? DateOf(ApfsSnapshot s) =>
        TimeMachineDate().Match(s.Name) is { Success: true } m
        && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string OwnName(ApfsSnapshot s)
    {
        string name = TextClamp.Prefix(WindowsNames.Unreserve(WindowsNames.ToWindows(s.Name)), 255);
        return name is "" or "." or ".." ? $"xid {s.Xid}" : name;
    }

    /// <summary>Yolun ilk bileşeni bu klasör mü (gerçek girdilerdeki kural: harf duyarlı birimde birebir).</summary>
    public bool IsName(string part) => Same(part, Name);

    /// <summary>Tarih klasörü ya da null.</summary>
    public Entry? Find(string part) => _byName.TryGetValue(ApfsNames.FoldKey(part), out var e) && Same(part, e.Name) ? e : null;

    private bool Same(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal) || (_live.IsCaseInsensitive && ApfsNames.FoldKey(a) == ApfsNames.FoldKey(b));

    /// <summary>
    /// Anlık görüntüyü açar (ya da açık olanı verir). Okunamazsa istisna: öbür tarihler etkilenmez. Time Machine anlık görüntüsünün kökünde
    /// tam bir <c>&lt;tarih&gt;.backup</c> klasörü varsa tarih klasörü doğrudan onu gösterir.
    /// </summary>
    public View Open(Entry entry)
    {
        lock (_lock)
        {
            for (var n = _open.First; n is not null; n = n.Next)
                if (n.Value.Entry == entry)
                {
                    _open.Remove(n);
                    _open.AddFirst(n);
                    return n.Value.View;
                }
        }
        var volume = _live.OpenSnapshot(entry.Snapshot);
        var start = volume.Root;
        var backups = volume.ListDirectory(start.Id).Where(e => e.Type == DirEntryType.Directory && BackupDirectory().IsMatch(e.Name)).Take(2).ToList();
        if (backups.Count == 1) start = volume.GetInode(backups[0].FileId);
        var view = new View(volume, entry.Ordinal, start);
        lock (_lock)
        {
            foreach (var x in _open) if (x.Entry == entry) return x.View; // aynı anda iki kez açıldı: ilki kalır
            _open.AddFirst((entry, view));
            if (_open.Count > MaxOpen) _open.RemoveLast(); // atılmaz: şifreleyici canlı biriminki, bellek çöp toplayıcının
        }
        return view;
    }

    /// <summary>Bellekte açık tutulan anlık görüntü sayısı (testler).</summary>
    internal int OpenCount { get { lock (_lock) return _open.Count; } }
}
