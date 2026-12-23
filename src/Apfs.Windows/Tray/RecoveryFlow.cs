using System.Diagnostics;
using Apfs.Recovery;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Recovery;

namespace Apfs.Windows.Tray;

/// <summary>Kurtarma penceresinin sayfası: disk ve hedef seçimi, hizmet diski okuyor, ne kopyalanacak, kopyalanıyor, sonuç.</summary>
public enum RecoveryStep { Choose, Working, Decide, Copying, Done }

/// <summary>Bulunan bir birim, pencerede.</summary>
/// <param name="Note">Ek bilgi (eski kayıtlardan, atlanma nedeni); yoksa null.</param>
/// <param name="CanCopy">Sürücüsü hazır; false: yalnız bilgi satırı.</param>
public sealed record RecoveryVolumeChoice(RecoveryVolumeStatus Volume, string Title, string? Note, bool CanCopy, bool Selected);

/// <summary>
/// Bozuk diskten kurtarma akışı (1.9.8): diski hizmet okur ve geçici sürücü yapar, dosyaları tepsi kullanıcının hesabıyla kopyalar. Pencere yalnız çizer
/// (<see cref="IUiHost.ShowRecovery"/>) ve kapanınca iş sürebilir. Durum yalnız arayüz iş parçacığında değişir; aynı anda tek akış.
/// </summary>
public sealed class RecoveryFlow : IDisposable
{
    /// <summary>Hizmet bu kadar yanıt vermezse vazgeçilir (hizmet de sorulmayan oturumu o kadar sonra kapatır).</summary>
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WorkingPeriod = TimeSpan.FromSeconds(0.5), WaitingPeriod = TimeSpan.FromSeconds(3), ListPeriod = TimeSpan.FromSeconds(5);
    /// <summary>Kalan süre ancak bu kadar sonra yazılır (ilk saniyelerin hızı yanıltır).</summary>
    private static readonly TimeSpan EstimateAfter = TimeSpan.FromSeconds(5);

    private readonly AppController _app;
    private readonly IUiHost _ui;
    private readonly TrayServices _services;
    private readonly SynchronizationContext _sync;
    private readonly TimeProvider _time;
    private readonly UiTimer _listTimer;

    private string? _id;             // hizmetteki oturum
    private int _round;              // her taramada artar: tarama istenmeden önce sorulmuş durum sayılmaz; istek yanıtlanana dek negatif
    private int _container = -1;     // yalnız bu bölüm (sorunlu satırdan açıldıysa)
    private bool _asking, _listing, _discard, _windowOpen;
    private string? _endMessage;     // kopyalama sürerken oturum bittiyse nedeni
    private CancellationTokenSource? _cancel;
    private Task _copy = Task.CompletedTask;
    private IDisposable? _awake;
    private string _phase = "";
    private DateTimeOffset _phaseStart;
    private string _signature = "";

    internal RecoveryFlow(AppController app, IUiHost ui, SynchronizationContext sync, TrayServices services, TimeProvider time)
    {
        (_app, _ui, _sync, _services, _time) = (app, ui, sync, services, time);
        _listTimer = new UiTimer(sync, ListPeriod, time);
        _listTimer.Tick += async () => { if (Step == RecoveryStep.Choose) await RefreshDisksAsync(); };
    }

    /// <summary>Görünen durum değişti.</summary>
    public event Action? Changed;

    public RecoveryStep Step { get; private set; }
    /// <summary>Hizmette süren bir oturum var: tepsi yeniden başlamaz, güncelleme kurulmaz.</summary>
    public bool Active => Step is RecoveryStep.Working or RecoveryStep.Decide or RecoveryStep.Copying;

    /// <summary>Seçilebilecek diskler; liste henüz gelmediyse null.</summary>
    public IReadOnlyList<RecoverableDisk>? Disks { get; private set; }
    public string? DiskId { get; private set; }
    /// <summary>Dosyaların kopyalanacağı klasör; seçilmediyse null.</summary>
    public string? Target { get; private set; }
    /// <summary>Kullanıcının çözmesi gereken sorun ya da son işin bitme nedeni; yoksa null.</summary>
    public string? Problem { get; private set; }

