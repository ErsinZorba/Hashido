using System.Globalization;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;

namespace Apfs.Windows.Tray;

/// <summary>Disk listesinin ekranı: disk listesi ya da boş ekranlardan biri.</summary>
/// <remarks><see cref="WinFspMissing"/> (1.9.5): hizmet kapalı ve nedeni WinFsp'nin yüklenememesi.</remarks>
public enum ListScreen { Disks, ServiceDown, Connecting, NoDisk, WinFspMissing }

/// <summary>Birim satırının durum işareti (橋戸 kapısı).</summary>
public enum VolumeGlyph { Open, Writable, Locked, Problem }

/// <summary>Birim satırının tek düğmesi.</summary>
public enum VolumeAction { Open, Unlock, Details }

/// <summary>Metnin rengi ROLDEN: soluk mürekkep, yazılabilir işareti, sorun.</summary>
public enum TextRole { Soft, Writable, Alert }

/// <summary>
/// Hizmet kapalıyken başlatma düğmesinin durumu (1.9.6). <see cref="Startable"/>: hizmet kurulu, devre dışı değil, kurulum
/// sürmüyor; <see cref="Failed"/>: başlatıldı ama 15 sn içinde kanal gelmedi.
/// </summary>
public enum ServiceStart { None, Startable, Starting, Failed }

/// <summary>Boş ekranın tek eylemi (1.9.6).</summary>
public enum ListActionKind { StartService, OpenLog }

/// <param name="Context">Erişilebilirlik adının bağlamı (<c>A11y.ForItem</c>).</param>
public sealed record ListActionModel(ListActionKind Kind, string Text, string BusyText, bool Busy, string Context);

/// <summary>Listenin bütünü. Boş ekranda <see cref="Heading"/>/<see cref="Body"/> dolu, <see cref="Disks"/> boş ya da (1.9.8) yalnız açık disk görüntüleri.</summary>
/// <param name="Dashed">Boş ekranın büyük işareti kesik çizgili (hizmet kapalı); öbürlerinde soluk düz işaret.</param>
/// <param name="Action">Boş ekranın eylemi (hizmeti başlat / günlüğü aç); yoksa null.</param>
public sealed record ListModel(ListScreen Screen, string Heading, string Body, bool Dashed, IReadOnlyList<DiskModel> Disks,
    ListActionModel? Action = null);

/// <summary>Bir diskin kaydı: başlık + "Güvenle çıkar", bölümler, alttaki göstergeler.</summary>
/// <param name="Placeholder">Görünen birimi yoksa tek satır ("Disk denetleniyor…" / "Birim yok"); varsa null.</param>
/// <param name="MultiPartition">Birden çok APFS bölümü: her bölümün ret nedeni ve yazma düğmesi o bölümün SON biriminin altında;
/// tek bölümde neden birimlerin altında, düğme altta sağda.</param>
/// <param name="RecoverText">Hiçbir birimi açılamayan diskte "Dosyaları kurtar…" (1.9.8); yoksa null.</param>
/// <param name="Checking">Birimleri listeden düşmüş, yazma durumu değişen bölüm var: altta TEK meşgul "Denetleniyor…".</param>
public sealed record DiskModel(DiskStatus Disk, string Title, string EjectText, string EjectBusyText, bool Ejecting, string? Placeholder,
    bool MultiPartition, IReadOnlyList<PartitionModel> Partitions, bool Checking, string CheckingText, string? RecoverText = null);

