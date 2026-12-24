using System.Text.Json;
using System.Text.Json.Nodes;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Windows.Tray;

/// <summary>"Sorunu bildir" penceresinin içeriği (1.9.9).</summary>
/// <param name="Text">Neden cümlesi (yalnız ekranda); yoksa null.</param>
/// <param name="Reports">"Sorunu bildir"e basılırsa gönderilecek olanın AYNISI ("Raporu göster").</param>
public sealed record ProblemPrompt(string Heading, string? Text, IReadOnlyList<JsonObject> Reports);

/// <summary>Sorma kararının kayıttaki girdileri (HKCU); testte sahte.</summary>
public class ProblemMemory
{
    private const int MaxAsked = 30;

    /// <summary>Otomatik raporların seçimi: "Evet"te pencere hiç çıkmaz.</summary>
    public virtual bool? Consent => UserSettings.ReportsConsent;

    /// <summary>Ayarlar'daki kutu.</summary>
    public virtual bool Enabled => UserSettings.ProblemWindow;

    /// <summary>Sorulmuş sorunların imzaları, ";" ile, eskiden yeniye.</summary>
    protected virtual string? Asked
    {
        get => UserSettings.ProblemsAsked;
        set => UserSettings.ProblemsAsked = value;
    }

    /// <summary>Günde bir sınırına giren son pencere.</summary>
    public virtual DateTime? LastAskedUtc
    {
        get => UserSettings.ProblemLastAskedUtc;
        set => UserSettings.ProblemLastAskedUtc = value;
    }

    public bool WasAsked(string signature) => Signatures().Contains(signature, StringComparer.Ordinal);

    public void MarkAsked(IEnumerable<string> signatures) => Asked = string.Join(';', Signatures().Union(signatures, StringComparer.Ordinal).TakeLast(MaxAsked));