    /// <summary>Süren işin yazısı, oranı (bilinmiyorsa null) ve kalan süresi.</summary>
    public string Status { get; private set; } = "";
    public double? Fraction { get; private set; }
    public string? Remaining { get; private set; }

    public IReadOnlyList<RecoveryVolumeChoice> Volumes { get; private set; } = [];
    /// <summary>Diskin tamamını taramayı öneren metin (süresiyle); taramanın yararı yoksa null.</summary>
    public string? ScanOffer { get; private set; }

    public RecoveryResult? Result { get; private set; }
    public bool Completed => Result is { Stopped: null };
    /// <summary>Sonuç sayfasının satırları (raporun özetiyle aynı metinler).</summary>
    public IReadOnlyList<string> ResultLines { get; private set; } = [];

    public bool CanStart => Step == RecoveryStep.Choose && DiskId is not null && Target is not null && !_checking && !_blocked;
    public bool CanCopy => Step == RecoveryStep.Decide && Target is not null && !_checking && Volumes.Any(v => v is { CanCopy: true, Selected: true });
    private bool _checking;
    /// <summary><see cref="Problem"/> başlatmayı engelliyor (hedef uygun değil, hizmet yok); son işin bitme nedeni engellemez.</summary>
    private bool _blocked;

    /// <summary>Pencere açık mı (pencere bildirir): kapalıyken sonuç bildirimle gelir, seçim gerekirse pencere yeniden açılır.</summary>
    public bool WindowOpen
    {
        get => _windowOpen;
        set
        {
            _windowOpen = value;
            _listTimer.Enabled = value;
        }
    }

    private void Raise()
    {
        // Yazılar saniyede birkaç kez değişir; aynı durum pencereyi yeniden çizdirmesin
        string sig = $"{Step}|{DiskId}|{Target}|{Problem}|{Status}|{Fraction}|{Remaining}|{ScanOffer}|{_checking}|{string.Join(",", Disks ?? [])}|{Disks is null}|{string.Join(",", Volumes)}|{Result}";
        if (sig == _signature) return;
        _signature = sig;
        Changed?.Invoke();
    }

    // ---------------- Seçim ----------------

    /// <summary>Pencere açıldı. Süren iş ya da görülmemiş sonuç varsa o gösterilir.</summary>
    /// <param name="diskId">Önceden seçili gelecek disk.</param>
    /// <param name="container">Yalnız bu bölüm kurtarılsın (<see cref="VolumeStatus.Container"/>); -1: diskin hepsi.</param>
    public async Task OpenAsync(string? diskId = null, int container = -1)
    {
        if (Step != RecoveryStep.Choose) return;
        if (diskId is not null) (DiskId, _container) = (diskId, container);
        else _container = -1; // önceki açılışın bölümü kalmasın
        await RefreshDisksAsync();
    }

    public async Task RefreshDisksAsync()
    {
        if (_listing) return;
        _listing = true;
        try
        {
            var r = await AskAsync<RecoveryListResponse>(new Request("recover-list"), TimeSpan.FromSeconds(60));
            if (Step != RecoveryStep.Choose) return;
            Disks = r?.Disks ?? [];
            if (r?.Disks is null) (Problem, _blocked) = (WinText.U("Error.ServiceUnreachable"), true); // eski hizmet isteği tanımaz
            else if (Problem == WinText.U("Error.ServiceUnreachable")) (Problem, _blocked) = (null, false);
            if (Disks.All(d => d.Id != DiskId)) (DiskId, _container) = (Disks.Count == 1 ? Disks[0].Id : null, -1);
        }
        finally
        {
            _listing = false;
            Raise();
        }
    }

    public async Task SelectDiskAsync(string diskId)
    {
        if (Step != RecoveryStep.Choose || diskId == DiskId) return;
        (DiskId, _container) = (diskId, -1);
        await CheckTargetAsync();
    }

    public async Task SetTargetAsync(string folder)
    {
        if (Step is not (RecoveryStep.Choose or RecoveryStep.Decide)) return;
        Target = folder;
        await CheckTargetAsync();
    }