/// <summary>Bir APFS bölümü (birimleri hizmetin sırasıyla).</summary>
/// <param name="RefusedText">Yazma kapısı bölümü reddettiyse "Yazmaya açılamadı: …"; yoksa null.</param>
/// <param name="Toggle">"Yazmaya izin ver" / "Salt okunura dön"; bölümde bağlı birim yoksa ve HFS+ bölümünde (1.9.7, yalnız okunur) null.</param>
/// <param name="Names">Çok bölümlü diskte düğmenin hangi birimlere ait olduğu (1.9.6): bölümde yazılacak (bağlı) birimlerin adları,
/// virgülle — kilitli birim düğmeyle yazmaya açılmaz, sayılmaz; düğmenin erişilebilirlik adı. Tek bölümde ve düğmesiz bölümde null.</param>
/// <param name="ShowNames">Adlar düğmenin üstünde satır olarak da gösterilir: grupta en az iki görünen birim var (tek birimli grupta ad
/// hemen üstteki satırda zaten yazıyor).</param>
public sealed record PartitionModel(int Container, IReadOnlyList<VolumeModel> Volumes, string? RefusedText, WriteToggleModel? Toggle,
    string? Names = null, bool ShowNames = false);

/// <summary>Birim satırı: işaret, ad + harf, durum, tek düğme.</summary>
/// <param name="Drive">Bağlı birimin harfi (doluluk çubuğu da buna göre); değilse null.</param>
/// <param name="Dotted">Üstünde ayırıcı çizgi (diskin ilk satırı hariç).</param>
/// <param name="SnapshotText">"24 yedek" / "3 anlık görüntü" (1.9.8): durumun yanında, klasörünü açan bağlantı; yoksa null.</param>
public sealed record VolumeModel(VolumeStatus Volume, VolumeGlyph Glyph, string? Drive, string StatusText, TextRole StatusRole,
    VolumeAction Action, string ActionText, bool ActionEnabled, bool Dotted, string? SnapshotText = null);

/// <summary>Bölümün yazma düğmesi.</summary>
/// <param name="Enable">Basınca yazmaya açar (true) ya da salt okunura döner (false).</param>
/// <param name="Caution">"Yazmaya izin ver" dikkatli eylem tonunda; "Salt okunura dön" nötr.</param>
/// <param name="Label">Onay penceresindeki ad: disk · "A", "B" (bölümde yazılacak bağlı birimler; 1.9.6: tek birimde de).</param>
/// <param name="Locked">"Yazmaya izin ver"de bölümün kilidi açılabilir şifreli birimleri (1.9.6): onay önce kilidini açmayı önerir.
/// Yoksa (ve "Salt okunura dön"de) null — boş liste değil: kayıt eşitliği listeye başvuruyla bakar.</param>
public sealed record WriteToggleModel(int Container, bool Enable, string Text, string BusyText, bool Caution, bool Busy, bool Enabled, string Label,
    IReadOnlyList<VolumeStatus>? Locked = null);

/// <summary>
/// Disk listesinin sunum mantığı (winuiPlan P1; 1.7.0'a kadar <c>DiskListView</c>'in içindeydi): durum → işaret, metin, düğme,
/// bölüm grupları, yazma düğmesi ve ret nedeni. Saf: aynı girdi aynı modeli verir; ana pencere ve panel aynı modeli çizer
/// (yalnız alan metni <see cref="SpaceText"/>'te sıkışık/geniş ayrılır).
/// </summary>
public static class DiskViewModel
{
    public static ListModel From(AppController app) =>
        Build(app.Status, app.ServiceDown, app.Ejecting, app.Switching, app.WinFspMissing, app.ServiceStart, app.Chaining, app.Images);