    private string[] Signatures() => (Asked ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// Otomatik raporlara izin vermemiş kullanıcıya tek tek sorulan sorunlar (1.9.9): hizmetinkiler ("problems"), tepsinin kendi hataları ve
/// çökmeler. Pencere aynı sorunu sürüm başına bir kez sorar; kendiliğinden açılanların arası en az <see cref="Interval"/> (çökme ve
/// kaydedilemeyen değişiklik hariç). Bildirilen rapor <see cref="ReportRecorder.Approved"/>'a girer, bildirilmeyen silinir. Yalnız arayüz iş
/// parçacığında.
/// </summary>
/// <param name="send">Onaylı kuyruğu hemen göndermeyi dener.</param>
/// <param name="sessionActive">Bu Windows oturumu önde mi: arka plandaki oturumun tepsisi ne sorar ne siler.</param>
/// <param name="serviceReports">Hizmetin rapor klasörü: açılamayan hizmetin çökmesi oradan okunur (yalnız okuma); null = bakılmaz.</param>
public sealed class ProblemDesk(IUiHost ui, ITrayChannel channel, ReportRecorder local, Action send, ProblemMemory? memory = null,
    TimeProvider? time = null, Func<bool>? sessionActive = null, string? serviceReports = null)
{
    /// <summary>Kendiliğinden açılan iki pencere arası en az.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>Hizmet bu kadar yanıtsız kalırsa çökme dosyasına bakılır (olağan yeniden başlaması saniyeler sürer).</summary>
    public static readonly TimeSpan ServiceGone = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ChannelTimeout = TimeSpan.FromSeconds(5);

    private enum Source { Service, Local, ServiceFile }

    private sealed class Item(HeldProblem problem, Source source, DateTimeOffset seen)
    {
        public HeldProblem Problem { get; } = problem;
        public Source Source { get; } = source;
        /// <summary>Beklemenin başı.</summary>
        public DateTimeOffset Seen { get; set; } = seen;
        public string Signature { get; } = ProblemPolicy.Signature(problem.Event);
        /// <summary>Soruldu ya da sorulmayacak.</summary>
        public bool Done { get; set; }
    }

    private readonly ProblemMemory _memory = memory ?? new ProblemMemory();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private List<Item> _items = [];
    private string? _instance;
    private long _fetched;  // hizmetin son istenen listesindeki en büyük kimlik (0: boştu)
    private long _highest;  // bu hizmet çalışmasında görülen en büyük kimlik
    private DateTimeOffset? _downSince;
    private bool _busy, _shown;

    private DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>Tepsi birkaç saniyede bir çağırır: yeni sorunları alır, zamanı gelenleri tek pencerede sorar.</summary>
    /// <param name="idle">Açık kutu ve süren iş yok (<see cref="AppController.Idle"/>); pencereden hemen önce yeniden sorulur.</param>
    /// <returns>Rapor izni şimdi sorulabilir: sorulacak sorun beklemiyor ve bu çalışmada sorun penceresi gösterilmedi (iki soru üst üste gelmesin).</returns>
    public async Task<bool> TickAsync(StatusResponse? status, bool serviceDown, Func<bool> idle)
    {
        if (_busy) return false;
        _busy = true;
        try
        {
            if (sessionActive?.Invoke() == false) return !_shown;
            await RefreshAsync(status, serviceDown, idle);
            if (Due().Count > 0 && idle())
            {
                // Kaynağı hâlâ duruyor mu: bu arada çözülmüş ya da diski çekilmiş olabilir
                if (Due().Any(i => i.Source == Source.Service)) await FetchAsync();
                var due = Due();
                if (due.Count > 0 && idle()) await AskAsync(due);
            }
            return !_shown && _items.All(i => i.Done);
        }
        finally { _busy = false; }
    }

    /// <summary>Bilgisayar uyandı: bekleme baştan başlar (tarama önce yeniden denesin; uykuda geçen saatler sayılmaz).</summary>
    public void Resumed()
    {
        foreach (var i in _items) i.Seen = Now;
    }

    // ---------------- Kullanıcının başlattığı iş ----------------

    /// <summary>İşten hemen önce: sonra oluşan sorun bundan büyük kimlik alır.</summary>
    public long Mark(StatusResponse? status) => Math.Max(_highest, status?.Problem ?? 0);

    /// <summary>
    /// Kullanıcının az önce başlattığı iş (yazmaya açma) hatayla bitti: hata kutusunun YERİNE sorar. Yalnız aynı yerin aynı türden, işten sonra
    /// oluşmuş sorunu; okuma hatası hemen sorulmaz (disk çekilmiş olabilir).
    /// </summary>
    /// <returns>Pencere gösterildi; false: çağıran bugünkü kutusunu göstermeli.</returns>
    public async Task<bool> OfferNowAsync(object? owner, string heading, string? text, string scope, string type, long after)
    {
        if (!Asking) return false;
        await FetchAsync();
        return await OfferAsync(owner, heading, text, i => i.Source == Source.Service && i.Problem.Id > after && i.Problem.Scope == scope
            && ProblemPolicy.Text(i.Problem.Event, "type") == type);
    }

    /// <summary>Kullanıcının açtığı disk görüntüsü açılamadı (<see cref="OfferNowAsync"/> gibi). İzin varsa yalnız raporlanır.</summary>
    /// <param name="code">Hatanın kodu; null: sorun değil (ör. yalnız gizli birimleri var).</param>
    public async Task<bool> OfferImageAsync(object? owner, string heading, string text, string? code)
    {
        if (code is null) return false;
        long after = local.Held.Latest;
        ImageProblem(code, heading, text);
        if (!Asking) return false;
        MergeLocal();
        return await OfferAsync(owner, heading, text, i => i.Source == Source.Local && i.Problem.Id > after && i.Problem.Scope == ImageScope);
    }

    /// <summary>Açık görüntü kendiliğinden kapandı ya da yeniden açılamadı: izin varsa raporlanır, yoksa sonra sorulur.</summary>
    public void ImageProblem(string code, string heading, string? text)
    {
        if (ReportRecorder.WindowsShuttingDown) return; // Windows kapanırken süreçleri kendisi sonlandırır
        local.RecordProblem(() => ReportEvents.Create("mount", "fail", "tray").WithCode(code).WithImage(), ImageScope, text is null ? heading : heading + "\n" + text);
    }

    private const string ImageScope = "image";

    private bool Asking => _memory.Consent != true && _memory.Enabled;

    private async Task<bool> OfferAsync(object? owner, string heading, string? text, Func<Item, bool> match)
    {
        if (_items.LastOrDefault(i => !i.Done && match(i)) is not { } item || ProblemPolicy.IsIoError(item.Problem.Event) || _memory.WasAsked(item.Signature)) return false;
        await ShowAsync(owner, heading, text, [item], unattended: false);
        return true;
    }

    // ---------------- Bekleyenler ----------------

    private async Task RefreshAsync(StatusResponse? status, bool serviceDown, Func<bool> idle)
    {
        if (serviceDown)
        {
            _downSince ??= Now;
            _items.RemoveAll(i => i.Source == Source.Service); // dönünce yeniden istenir
            _fetched = 0;
            if (serviceReports is not null && Now - _downSince >= ServiceGone && _items.All(i => i.Source != Source.ServiceFile)
                && ReportRecorder.ReadCrash(serviceReports, Now) is { } crash)
                _items.Add(new Item(new HeldProblem(0, HeldProblems.CrashScope, null, crash), Source.ServiceFile, Now));
        }
        else if (status is not null)
        {
            _downSince = null;
            _items.RemoveAll(i => i.Source == Source.ServiceFile); // çalışan hizmet onu kendisi verir
            if (status.Instance != _instance) (_instance, _fetched, _highest) = (status.Instance, 0, 0); // kimlikler baştan başladı
            _highest = Math.Max(_highest, status.Problem);
            if (status.Problem != _fetched) await FetchAsync();
        }
        MergeLocal();
        await DropUnaskedAsync(idle);
    }

    /// <summary>Hizmetin listesini alır; <paramref name="processed"/>'e kadarı işlendi (hizmet siler). Ulaşılamazsa hizmetinkiler bu turda sorulmaz.</summary>
    private async Task FetchAsync(long processed = 0)
    {
        List<HeldProblem>? list = null;
        try { list = (await channel.SendAsync<ProblemsResponse>(new Request("problems", ReportAfter: processed), ChannelTimeout))?.Problems; }
        catch (Exception e) when (PipeProtocol.IsChannelFailure(e)) { }
        Merge(Source.Service, list ?? []);
        _fetched = list is null ? 0 : list.Count == 0 ? 0 : list[^1].Id;
        _highest = Math.Max(_highest, _fetched);
    }

    private void MergeLocal() => Merge(Source.Local, local.Held.After(0));

    /// <summary>
    /// Kaynağın güncel listesi: artık olmayan düşer; aynı yerdeki aynı sorun yeni kimlikle gelirse beklemesi baştan başlamaz. Yalnız kimliğe
    /// bakılmaz: yeniden başlayan hizmette aynı kimlik başka bir sorundur.
    /// </summary>
    private void Merge(Source source, List<HeldProblem> list)
    {
        var old = _items.Where(i => i.Source == source).ToList();
        var now = Now;
        _items = [.. _items.Where(i => i.Source != source), .. list.Select(p =>
        {
            string signature = ProblemPolicy.Signature(p.Event);
            var before = old.FirstOrDefault(i => i.Problem.Scope == p.Scope && i.Signature == signature);
            return before is not null && before.Problem.Id == p.Id ? before : new Item(p, source, before?.Seen ?? now);
        })];
    }

    /// <summary>
    /// Sorulmayacağı kesinleşenler hemen düşer: izin sorusunu da geciktirmesinler. Günlük sınır yalnız boştayken düşürür: süren iş kullanıcınınsa
    /// (yazmaya açma) sorunu yanıtından önce gelir ve sınıra girmez (<see cref="OfferNowAsync"/>).
    /// </summary>
    private Task DropUnaskedAsync(Func<bool> idle)
    {
        bool limited = _memory.LastAskedUtc is { } last && last <= Now.UtcDateTime && Now.UtcDateTime - last < Interval && idle();
        return FinishAsync([.. _items.Where(i => !i.Done
            && (!Asking || (limited && !ProblemPolicy.IgnoresDailyLimit(i.Problem.Event)) || _memory.WasAsked(i.Signature)))]);
    }

    private List<Item> Due() => [.. _items.Where(i => !i.Done && Now - i.Seen >= ProblemPolicy.WaitFor(i.Problem.Event))];

    // ---------------- Sorma ----------------

    private async Task AskAsync(List<Item> due)
    {
        var asked = due.OrderBy(i => ProblemPolicy.Priority(i.Problem.Event)).DistinctBy(i => i.Signature).Take(ProblemPolicy.MaxAsked).ToList();
        if (asked.Any(i => !ProblemPolicy.IgnoresDailyLimit(i.Problem.Event))) _memory.LastAskedUtc = Now.UtcDateTime;
        var (heading, text) = Describe(asked[0].Problem);
        await ShowAsync(null, heading, text, asked, unattended: true);
    }

    private async Task ShowAsync(object? owner, string heading, string? text, List<Item> items, bool unattended)
    {
        _shown = true;
        _memory.MarkAsked(items.Select(i => i.Signature)); // gösterilirken: pencere açıkken program kapansa da bir daha sorulmaz
        List<JsonObject> reports = [.. items.Select(i => ProblemPolicy.Approved(i.Problem.Event))];
        if (await AppController.ModalAsync(() => ui.AskProblemAsync(owner, new ProblemPrompt(heading, text, reports), unattended), unattended))
        {
            foreach (var r in reports) local.Approved.Enqueue(r);
            send();
        }
        await FinishAsync(items);
    }

    /// <summary>
    /// İşlenenler bırakılır. Kaynak "buraya kadarı"nı siler: önünde bekleyen (daha sorulmamış) bir sorun varsa silinmesi ona kalır. Hizmetin
    /// listesi silmeden hemen önce tazelenir: pencere saatlerce açık kalmış, hizmet yeniden başlayıp kimlikleri baştan vermiş olabilir.
    /// </summary>
    private async Task FinishAsync(List<Item> items)
    {
        if (items.Count == 0) return;
        foreach (var i in items) i.Done = true;
        if (Processed(Source.Local) is > 0 and var here)
        {
            local.Answered(here);
            MergeLocal();
        }
        if (items.Any(i => i.Source == Source.Service))
        {
            await FetchAsync();
            if (Processed(Source.Service) is > 0 and var there) await FetchAsync(there);
        }

        long Processed(Source source) => _items.Where(i => i.Source == source).OrderBy(i => i.Problem.Id).TakeWhile(i => i.Done).LastOrDefault()?.Problem.Id ?? 0;
    }

    /// <summary>Kendiliğinden açılan pencerenin başlığı ve nedeni.</summary>
    public static (string Heading, string? Text) Describe(HeldProblem p)
    {
        var e = p.Event;
        switch (ProblemPolicy.Text(e, "type"))
        {
            case "crash":
                return ProblemPolicy.Text(e, "process") == "tray"
                    ? (WinText.U("Problem.CrashHeading", Branding.ProductName), WinText.U("Problem.CrashText"))
                    : (WinText.U("Problem.ServiceHeading", Branding.ProductName), WinText.U("Problem.ServiceText"));
            case "mount" when ProblemPolicy.IsImage(e): // ilk satır başlık (ImageProblem)
                string[] lines = (p.Text ?? "").Split('\n', 2);
                return (lines[0], lines.Length > 1 ? lines[1] : null);
            case "mount" when ProblemPolicy.Text(e, "detail") == "Mount.WinFspMissing":
                return (WinText.U("List.WinFspMissingHeading"), WinText.U("List.WinFspMissingBody", Branding.ProductName));
            case "mount":
                bool others = e.TryGetProperty("volumes", out var v) && v.TryGetProperty("mounted", out var n) && n.GetInt32() > 0;
                return (others ? WinText.U("Problem.PartHeading") : WinText.U("Problem.DiskHeading"), p.Text);
            case "write-session": return (WinText.U("Problem.SaveHeading"), p.Text);
            case "unlock": return (WinText.U("Problem.UnlockHeading"), p.Text);
            case "write-enable": return (WinText.U("Write.EnableFailedTitle"), p.Text);
            default: return (WinText.U("Problem.UpdateHeading"), p.Text);
        }
    }
}