    public void SelectVolume(int index, bool selected)
    {
        Volumes = [.. Volumes.Select((v, i) => i == index ? v with { Selected = selected } : v)];
        Raise();
    }

    private RecoverableDisk? Disk => Disks?.FirstOrDefault(d => d.Id == DiskId);

    /// <summary>🔴 Hedef kurtarılan diskin kendisi olamaz. Ağ yolu bekletebilir: arka planda bakılır.</summary>
    private async Task<bool> CheckTargetAsync()
    {
        (Problem, _blocked) = (null, false);
        if (Target is not { } target || Disk is not { } disk)
        {
            Raise();
            return false;
        }
        _checking = true;
        Raise();
        var letters = DrivesOfDisks();
        int? number = SourceOpener.ParsePhysicalDrive(disk.Device);
        string? problem = await Task.Run(() =>
        {
            try
            {
                RecoveryTarget.Check(number, number is null ? disk.Device : null, target, letter => letters.TryGetValue(char.ToUpperInvariant(letter), out int n) ? n : null);
                return null;
            }
            catch (ApfsException e) { return TextOf(e); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return e.Message; }
        });
        _checking = false;
        if (Target == target && DiskId == disk.Id) (Problem, _blocked) = (problem, problem is not null);
        Raise();
        return Problem is null;
    }

    /// <summary>Hedefin sorunu zaten kullanıcının diliyle yazılmıştır; hata kodunun genel cümlesi önüne eklenmez.</summary>
    private static string TextOf(Exception e) => e is ApfsException { Code: ApfsErrorCode.InvalidArgument, Detail: { } text } ? text : e.Message;

    /// <summary>Hashido'nun bağladığı sürücülerin fiziksel diskleri (Windows onları söyleyemez): takılı diskler ve kurtarma sürücüleri.</summary>
    private Dictionary<char, int> DrivesOfDisks()
    {
        var map = new Dictionary<char, int>();
        foreach (var d in _app.Status?.Disks ?? [])
            if (SourceOpener.ParsePhysicalDrive(d.Device) is { } n)
                foreach (var v in d.Volumes) Add(v.MountPoint, n);
        if (Disk is { } own && SourceOpener.ParsePhysicalDrive(own.Device) is { } source)
            foreach (var v in Volumes) Add(v.Volume.MountPoint, source);
        return map;

        void Add(string? drive, int disk) { if (DriveMapping.Letter(drive ?? "") is { } letter) map[char.ToUpperInvariant(letter[0])] = disk; }
    }

    // ---------------- Hizmetle konuşma ----------------

    private async Task<T?> AskAsync<T>(Request request, TimeSpan? timeout = null) where T : class
    {
        try { return await _services.Channel.SendAsync<T>(request, timeout ?? TimeSpan.FromSeconds(10)); }
        catch (Exception e) when (PipeProtocol.IsChannelFailure(e)) { return null; }
    }

    public async Task StartAsync()
    {
        if (!CanStart || !await CheckTargetAsync() || Step != RecoveryStep.Choose) return;
        Step = RecoveryStep.Working;
        (Volumes, ScanOffer, _endMessage, _discard) = ([], null, null, false);
        ShowPhase(RecoveryStatus.Searching, 0, 0);
        Raise();
        var s = await AskAsync<RecoveryStatus>(new Request("recover-start", Disk: DiskId, Container: _container));
        if (s?.Id is not { } id)
        {
            Fail(s?.Message ?? WinText.U("Error.ServiceUnreachable"));
            return;
        }
        if (Step != RecoveryStep.Working) // yanıt beklenirken durduruldu
        {
            await AskAsync<UnlockResponse>(new Request("recover-stop", Recovery: id));
            return;
        }
        _id = id;
        _awake = _services.HoldAwake(WinText.U("Recovery.RunningHeading"));
        Follow(id);
    }