    /// <param name="ejecting">Çıkarılmakta olan diskler.</param>
    /// <param name="switching">Yazma durumu değişen bölümler ("disk#bölüm").</param>
    /// <param name="winFspMissing">Hizmet kapalıyken nedeni WinFsp (1.9.5): genel "hizmet çalışmıyor" yerine ne yapılacağı söylenir.</param>
    /// <param name="start">Hizmet kapalıyken başlatma düğmesi (1.9.6); WinFsp eksik ekranı değişmez.</param>
    /// <param name="chaining">Kilidi açılıp yazmaya açılmakta olan bölümler ("disk#bölüm", 1.9.6): düğmeleri pasif.</param>
    public static ListModel Build(StatusResponse? status, bool serviceDown, IReadOnlySet<string> ejecting, IReadOnlySet<string> switching,
        bool winFspMissing = false, ServiceStart start = ServiceStart.None, IReadOnlySet<string>? chaining = null,
        IReadOnlyList<ImageStatus>? images = null)
    {
        // Görüntüler hizmetten bağımsız: hizmet kapalıyken iletinin altında, takılı disk yokken "disk yok" ekranının yerine
        var opened = (images ?? []).Select(i => Image(i, ejecting)).ToList();
        if (serviceDown && winFspMissing)
            return new(ListScreen.WinFspMissing, WinText.U("List.WinFspMissingHeading"),
                WinText.U("List.WinFspMissingBody", Branding.ProductName), true, opened);
        if (serviceDown)
            return new(ListScreen.ServiceDown, WinText.U("List.ServiceDownHeading"), WinText.U("List.ServiceDownBody"), true, opened, StartAction(start));
        if (status is null) return new(ListScreen.Connecting, WinText.U("List.Connecting"), "", false, opened);
        if (status.Disks.Count + opened.Count == 0)
            return new(ListScreen.NoDisk, WinText.U("List.NoDiskHeading"), WinText.U("List.NoDiskBody"), false, []);
        return new(ListScreen.Disks, "", "", false, [.. status.Disks.Select(d => Disk(d, ejecting, switching, chaining)), .. opened]);
    }

    /// <summary>Hizmet kapalı ekranının düğmesi: başlatılabilir → "Hizmeti başlat" (başlarken meşgul); başlatılamadı → "Günlüğü aç".</summary>
    private static ListActionModel? StartAction(ServiceStart start)
    {
        string context = WinText.U("List.ServiceDownHeading");
        return start switch
        {
            ServiceStart.Startable or ServiceStart.Starting => new(ListActionKind.StartService, WinText.U("Action.StartService"),
                WinText.U("Action.StartingService"), start == ServiceStart.Starting, context),
            ServiceStart.Failed => new(ListActionKind.OpenLog, WinText.U("Action.OpenLog"), WinText.U("Action.OpenLog"), false, context),
            _ => null,
        };
    }

    /// <summary>Disk görüntüsü (1.9.8): disk gibi, ama "Çıkar" der ve yazma düğmesi yok; açılırken ve içeriği değişirken birimlerin yerinde tek satır.</summary>
    private static DiskModel Image(ImageStatus image, IReadOnlySet<string> ejecting)
    {
        var m = Disk(image.Disk, ejecting, new HashSet<string>(), null);
        return m with
        {
            EjectText = WinText.U("Action.Eject"),
            Partitions = [.. m.Partitions.Select(p => p with { Toggle = null, Names = null, ShowNames = false })],
            Placeholder = image.Opening ? WinText.U("Image.Opening") : image.Refreshing ? WinText.U("Image.Refreshing") : m.Placeholder,
            RecoverText = null,
        };
    }