    /// <summary>Oturum yaşadıkça durumunu sorar (sormak oturumu da yaşatır): kopyalarken ve kullanıcı düşünürken de.</summary>
    private async void Follow(string id)
    {
        var silentSince = _time.GetUtcNow();
        while (true)
        {
            await Task.Delay(Step == RecoveryStep.Working ? WorkingPeriod : WaitingPeriod, _time);
            if (_id != id) return;
            int round = _round;
            var s = await AskAsync<RecoveryStatus>(new Request("recover-status", Recovery: id));
            if (_id != id) return;
            if (s is null)
            {
                if (_time.GetUtcNow() - silentSince < SilenceLimit) continue;
                s = new RecoveryStatus(null, RecoveryStatus.Ended, Message: WinText.U("Error.ServiceUnreachable"));
            }
            silentSince = _time.GetUtcNow();
            if (s.Phase == RecoveryStatus.Ended)
            {
                _endMessage = s.Message ?? WinText.U("Recovery.EndedService");
                if (Step != RecoveryStep.Copying) Fail(_endMessage); // kopyalayan sürücünün gittiğini kendisi görür, raporunu yazar
                return;
            }
            if (Step == RecoveryStep.Working && round >= 0 && round == _round) Advance(id, s);
        }
    }

    private void Advance(string id, RecoveryStatus s)
    {
        switch (s.Phase)
        {
            case RecoveryStatus.Password:
                if (!_asking && s.Volumes?.Find(v => v.State == RecoveryVolumeStatus.Locked) is { } locked) AskPassword(id, locked);
                break;
            case RecoveryStatus.Ready:
                Found(id, s);
                break;
            default:
                ShowPhase(s.Phase, s.Done, s.Total);
                Raise();
                break;
        }
    }

    private async void AskPassword(string id, RecoveryVolumeStatus v)
    {
        _asking = true;
        try
        {
            string? error = null;
            while (true)
            {
                var answer = await AppController.ModalAsync(() => _ui.AskPasswordAsync(new PasswordRequest(v.Name, v.Hint, error, null, false)));
                if (_id != id) return;
                // Parola verilmezse birim atlanır, öbürleri kurtarılır
                var r = await AskAsync<UnlockResponse>(new Request("recover-unlock", Recovery: id, Container: v.Container, Volume: v.Index, Password: answer?.Password), TimeSpan.FromSeconds(60));
                if (answer is null || r is { Ok: true } || _id != id) return;
                error = r?.Message ?? WinText.U("Error.ServiceUnreachable");
                if (r is not null && await AskAsync<RecoveryStatus>(new Request("recover-status", Recovery: id)) is { Phase: not RecoveryStatus.Password }) return;
            }
        }
        finally { _asking = false; }
    }

    /// <summary>Hizmet okumayı bitirdi: tek birim varsa ve kayıp yoksa hemen kopyalanır, yoksa kullanıcı seçer.</summary>
    private void Found(string id, RecoveryStatus s)
    {
        var rows = s.Volumes ?? [];
        if (rows.Count == 0 && !s.CanScan)
        {
            Fail(WinText.U("Recovery.NothingFound"));
            Observe(EndAsync(id));
            return;
        }
        Volumes = [.. rows.Select(v => new RecoveryVolumeChoice(v,
            v.State == RecoveryVolumeStatus.Lost ? WinText.U("Recovery.VolumeLost") : v.Name.Length > 0 ? v.Name : WinText.U("Recovery.UnnamedVolume"),
            v.State switch
            {
                RecoveryVolumeStatus.Ready => v.AllOld ? WinText.U("Recovery.VolumeAllOld") : null,
                RecoveryVolumeStatus.Skipped => v.Message ?? WinText.U("Recovery.VolumeNoPassword"),
                _ => null,
            }, v is { State: RecoveryVolumeStatus.Ready, MountPoint.Length: > 0 }, v.State == RecoveryVolumeStatus.Ready))];
        ScanOffer = !s.CanScan ? null : WinText.U("Recovery.ScanOffer") + (s.ScanSeconds is { } seconds ? " " + WinText.U("Recovery.ScanTime", Duration(TimeSpan.FromSeconds(seconds))) : "");
        Problem = rows.Exists(v => v.State == RecoveryVolumeStatus.Ready) ? null : WinText.U("Recovery.NothingFound");
        Step = RecoveryStep.Decide;
        Raise();
        if (!s.CanScan && Volumes is [{ CanCopy: true }]) Observe(CopyAsync());
        else if (!WindowOpen) _ui.ShowRecovery(this); // kullanıcının seçimi olmadan ilerleyemez
    }