    private static DiskModel Disk(DiskStatus d, IReadOnlySet<string> ejecting, IReadOnlySet<string> switching, IReadOnlySet<string>? chaining)
    {
        bool ejectingDisk = ejecting.Contains(d.Id);
        bool switchingDisk = AppController.SwitchingDisk(switching, d.Id);
        var visible = d.Volumes.Where(v => v.State != VolumeStatus.Hidden).ToList();
        // Yazma durumu değişirken bölümün birimleri kısa süre listede olmaz (denetlenip yeniden bağlanır)
        // Hiç birimi yoksa bölümün kendisi açılamamıştır (1.9.8; önceden "yalnızca macOS iç birimleri" diyordu)
        string? placeholder = visible.Count > 0 ? null : switchingDisk ? WinText.U("Card.Checking") : d.Volumes.Count == 0 ? WinText.U("Card.Failed") : WinText.U("Card.NoVolumes");
        // Yazma bölüm başınadır: birimler bölüm sırasıyla gruplanır (bölüm içinde hizmetin sırası)
        var groups = visible.GroupBy(v => v.Container).OrderBy(g => g.Key).ToList();
        bool multi = groups.Count > 1;
        bool first = true;
        var partitions = new List<PartitionModel>();
        foreach (var g in groups)
        {
            var volumes = new List<VolumeModel>();
            foreach (var v in g)
            {
                volumes.Add(Volume(v, ejectingDisk, switchingDisk, dotted: !first));
                first = false;
            }
            var toggle = Toggle(d, g, ejectingDisk, switching, chaining);
            // Çok bölümde düğmenin hangi birimlere ait olduğu: yalnız düğmenin yazmaya açacağı (bağlı) birimler; satır olarak yalnız grupta
            // en az iki görünen birim varken
            string? names = multi && toggle is not null ? string.Join(", ", g.Where(v => v.State == VolumeStatus.Mounted).Select(v => v.Name)) : null;
            partitions.Add(new PartitionModel(g.Key, volumes, RefusedText(d, g, multi), toggle, names, names is not null && g.Count() >= 2));
        }
        // Denetlenen bölümün birimleri o sırada listede olmaz: düğmesi meşgul olarak dursun (aynı anda birden çoğu için de tek gösterge)
        bool checking = AppController.SwitchingContainersOf(switching, d.Id).Any(c => groups.All(g => g.Key != c));
        return new DiskModel(d, d.Description, WinText.U("Action.SafelyEject"), WinText.U("Action.Ejecting"), ejectingDisk, placeholder,
            multi, partitions, checking, WinText.U("Action.Checking"), d.Volumes.Count == 0 && !switchingDisk ? WinText.U("Action.RecoverFiles") : null);
    }

    private static VolumeModel Volume(VolumeStatus v, bool ejectingDisk, bool switchingDisk, bool dotted) => v.State switch
    {
        // "Aç" o disk çıkarılırken ya da (herhangi bir bölümünün) yazma durumu değişirken pasif; öbür düğmeler tıklanabilir
        VolumeStatus.Mounted => new(v, v.Writable ? VolumeGlyph.Writable : VolumeGlyph.Open, v.MountPoint,
            Capitalize(v.Writable ? WinText.U("Card.Writable") : WinText.U("Card.ReadOnly")) + (v.Format == VolumeStatus.HfsPlus ? " · HFS+" : ""), v.Writable ? TextRole.Writable : TextRole.Soft,
            VolumeAction.Open, WinText.U("Action.Open"), !ejectingDisk && !switchingDisk, dotted, SnapshotText(v)),
        VolumeStatus.NeedsPassword => new(v, VolumeGlyph.Locked, null, WinText.U("Card.NeedsPassword"), TextRole.Soft,
            VolumeAction.Unlock, WinText.U("Action.Unlock"), true, dotted),
        // 1.9.4: Mac'in çipiyle şifrelenmiş birim: kilit işareti, sorun rengi değil; parola sorulmaz, Ayrıntı nedeni anlatır
        VolumeStatus.HardwareEncrypted => new(v, VolumeGlyph.Locked, null, WinText.U("Card.HardwareEncrypted"), TextRole.Soft,
            VolumeAction.Details, WinText.U("Action.Details"), true, dotted),
        _ => new(v, VolumeGlyph.Problem, null, WinText.U("Card.Failed"), TextRole.Alert, VolumeAction.Details, WinText.U("Action.Details"), true, dotted),
    };

    /// <summary>Birimin anlık görüntü sayısı: Time Machine klasöründeyse yedek, değilse anlık görüntü; klasörsüz ya da eski hizmette null.</summary>
    private static string? SnapshotText(VolumeStatus v)
    {
        if (v.Snapshots <= 0 || v.SnapshotFolder is not { Length: > 0 } folder) return null;
        bool backups = folder.StartsWith(VolumeStatus.TimeMachineFolder, StringComparison.Ordinal);
        if (v.Snapshots == 1) return backups ? WinText.U("Card.OneBackup") : WinText.U("Card.OneSnapshot");
        return backups ? WinText.U("Card.Backups", v.Snapshots) : WinText.U("Card.Snapshots", v.Snapshots);
    }

    /// <summary>Bölümün "Yazmaya izin ver" / "Salt okunura dön" düğmesi; bağlı (açılabilmiş) birimi yoksa ya da bölüm APFS değilse null.</summary>
    private static WriteToggleModel? Toggle(DiskStatus d, IGrouping<int, VolumeStatus> g, bool ejectingDisk, IReadOnlySet<string> switching,
        IReadOnlySet<string>? chaining)
    {
        if (g.Any(v => v.Format is not null) || !g.Any(v => v.State == VolumeStatus.Mounted)) return null;
        bool writable = g.Any(v => v.Writable);
        // Onayda bölümde yazılacak (bağlı) birimler sayılır: kilitli birim dokunulmadan kalır (1.7.0). 1.9.6: tek birimde de —
        // başlık aygıtın adını taşıyabilir, onay hangi birimin yazılacağını her zaman söyler
        var names = g.Where(v => v.State == VolumeStatus.Mounted).Select(v => $"\"{v.Name}\"").ToList();
        string label = $"{d.Description} · {string.Join(", ", names)}";
        // 1.9.6: "Yazmaya izin ver"de kilidi açılabilecek komşular (çipli şifreli açılamaz, girmez); yazma açıkken kilit açılamaz
        var locked = writable ? [] : g.Where(v => v.State == VolumeStatus.NeedsPassword).ToList();
        string key = $"{d.Id}#{g.Key}";
        return new WriteToggleModel(g.Key, !writable,
            writable ? WinText.U("Action.BackToReadOnly") : WinText.U("Action.AllowWriting"),
            writable ? WinText.U("Action.Saving") : WinText.U("Action.Checking"),
            Caution: !writable, // 1.6.0: "Yazmaya izin ver" dikkatli eylem; "Salt okunura dön" nötr
            Busy: switching.Contains(key), Enabled: !ejectingDisk && chaining?.Contains(key) != true, label, locked.Count > 0 ? locked : null);
    }

    /// <summary>Yazma kapısı bu bölümü reddettiyse nedeni (sade Türkçe); yoksa null.</summary>
    private static string? RefusedText(DiskStatus d, IGrouping<int, VolumeStatus> g, bool multi)
    {
        if (g.Any(v => v.Writable)) return null;
        // Eski hizmet bölüm başına neden göndermez: tek bölümlüde disk düzeyindeki neden
        string? reason = g.Select(v => v.WriteBlockReason).FirstOrDefault(r => r is { Length: > 0 }) ?? (multi ? null : d.WriteBlockReason);
        return reason is { Length: > 0 } ? WinText.U("Card.WriteRefused", reason) : null;
    }

    /// <summary>"salt okunur" → "Salt okunur" (satırın başında; arayüz dilinin büyük harf kuralıyla).</summary>
    public static string Capitalize(string s) =>
        s.Length == 0 ? s : CultureInfo.CurrentUICulture.TextInfo.ToUpper(s[0]) + s[1..];

    /// <summary>Bağlı birimin alan yazısı: ana pencerede "465 GB içinde 153 GB boş", panelde (sıkışık) "153 GB boş".</summary>
    public static string SpaceText(DriveSpace s, bool compact)
    {
        string free = SizeText.Format(s.Free);
        return compact ? WinText.U("Card.Free", free) : WinText.U("Card.Space", SizeText.Format(s.Total), free);
    }

    /// <summary>Alan yazısının ve çubuğun rolü: boş alan %10'dan azsa sorun rengi.</summary>
    public static TextRole SpaceRole(DriveSpace s) => s.Low ? TextRole.Alert : TextRole.Soft;
}