    /// <summary>Beklenmeyen işin istisnası yutulmaz (öbür arayüz işleri gibi süreci düşürür).</summary>
    private static async void Observe(Task work) => await work;

    public async Task ScanAsync()
    {
        if (Step != RecoveryStep.Decide || ScanOffer is null || _id is not { } id) return;
        Step = RecoveryStep.Working;
        (Volumes, ScanOffer, Problem) = ([], null, null);
        ShowPhase(RecoveryStatus.Scanning, 0, 0);
        Raise();
        // Yanıt gelmezse izleyen sorgu durumu yine bulur
        int next = Math.Abs(_round) + 1;
        _round = -next;
        await AskAsync<RecoveryStatus>(new Request("recover-start", Recovery: id, Enable: true));
        _round = next;
    }

    // ---------------- Kopyalama ----------------

    public Task CopyAsync() => !CanCopy || _id is not { } id ? Task.CompletedTask : _copy = CopyAsync(id);

    private async Task CopyAsync(string id)
    {
        if (!await CheckTargetAsync())
        {
            if (!WindowOpen && _id == id) _ui.ShowRecovery(this);
            return;
        }
        if (Step != RecoveryStep.Decide || _id != id) return;
        var chosen = Volumes.Where(v => v is { CanCopy: true, Selected: true }).Select(v => (v.Title, v.Volume)).ToList();
        string target = Target!;
        Step = RecoveryStep.Copying;
        ShowPhase("counting", 0, 0);
        using var cancel = _cancel = new CancellationTokenSource();
        Raise();
        RecoveryResult? result = null;
        string? problem = null;
        bool retarget = false;
        try
        {
            var items = new List<(string, IRecoveryItems)>();
            foreach (var (title, v) in chosen) items.Add((title, new DriveItems(v.MountPoint!.TrimEnd('\\') + "\\", await FoldersAsync(id, v), v.RecordsLost, () => LostSince(id, v))));
            var copier = new RecoveryCopier(items, target, () => RetrySkipped(id), new Relay(this), cancel.Token);
            result = await Task.Run(copier.Run);
        }
        catch (OperationCanceledException) { } // daha sayarken durduruldu: hiçbir şey yazılmadı
        catch (RecoveryStoppedException e) { problem = e.Message; }
        catch (Exception e) when (e is ApfsException or IOException or UnauthorizedAccessException) { (problem, retarget) = (TextOf(e), true); } // yer yok, FAT32, izin yok
        _cancel = null;
        if (retarget && _endMessage is null && !_discard)
        {
            // Oturum yaşıyor: başka bir hedef seçilip yeniden denenebilir
            (Step, Problem) = (RecoveryStep.Decide, problem);
            Raise();
            if (!WindowOpen) _ui.ShowRecovery(this);
            return;
        }
        if (result is null)
        {
            await EndAsync(id);
            if (problem is null) Reset(); else Fail(_endMessage ?? problem);
            return;
        }
        if (result.Stopped is { Length: > 0 } && _endMessage is { } reason) result = result with { Stopped = reason };
        await EndAsync(id);
        (Result, ResultLines, Step) = (result, Lines(result), RecoveryStep.Done);
        if (_discard) { Reset(); return; }
        Raise();
        _app.NotifyRecovery(Completed ? WinText.U("Recovery.DoneNotice", result.Complete, result.Incomplete, result.Old)
            : WinText.U("Recovery.StoppedHeading") + (result.Stopped is { Length: > 0 } why ? "\n" + why : ""), Completed, WindowOpen);
    }

    /// <summary>Listesi eksik klasörlerin yolları (rapora girer); alınamazsa boş.</summary>
    private async Task<IReadOnlyList<string>> FoldersAsync(string id, RecoveryVolumeStatus v)
    {
        var all = new List<string>();
        while (all.Count < v.IncompleteFolders
            && await AskAsync<RecoveryFoldersResponse>(new Request("recover-folders", Recovery: id, Container: v.Container, Volume: v.Index, Since: all.Count)) is { Folders: { Count: > 0 } page }) all.AddRange(page);
        return all;
    }

    /// <summary>Kopyalayanın iş parçacığında: hizmet atlanan yerleri yeniden okunabilir yapar.</summary>
    private bool RetrySkipped(string id)
    {
        try { return _services.Channel.SendAsync<UnlockResponse>(new Request("recover-retry", Recovery: id), TimeSpan.FromSeconds(10)).GetAwaiter().GetResult() is { Ok: true }; }
        catch (Exception e) when (PipeProtocol.IsChannelFailure(e)) { return false; }
    }

    /// <summary>Kopyalayanın iş parçacığında, sonda: birimin klasör kaydı kopya sürerken okunamaz oldu mu.</summary>
    private bool LostSince(string id, RecoveryVolumeStatus v)
    {
        try
        {
            var s = _services.Channel.SendAsync<RecoveryStatus>(new Request("recover-status", Recovery: id), TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            return s?.Volumes?.Exists(x => x.Container == v.Container && x.Index == v.Index && x.RecordsLost) == true;
        }
        catch (Exception e) when (PipeProtocol.IsChannelFailure(e)) { return false; }
    }

    private sealed class Relay(RecoveryFlow flow) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress p) => flow._sync.Post(_ => flow.OnCopied(p), null);
    }

    private void OnCopied(CopyProgress p)
    {
        if (Step != RecoveryStep.Copying) return;
        if (p.Phase == RecoveryPhase.Retrying) ShowPhase("retrying", 0, 0);
        else
        {
            ShowPhase("copying", p.Bytes, p.TotalBytes);
            Status = WinText.U("Recovery.Copying", p.Files, p.TotalFiles, SizeText.Format(p.Bytes), SizeText.Format(p.TotalBytes));
        }
        Raise();
    }

    private static List<string> Lines(RecoveryResult r)
    {
        var lines = new List<string>();
        if (r.Stopped is { Length: > 0 } why) lines.Add(why);
        lines.Add(WinText.U("Recovery.ReportComplete", r.Complete));
        if (r.Incomplete > 0) lines.Add(WinText.U("Recovery.ReportIncomplete", r.Incomplete));
        if (r.Old > 0) lines.Add(WinText.U("Recovery.ReportOld", r.Old, r.OldIncomplete));
        if (r.Unread > 0) lines.Add(WinText.U("Recovery.ReportUnread", r.Unread));
        if (r.MacOnly > 0) lines.Add(WinText.U("Recovery.ReportMacOnly", r.MacOnly));
        if (r.NotWritten > 0) lines.Add(WinText.U("Recovery.ReportNotWritten", r.NotWritten));
        if (r.RecordsLost) lines.Add(WinText.U("Recovery.ReportRecordsLost"));
        return lines;
    }

    // ---------------- Durdurma ve kapanış ----------------

    /// <summary>Süren işi durdurur. Kopyalama sürüyorsa o ana dek kopyalananlar kalır ve sonuç sayfası gelir.</summary>
    public async Task StopAsync()
    {
        if (Step == RecoveryStep.Copying)
        {
            _cancel?.Cancel();
            return;
        }
        if (!Active) return;
        string? id = _id;
        Reset();
        if (id is not null) await AskAsync<UnlockResponse>(new Request("recover-stop", Recovery: id), TimeSpan.FromSeconds(30));
    }

    /// <summary>Pencere kapatılmak isteniyor. İş sürüyorsa sorulur: arka planda sürsün, durdurulsun ya da pencere kalsın.</summary>
    /// <returns>Pencere kapanabilir.</returns>
    public async Task<bool> MayCloseAsync(object? owner)
    {
        if (Active)
        {
            int? choice = await AppController.ModalAsync(() => _ui.ChooseAsync(owner, WinText.U("Recovery.RunningHeading"), WinText.U("Recovery.CloseText", WinText.U("Action.RecoverFiles")),
                WinText.U("Action.ContinueInBackground"), WinText.U("Action.StopRecovery"), ConfirmTone.Caution));
            if (choice is null || Step == RecoveryStep.Done) return false; // soru açıkken bitti: sonuç görülsün
            if (choice == 1)
            {
                _discard = true;
                await StopAsync();
            }
            return true;
        }
        Reset();
        return true;
    }

    /// <summary>Program kapanıyor: süren iş varsa sorulur, durdurulur ve raporunun yazılması beklenir.</summary>
    public async Task<bool> MayExitAsync()
    {
        if (!Active) return true;
        if (!await AppController.ModalAsync(() => _ui.ConfirmAsync(null, WinText.U("Recovery.RunningHeading"), WinText.U("Recovery.ExitText"), WinText.U("Action.Exit"), ConfirmTone.Alert))) return false;
        _discard = true;
        await StopAsync();
        await Task.WhenAny(_copy, Task.Delay(TimeSpan.FromSeconds(15), _time));
        return true;
    }

    /// <summary>Hizmetteki oturumu bitirir (sürücüler kalkar).</summary>
    private async Task EndAsync(string id)
    {
        if (_id == id) _id = null;
        LetSleep();
        await AskAsync<UnlockResponse>(new Request("recover-stop", Recovery: id), TimeSpan.FromSeconds(30));
    }

    /// <summary>İş bitemedi: seçim sayfasına, nedeniyle.</summary>
    private void Fail(string message)
    {
        bool open = WindowOpen;
        Reset();
        Problem = message;
        Raise();
        if (!open) _app.NotifyRecovery(WinText.U("Recovery.StoppedHeading") + "\n" + message, completed: false, inWindow: false);
    }

    private void LetSleep()
    {
        _awake?.Dispose();
        _awake = null;
    }

    private void Reset()
    {
        _id = null;
        LetSleep();
        (Step, Volumes, ScanOffer, Problem, Result, ResultLines, Status, Fraction, Remaining, _phase, _blocked) = (RecoveryStep.Choose, [], null, null, null, [], "", null, null, "", false);
        Raise();
    }

    public void Dispose()
    {
        _id = null;
        _cancel?.Cancel();
        LetSleep();
        _listTimer.Dispose();
    }

    // ---------------- Yazılar ----------------

    private void ShowPhase(string phase, long done, long total)
    {
        if (_phase != phase) (_phase, _phaseStart) = (phase, _time.GetUtcNow());
        Status = phase switch
        {
            RecoveryStatus.Reading or RecoveryStatus.Password => WinText.U("Recovery.Reading"),
            RecoveryStatus.Scanning => WinText.U("Recovery.Scanning", SizeText.Format(done), SizeText.Format(total)),
            "counting" => WinText.U("Recovery.Counting"),
            "retrying" => WinText.U("Recovery.Retrying"),
            "copying" => Status,
            _ => WinText.U("Recovery.Searching"),
        };
        Fraction = total > 0 ? Math.Clamp((double)done / total, 0, 1) : null;
        var spent = _time.GetUtcNow() - _phaseStart;
        // Klasör okumanın toplamı bilinmez (harita kaydı sayısı üst sınırdır): süre yalnız tarama ve kopyada
        Remaining = phase is RecoveryStatus.Scanning or "copying" && done > 0 && total > done && spent >= EstimateAfter
            ? WinText.U("Recovery.Remaining", Duration(spent * ((double)(total - done) / done))) : null;
    }

    internal static string Duration(TimeSpan t)
    {
        long minutes = Math.Max(1, (long)Math.Ceiling(Math.Min(t.TotalMinutes, 100_000)));
        return minutes < 60 ? WinText.U("Duration.Minutes", minutes) : WinText.U("Duration.HoursMinutes", minutes / 60, minutes % 60);
    }

    /// <summary>Sonuç sayfasının düğmeleri: hedef klasör ve rapor.</summary>
    public void OpenFolder() => Open("explorer.exe", Result?.Folder);
    public void OpenReport() => Open("notepad.exe", Result?.Report);

    private void Open(string program, string? path)
    {
        if (path is { Length: > 0 }) AppController.TryStart(new ProcessStartInfo(program, $"\"{path}\"") { UseShellExecute = true }, Process.Start, _services.Log);
    }
}
