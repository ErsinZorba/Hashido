using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Windows.Tray;

/// <summary>
/// Oturum açılışındaki kendiliğinden kurulumun disklere erişimi (1.9.2; <see cref="UpdatePolicy.ReleasesDisks"/>). Gerçeği
/// <see cref="AppController"/>; testte sahte.
/// </summary>
/// <param name="AllReadOnly">Hizmete taze sorulur: takılı bütün diskler salt okunur mu (yanıt yoksa null = kurma).</param>
/// <param name="ReleaseIdle">Bütün diskleri "Güvenle çıkar"ın denetimiyle, ZORLAMADAN çıkarır; birinde açık dosya/kopyalama varsa ya
/// da biri çıkarılamazsa durur, çıkardıklarını geri bağlar ve false döner. Bu arada disk bildirimleri balona çıkmaz.</param>
/// <param name="Restore">Kurulum olmadı (başlamadı, izin verilmedi): çıkarılan diskler yeniden bağlanır, bildirimler eski hâline döner.</param>
public sealed record UpdateDiskAccess(Func<Task<bool?>> AllReadOnly, Func<Task<bool>> ReleaseIdle, Func<Task> Restore);

/// <summary>
/// Tepsinin arka plan işleri: otomatik raporlar (<see cref="ReportClient"/>) ve güncelleme (1.8.0: denetim, setup'ı indirip
/// doğrulama, kendiliğinden ya da elle kurulum; <c>guncellemePlan</c> Parça 2). Raporlar arayüz iş parçacığının dışında; güncelleme
/// akışının durumu yalnız arayüz iş parçacığında değişir (ağ ve dosya işi arka planda). Ağ hataları sessizce yutulur, setup
/// reddi günlüğe yazılır. Onay penceresi cevaplanmadıysa hiçbir rapor gönderilmez. winuiPlan P1'den beri arayüz kütüphanesinden
/// bağımsız (zamanlayıcılar <see cref="UiTimer"/>, kutular <see cref="IUiHost"/>, dış dünya <see cref="UpdateServices"/>).
/// </summary>
public sealed partial class TrayFeatures : IDisposable
{
    private readonly SynchronizationContext _ui;
    private readonly IUiHost _host;
    private readonly UpdateServices _services;
    private readonly Func<Task<int?>> _diskCount;
    private readonly UpdateDiskAccess? _disks;
    private readonly UiTimer _startupTimer;
    private readonly UiTimer _periodicTimer;
    private readonly UiTimer _resumeTimer;
    private ReportClient? _client;
    /// <summary>Güncelleme klasörü yerel (ağ yolunda değil): yalnız o zaman setup indirilir ve kurulur (1.9.1).</summary>
    private readonly bool _localUpdates;

    /// <param name="ui">Arayüz iş parçacığının bağlamı (zamanlayıcılar ve "güncellendi" balonu buraya).</param>
    /// <param name="host">"Kur" onayı (alt bağlantı).</param>
    /// <param name="local">Tepsinin kendi kuyruğu (Program'daki çökme kancası da buna yazar).</param>
    /// <param name="diskCount">Hizmete taze sorulan disk sayısı; yanıt yoksa null (kendiliğinden kurulum koşulu).</param>
    /// <param name="services">Dış dünya (testte sahte); null = gerçekleri.</param>
    /// <param name="time">Zaman (testte elle ilerletilen); null = sistem saati.</param>
    /// <param name="disks">Açılışta salt okunur diskleri çıkarıp kurmak için (1.9.2); null = yalnız disksizken kurulur.</param>
    /// <param name="serviceUpdate">Hizmetin son "status" yanıtındaki sessiz güncelleme durumu (1.9.5, P3.6); null ya da eski hizmet =
    /// tepsinin UAC'li yolu.</param>
    public TrayFeatures(SynchronizationContext ui, IUiHost host, ReportRecorder local, Func<Task<int?>> diskCount,
        UpdateServices? services = null, TimeProvider? time = null, UpdateDiskAccess? disks = null, Func<ServiceUpdateStatus?>? serviceUpdate = null)
    {
        _disks = disks;
        _serviceUpdate = serviceUpdate;
        _ui = ui;
        _host = host;
        _services = services ?? UpdateServices.Default;
        _diskCount = diskCount;
        _localUpdates = !UpdatePolicy.IsNetworkPath(_services.UpdatesDirectory);
        Local = local;
        Sent = new SentLog(Path.Combine(local.Directory, "sent.jsonl"));
        _time = time ?? TimeProvider.System;
        _wallOrigin = DateTime.UtcNow;
        _timeOrigin = _time.GetUtcNow();
        _startupTimer = new UiTimer(ui, StartupDelay, time);
        _periodicTimer = new UiTimer(ui, PeriodicTick, time);
        _resumeTimer = new UiTimer(ui, ResumeDelay, time);
        // async void (WinForms Tick'indeki gibi)
        _startupTimer.Tick += async () =>
        {
            _startupTimer.Stop();
            await CheckAsync(UpdateTrigger.Startup);
        };
        _periodicTimer.Tick += async () => await CheckAsync(UpdateTrigger.Timer);
        _resumeTimer.Tick += async () =>
        {
            _resumeTimer.Stop();
            await CheckAsync(UpdateTrigger.Resume);
        };
    }

    /// <summary>Açılış denetimi tepsi açıldıktan bu kadar sonra (1.9.5; önce 30 sn).</summary>
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(10);

    /// <summary>Çalışan tepsinin zamanlayıcısı (1.9.5; önce 6 sa): her tıkta karar <see cref="UpdatePolicy.ShouldCheck"/>'te (≥ 3 sa).</summary>
    public static readonly TimeSpan PeriodicTick = TimeSpan.FromHours(1);

    /// <summary>Uyanış denetimi uyanıştan bu kadar sonra (1.9.5; ağ bağlantısı geri gelsin).</summary>
    public static readonly TimeSpan ResumeDelay = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time;
    private readonly Func<ServiceUpdateStatus?>? _serviceUpdate;
    private readonly DateTime _wallOrigin;
    private readonly DateTimeOffset _timeOrigin;

    /// <summary>
    /// Denetim kararlarının saati: sistem saatinde <see cref="DateTime.UtcNow"/>'ın kendisi; testte gerçek başlangıç anı + elle ilerletilen
    /// süre (zamanlayıcılarla aynı saat, kayıttaki damgalar gerçek saate yakın kalır).
    /// </summary>
    private DateTime Now => _wallOrigin + (_time.GetUtcNow() - _timeOrigin);

    private UiTimer? _retryTimer;
    /// <summary>Otomatik denetim yanıtsız kaldı, yeniden deneme bekliyor: o zamana dek öbür otomatik denetimler yapılmaz.</summary>
    private bool _retryPending;
    /// <summary>Art arda yanıtsız denetim sayısı (yeniden deneme kademesi, 1.9.5); yanıt gelince 0.</summary>
    private int _failures;
    /// <summary>Art arda başarısız denetimlerin son nedeni (günlüğe her neden bir kez yazılır); yanıt gelince null.</summary>
    private string? _lastFailure;

    public ReportRecorder Local { get; }
    public SentLog Sent { get; }

    /// <summary>Kullanıcıya balon (arayüz iş parçacığında): yeni sürüm (tıklayınca ana pencere), kuruluyor, güncellendi.</summary>
    public event Action<string>? Balloon;

    /// <summary>Alt çubuktaki bağlantının durumu değişti (yeni sürüm bilindi, indirme ilerledi, setup başladı/bitti, elle güncelleme başladı/bitti).</summary>
    public event Action? UpdateChanged;

    /// <summary>Bilinen daha yeni sürüm (bildirimi kapalıysa null): alt çubukta bağlantı olarak görünür.</summary>
    public UpdateInfo? AvailableUpdate
    {
        get
        {
            if (!UserSettings.UpdateNotify) return null;
            if (!Version.TryParse(UserSettings.UpdateNotifiedVersion, out var v) || UpdateChecker.Normalize(v) <= UpdateChecker.Normalize(_services.CurrentVersion())) return null;
            // Kayıttaki değer "1.9" gibi iki bileşenli olabilir (elle değiştirilmiş): metinler ToString(3) kullanır
            return Uri.TryCreate(UserSettings.UpdateUrl, UriKind.Absolute, out var u) && UpdateChecker.IsReleasePage(u) ? new UpdateInfo(UpdateChecker.Normalize(v), u) : null;
        }
    }

    /// <summary>
    /// Ana pencerenin "Hashido güncel" yazısı (1.9.5, P1.4): bildirim açık, daha yeni sürüm bilinmiyor ve BU sürümün yanıt almış son
    /// denetimi en çok <see cref="UpdatePolicy.UpToDateFor"/> önce. Değişince <see cref="UpdateChanged"/> (her yanıtta çağrılır).
    /// </summary>
    public bool UpToDate =>
        UserSettings.UpdateNotify && AvailableUpdate is null
        && LastCheck(_services.CurrentVersion()) is { } t && t <= Now && Now - t <= UpdatePolicy.UpToDateFor;

    /// <summary>Bu sürümün yanıt almış son denetimi (damgayı başka sürüm yazdıysa null; P1.1).</summary>
    private static DateTime? LastCheck(Version current) => StampsBy(current) ? UserSettings.UpdateLastCheckUtc : null;

    /// <summary>Bu sürümün son yanıtsız denetimi (damgayı başka sürüm yazdıysa null; P1.1).</summary>
    private static DateTime? LastFailure(Version current) => StampsBy(current) ? UserSettings.UpdateFailedUtc : null;

    /// <summary>Denetim damgalarını (<c>UpdateLastCheck</c>, <c>UpdateFailed</c>) bu sürüm mü yazdı.</summary>
    private static bool StampsBy(Version current) =>
        Version.TryParse(UserSettings.UpdateCheckedBy, out var by) && UpdateChecker.Normalize(by) == UpdateChecker.Normalize(current);

    /// <summary>
    /// Damgaları bu sürüm adına yazmadan önce: başka sürümün damgaları silinir, sonra yazan sürüm kaydedilir. Böylece iki damga her zaman
    /// <c>UpdateCheckedBy</c>'ındır (yanıtsız denetim eski sürümün "güncel" damgasını bu sürümünmüş gibi bırakmaz).
    /// </summary>
    private static void ClaimStamps(Version current)
    {
        if (StampsBy(current)) return;
        UserSettings.UpdateLastCheckUtc = null;
        UserSettings.UpdateFailedUtc = null;
        UserSettings.UpdateCheckedBy = UpdateChecker.Normalize(current).ToString(3);
    }

    /// <summary>Süren indirmenin yüzdesi (alt bağlantıda "İndiriliyor… %NN"); indirme yokken null.</summary>
    public int? DownloadPercent { get; private set; }

    /// <summary>Bu tepsinin başlattığı setup sürüyor.</summary>
    public bool SetupRunning { get; private set; }

    /// <summary>
    /// Hizmet sessiz yolu sunuyor (1.9.5, P3.6; <see cref="ServiceUpdateStatus.Offers"/>): tepsi kendi indirmesini ve UAC'li kendiliğinden
    /// kurulumunu YAPMAZ, yeni sürüm görünce hizmeti dürter; düğme hizmet üzerinden kurar. Hizmet kapalı/eski ya da "unavailable" derse
    /// bugünkü yol.
    /// </summary>
    public bool ServiceOffers => _serviceUpdate?.Invoke() is { Offers: true };

    /// <summary>Hizmet şu an güncellemeyi kuruyor (düğme "Güncelleniyor…").</summary>
    public bool ServiceInstalling => _serviceUpdate?.Invoke()?.Phase == ServiceUpdateStatus.Installing;

    /// <summary>Alt bağlantının elle güncellemesi sürüyor (bağlantı pasif).</summary>
    public bool Updating { get; private set; }

    /// <param name="updated">Tepsi setup'ın sonunda <c>--updated</c> ile açıldı.</param>
    /// <param name="byService">1.9.5: hizmetin sessiz kurulumundan sonra (<c>--updated=service</c>).</param>
    public void Start(bool updated, bool byService = false)
    {
        _client = _services.NewReportClient(Local, Sent);
        _client?.Start(TimeSpan.FromSeconds(30));
        var current = _services.CurrentVersion();
        _ = Task.Run(() =>
        {
            // Beklenmeyen hata da sessizce kaybolmasın (1.9.1): günlüğe
            try { UpdateDownloader.CleanUp(_services.UpdatesDirectory, current); }
            catch (Exception e) { _services.Log(WinText.T("Update.CleanUpFailed", e.GetType().Name, e.Message)); }
        });
        if (updated) ReportUpdated(current, byService);
        UpdateSettingsChanged();
        // Güncelleme (1.9.5): açılıştan ~10 sn sonra (5 dk'da bir; sürüm değiştiyse ya da bekleyen sürüm varsa her açılışta), sonra saatlik
        // zamanlayıcıyla 3 saatte bir
        _startupTimer.Start();
        _periodicTimer.Start();
    }

    /// <summary>
    /// Güncelleme seçimleri (açılışta ve Ayarlar › Tamam'da; 1.9.5, P3.5): yönetici hesabında hizmete <c>Enable = bildirim ∧ kendiliğinden
    /// kur</c> gider (bildirimi kapatan yöneticinin makinesinde hizmet de GitHub'a gitmez). Hizmet yönetici olmayanın isteğini yok sayar;
    /// burada hiç gönderilmez.
    /// </summary>
    public void UpdateSettingsChanged()
    {
        if (_services.ServiceRequest is not { } send || !_services.IsAdministrator()) return;
        _ = SendQuietly(send, "update-config", AutoInstall);
    }

    /// <summary>Hizmete güncelleme isteği; hata ya da eski hizmet sessizce yok sayılır (yanıt null).</summary>
    private static async Task<UnlockResponse?> SendQuietly(Func<string, bool, Task<UnlockResponse?>> send, string op, bool enable)
    {
        try { return await send(op, enable); }
        catch (Exception e) when (PipeProtocol.IsChannelFailure(e)) { return null; }
    }

    /// <summary>Raporlama seçimi değişti (onay penceresi ya da Ayarlar): hemen bir tur (hizmete bildirim + gönderim).</summary>
    public void ConsentChanged()
    {
        Local.SetEnabled(UserSettings.ReportsConsent == true);
        _client?.Nudge();
    }

    /// <summary>Kullanıcı bir sorunu bildirdi (1.9.9): onaylı kuyruk hemen gönderilmeye çalışılır.</summary>
    public void SendNow() => _client?.Nudge();

    // ---------------- Raporlama onayı (1.4.0) ----------------

    private bool _askingConsent;

    /// <summary>
    /// Raporlama onayı (zamanı: <see cref="ConsentPrompt"/>): aynı anda tek pencere; sorulacak bir şey yoksa sorulmaz. Pencere
    /// cevapsız kapatılırsa (X, Esc; <paramref name="ask"/> null döner) ilk soruda hiçbir şey kaydedilmez, bir sonraki açılışta yine
    /// sorulur; ikinci soruda "Hayır" yerinde kalır ve bir daha sorulmaz. Evet/Hayır kaydedilir ve hemen bir tur
    /// (<see cref="ConsentChanged"/>). Açıkken tepsi yeniden başlamaz ama hizmetin sessiz güncellemesi beklemez.
    /// </summary>
    /// <param name="ask">Onay penceresini gösterir: true evet, false hayır, null cevapsız.</param>
    public async Task AskConsentAsync(Func<ConsentAsk, Task<bool?>> ask)
    {
        var pending = ConsentPrompt.Pending();
        if (_askingConsent || pending == ConsentAsk.None) return;
        _askingConsent = true;
        try
        {
            if (await AppController.ModalAsync(() => ask(pending), unattended: true) is not { } answer)
            {
                // Pencere açıkken Ayarlar'dan cevap verilmiş olabilir: ona dokunulmaz
                if (pending == ConsentAsk.Again) UserSettings.ReportsAskedRound = ConsentPrompt.Round;
                return;
            }
            UserSettings.ReportsConsent = answer;
            ConsentChanged();
        }
        finally { _askingConsent = false; }
    }

    // ---------------- Güncelleme (1.8.0) ----------------

    private int _checking; // süren denetim sayısı (elle denetim, süren otomatik denetimi beklemez)
    private UpdateInfo? _latest;          // son denetimin bulduğu sürüm (setup bilgisiyle)
    private DownloadedSetup? _ready;      // indirilip doğrulanmış setup (yazmaya kapalı tutamak)
    private Task<DownloadedSetup?>? _download;
    private string? _announcedInstall;    // "kuruluyor" balonu gösterilen sürüm (sürüm başına bir kez)

    private static bool AutoInstall => UserSettings.UpdateNotify && UserSettings.UpdateAutoInstall;

    /// <summary>Ana pencere açıldı: son denetimden en az 15 dk geçtiyse denetle.</summary>
    public void MainWindowShown() => _ = CheckAsync(UpdateTrigger.MainWindow);

    /// <summary>
    /// Bilgisayar uyandı (1.9.5; tepsinin uyanış iletisi, <c>ResumeQuiet</c>'i besleyen yer): <see cref="ResumeDelay"/> sonra, son denetimden
    /// en az 3 sa geçtiyse denetle. Zamanlayıcı uykuda saymadığı için yoksa uzun uykudan sonra bir saat daha beklenirdi.
    /// </summary>
    public void Resumed()
    {
        _resumeTimer.Stop();
        _resumeTimer.Start();
    }

    /// <summary>Ana pencere kapatıldı (tepsiye gizlendi): koşullar tutarsa kendiliğinden kur.</summary>
    public void MainWindowClosed() => _ = TryAutoInstallAsync(atStartup: false);

    /// <summary>Elle denetim (Ayarlar › Şimdi denetle, alt bağlantı): sınırsız; bulunan sürüm her zamanki gibi işlenir.</summary>
    public Task<UpdateCheckResult> CheckNowAsync() => CheckAsync(UpdateTrigger.Manual);

    private async Task<UpdateCheckResult> CheckAsync(UpdateTrigger trigger)
    {
        var none = new UpdateCheckResult(false, null);
        var current = _services.CurrentVersion();
        // Bilinen yeni sürüm bekliyorsa açılış her seferinde denetler (kurulum için setup bilgisi gerekir); o sürüm beklemedeyse
        // (reddedildi ya da doğrulanamadı, 24 sa) gerekmez
        bool newerKnown = Version.TryParse(UserSettings.UpdateNotifiedVersion, out var known) && UpdateChecker.Normalize(known) > UpdateChecker.Normalize(current)
            && !UpdatePolicy.DeclinedRecently(known, UserSettings.UpdateDeclinedVersion, UserSettings.UpdateDeclinedUtc, DateTime.UtcNow);
        var now = Now;
        // Damgaları başka sürüm yazdıysa yok sayılır (1.9.5, P1.1): sürüm değişince açılış hemen denetler
        if ((_checking > 0 && trigger != UpdateTrigger.Manual) || (_retryPending && trigger != UpdateTrigger.Manual)
            || (trigger is UpdateTrigger.Startup or UpdateTrigger.MainWindow or UpdateTrigger.Resume && FailedRecently(LastFailure(current), now))
            || !UpdatePolicy.ShouldCheck(trigger, UserSettings.UpdateNotify, LastCheck(current), now, newerKnown && AutoInstall))
            return none;
        _checking++;
        try
        {
            var result = await Task.Run(() => _services.QueryUpdate(current));
            ClaimStamps(current);
            if (!result.Answered)
            {
                CheckFailed(result.Failure, current);
                return result;
            }
            // Yalnız yanıt alınan denetim saati ilerletir (1.9.3): önceden başarısız denetim de "denetlendi" sayılıyor, sorun bir gün gizleniyordu
            UserSettings.UpdateLastCheckUtc = Now;
            if (UserSettings.UpdateFailedUtc is not null) UserSettings.UpdateFailedUtc = null;
            _lastFailure = null;
            _failures = 0;
            _retryPending = false;
            _retryTimer?.Stop();
            if (result.Update is not { } info)
            {
                ForgetWithdrawn(current);
                UpdateChanged?.Invoke(); // her yanıtta (1.9.5): "güncel" yazısı tazelenir
                return result;
            }
            _latest = info;
            bool isAdmin = _services.IsAdministrator();
            bool hasSetup = info.Setup is not null && _localUpdates; // ağ yolundaki klasöre indirilmez: yalnız haber
            // Hizmet sessiz kuruyorsa (1.9.5): o kendi denetimini yapsın (dürtme), tepsi indirmez ve kendiliğinden kurmaz; "çıktı" balonu yok
            // (sonuç "güncellendi" balonuyla gelir)
            bool silent = ServiceOffers;
            if (silent && _services.ServiceRequest is { } nudge) _ = SendQuietly(nudge, "update-nudge", false);
            if (UpdateChecker.ShouldNotify(info, UserSettings.UpdateNotifiedVersion))
            {
                UserSettings.UpdateNotifiedVersion = info.Version.ToString(3);
                UserSettings.UpdateUrl = info.ReleasePage.ToString();
                if (UserSettings.UpdateNotify && !silent && UpdatePolicy.ShouldAnnounceFound(AutoInstall, hasSetup, isAdmin))
                    // Kullanıcı Ayarlar › Güncellemeler'de "haber ver"i açıkça istedi: "yalnız önemli"de de gösterilir (yoksa iki ayar çakışırdı)
                    Announce(WinText.U("Update.Available", info.Version.ToString(3), Branding.ProductName), requested: true);
            }
            UpdateChanged?.Invoke();
            if (silent) return result;
            bool held = UpdatePolicy.DeclinedRecently(info.Version, UserSettings.UpdateDeclinedVersion, UserSettings.UpdateDeclinedUtc, DateTime.UtcNow);
            if (UpdatePolicy.ShouldDownload(AutoInstall, hasSetup, isAdmin) && !held)
            {
                // Elle denetim indirmeyi beklemez (Ayarlar'daki düğme ve alt bağlantı hemen sonuç alır; indirme arkada sürer)
                if (trigger == UpdateTrigger.Manual) _ = DownloadAsync(info);
                else if (await DownloadAsync(info) is { } got)
                {
                    if (trigger == UpdateTrigger.Startup) await TryAutoInstallAsync(atStartup: true);
                    // Zamanlayıcı kurmaz (kurulum anı açılış ve ana pencere kapanışı), ama haber verir (1.9.1): yoksa tepsisi günlerce
                    // açık kalan yönetici indirilen sürümü hiç duymuyordu. Yanıtsız kalan açılış denetiminin yerine geçen yeniden deneme
                    // ve uyanış da (1.9.9)
                    else if (trigger is UpdateTrigger.Timer or UpdateTrigger.Retry or UpdateTrigger.Resume) AnnounceTimerReady(got);
                }
            }
            return result;
        }
        catch (Exception) { return none; } // güncelleme tepsiyi asla düşürmez
        finally { _checking--; }
    }

    /// <summary>
    /// Denetim yanıtsız kaldı (1.9.3): son denetim saati ilerlemez; nedeni günlüğe (aynı neden art arda bir kez) ve rapora (kurulu sürüm
    /// ve neden başına bir kez); kademeli olarak (<see cref="UpdatePolicy.RetryDelay"/>: 2 dk → 10 dk → 1 sa, 1.9.5) yeniden denenir
    /// (bildirim açıksa), o zamana dek öbür otomatik denetimler beklenir (elle denetim her zaman yapılır).
    /// </summary>
    private void CheckFailed(string? failure, Version current)
    {
        string reason = failure is { } f && CodePart().IsMatch(f) ? f : "Unknown";
        if (_lastFailure != reason)
        {
            _lastFailure = reason;
            _services.Log(WinText.T("Update.CheckFailed", reason));
        }
        UserSettings.UpdateFailedUtc = Now;
        _failures++;
        // Ağ hatası ancak art arda ikincide rapor edilir (1.9.9): açılıştan 10 sn sonra ağ çoğu zaman daha hazır değil, 2 dk sonra düzeliyor
        if (_failures > 1 || reason is not ("Network" or "Timeout")) ReportUpdate(current, "fail", "Check" + reason);
        _retryPending = true;
        _retryTimer?.Dispose();
        var timer = new UiTimer(_ui, UpdatePolicy.RetryDelay(_failures), _time);
        timer.Tick += async () =>
        {
            timer.Stop();
            if (_retryTimer != timer) return;
            _retryPending = false;
            await CheckAsync(UpdateTrigger.Retry);
        };
        _retryTimer = timer;
        timer.Start();
    }

    /// <summary>
    /// Son yanıtsız denetimden bu yana sıradaki yeniden deneme kademesi geçmedi (saat geri alınmışsa: geçti sayılır; yeni açılan tepside ilk
    /// kademe, 2 dk). Yeniden başlayan tepsi (dil, tasarım, çökme) yanıtsız kalan denetimi hemen yinelemesin: yanıtsız denetim son denetim
    /// saatini ilerletmediği için tek engel bu.
    /// </summary>
    private bool FailedRecently(DateTime? failedUtc, DateTime nowUtc) =>
        failedUtc is { } t && t <= nowUtc && nowUtc - t < UpdatePolicy.RetryDelay(_failures);

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9]{1,30}$")]
    private static partial System.Text.RegularExpressions.Regex CodePart();

    private static readonly Lock ReportedGate = new();
    private const int MaxReported = 20;

    /// <summary>
    /// Hizmet WinFsp yüzünden başlamıyor (1.9.5; <see cref="AppController.WinFspMissing"/>): tepsi kendi kuyruğuna bir
    /// <c>mount fail</c> olayı yazar (<c>code Unsupported</c>, <c>detail Mount.WinFspMissing</c>; şema değişmez) — hizmetin kuyruğu
    /// yalnız kanaldan çekilir, hizmet kapalıyken orada kalırdı; tepsinin kuyruğu hizmetsiz gider. Kurulu sürüm başına BİR kez (HKCU
    /// <c>WinFspReported</c>, işaret olaydan ÖNCE), yalnız raporlar açıkken (kapalıyken işaret de konmaz; 1.9.9: sorun sorulur).
    /// </summary>
    /// <param name="missing">false: WinFsp yerinde (ya da hizmet çalışıyor), bekleyen soru düşer.</param>
    public void ReportWinFspMissing(bool missing = true)
    {
        if (!missing)
        {
            Local.Held.Solved(WinFspScope, "mount");
            return;
        }
        if (!Local.Enabled)
        {
            if (Local.Held.After(0).All(p => p.Scope != WinFspScope)) Local.RecordProblem(WinFspEvent, WinFspScope, null);
            return;
        }
        string version = UpdateChecker.Normalize(_services.CurrentVersion()).ToString(3);
        lock (ReportedGate)
        {
            if (UserSettings.WinFspReported == version) return;
            UserSettings.WinFspReported = version;
        }
        Local.Record(WinFspEvent);
    }

    private const string WinFspScope = "winfsp";

    private static System.Text.Json.Nodes.JsonObject WinFspEvent() =>
        ReportEvents.Create("mount", "fail", "tray").WithCode(nameof(ApfsErrorCode.Unsupported)).WithDetail("Mount.WinFspMissing");

    /// <summary>
    /// Güncellemenin sonucu rapora (1.9.3, <c>update</c> olayı): <paramref name="version"/> (hedef sürüm; denetim hatasında kurulu sürüm)
    /// ve sonuç+kod başına BİR kez (HKCU <c>UpdateReported</c>), yalnız raporlar açıkken (kapalıyken işaret de konmaz: sonradan açılınca
    /// raporlanabilsin). Olayda sürüm olarak yalnız uygulamanın kendi sürümü gider.
    /// </summary>
    /// <param name="trigger">Kurulum denemesinin tetiği (1.9.5: <c>manual</c>/<c>auto</c>/<c>service</c>); denetim ve indirme olaylarında
    /// yok. Anahtara girer: aynı sonuç elle ve kendiliğinden ayrı ayrı bir kez.</param>
    private void ReportUpdate(Version version, string result, string? code = null, string? trigger = null)
    {
        if (!Local.Enabled)
        {
            // İzin yok: kurulum hatası sorulabilir (1.9.9); "raporlandı" işareti konmaz
            if (result == "fail") Local.RecordProblem(() => ReportEvents.Create("update", result, "tray").WithCode(code).WithTrigger(trigger), "update", null);
            return;
        }
        string key = $"{UpdateChecker.Normalize(version).ToString(3)}:{result}{(code is null ? "" : "." + code)}{(trigger is null ? "" : "@" + trigger)}";
        lock (ReportedGate)
        {
            var done = (UserSettings.UpdateReported ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (done.Contains(key, StringComparer.Ordinal)) return;
            done.Add(key);
            UserSettings.UpdateReported = string.Join(';', done.TakeLast(MaxReported));
        }
        Local.Record(() => ReportEvents.Create("update", result, "tray").WithCode(code).WithTrigger(trigger));
    }

    /// <summary>
    /// Sunucu "güncel" dedi: bildirilmiş daha yeni sürüm geri çekilmiş demektir. Alt bağlantı ve kayıt unutulur, elde doğrulanmış
    /// setup varsa bırakılır (geri çekilen sürüm kendiliğinden kurulmasın). Sunucu yanıt vermediyse çağrılmaz. Elle "Kur" ya da setup
    /// sürerken elde tutulan setup'a dokunulmaz (1.9.1): Kur onu başlatacak; bırakılırsa dosya doğrulandıktan sonra değiştirilebilirdi.
    /// </summary>
    private void ForgetWithdrawn(Version current)
    {
        _latest = null;
        if (_ready is { } r && !UpdateBusy)
        {
            _ready = null;
            r.Dispose();
        }
        if (Version.TryParse(UserSettings.UpdateNotifiedVersion, out var n) && UpdateChecker.Normalize(n) > UpdateChecker.Normalize(current))
        {
            UserSettings.UpdateNotifiedVersion = null;
            UserSettings.UpdateUrl = null;
            UpdateChanged?.Invoke();
        }
    }

    /// <summary>Elle "Kur" ya da bu tepsinin başlattığı setup sürüyor: elde tutulan setup'ı yalnız Kur'un kendisi değiştirebilir.</summary>
    private bool UpdateBusy => Updating || SetupRunning;

    /// <summary>
    /// Setup'ı indirir ve doğrular (önceden indirilmiş ve doğrulananı kullanır); aynı anda tek indirme. Başarısızlık günlüğe
    /// yazılır, null döner. Elle "Kur" ya da setup sürerken başka bir sürüm için elde tutulanı bırakmaz, null döner (1.9.1).
    /// </summary>
    public Task<DownloadedSetup?> DownloadAsync(UpdateInfo info) => DownloadAsync(info, owner: false);

    /// <param name="owner">Çağıran elle "Kur" akışı: elde tutulanı değiştirebilir.</param>
    private async Task<DownloadedSetup?> DownloadAsync(UpdateInfo info, bool owner)
    {
        if (info.Setup is null || !_localUpdates) return null;
        // Süren indirme bitene dek beklenir; aynı sürümü getirdiyse o kullanılır. Döngü: bekleyen ikinci çağıran, öncekinin başlattığı
        // yeni indirmeyi de bekler (önceden ikisi birden yeni indirme başlatabiliyordu)
        while (true)
        {
            if (_ready is { } r && UpdateChecker.Normalize(r.Version) == UpdateChecker.Normalize(info.Version) && r.IsOpen) return r;
            if (_download is not { } running) break;
            var got = await running;
            if (got is not null && UpdateChecker.Normalize(got.Version) == UpdateChecker.Normalize(info.Version) && got.IsOpen) return got;
        }
        if (UpdateBusy && !owner) return null;
        _ready?.Dispose();
        _ready = null;
        var report = new Progress<int>(p => { if (_download is not null) { DownloadPercent = p; UpdateChanged?.Invoke(); } });
        DownloadPercent = 0;
        UpdateChanged?.Invoke();
        _download = Task.Run(async () =>
        {
            using var downloader = _services.NewDownloader(_services.UpdatesDirectory);
            try { return VerifySignature(info, await downloader.DownloadAsync(info, report)); }
            catch (UpdateDownloadException e)
            {
                _services.Log(e.Message);
                if (e.Unverifiable)
                {
                    // Dosya Release'tekiyle tutmuyor (yanlış özet, boyut ya da sürüm): her denetimde ~40 MB yeniden indirilmesin
                    Decline(info.Version);
                    _services.Log(WinText.T("Update.Held", info.Version.ToString(3)));
                    ReportUpdate(info.Version, "fail", "Unverifiable");
                }
                return null;
            }
        });
        try
        {
            _ready = await _download;
            return _ready;
        }
        finally
        {
            _download = null;
            DownloadPercent = null;
            UpdateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Release notunda yayın imzası varsa (1.9.5, kullanıcı kararı 2026-12-11; 2026-12-12'den notta, <see cref="ReleaseSignature.FromReleaseNote"/>)
    /// tepsi de onu gömülü anahtarlarla, setup'ın AÇIK TUTULAN tutamağında doğrular: tutmazsa (GitHub hesabı ele geçmiş, anahtar yok) setup
    /// silinir, sürüm 24 saat bekletilir ve null döner — düğme yalnız Release sayfasını açar, izin penceresiyle de kurulmaz. İmzası olmayan
    /// (eski) yayında ya da anahtar gömülü değilken bugünkü yol.
    /// </summary>
    private DownloadedSetup? VerifySignature(UpdateInfo info, DownloadedSetup got)
    {
        var keys = _services.ReleaseKeys ?? ReleaseSignature.EmbeddedKeys;
        if (info.Setup?.Signature is not { } signature || !ReleaseSignature.HasKeys(keys)) return got;
        if (got.Check(s => ReleaseSignature.Verify(s, signature, keys))) return got;
        string path = got.Path;
        got.Dispose();
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _services.Log(WinText.T("Update.BadSignature", info.Version.ToString(3)));
        Decline(info.Version);
        ReportUpdate(info.Version, "fail", "BadSignature");
        return null;
    }

    /// <summary>
    /// Kendiliğinden kurulum koşulları tutuyorsa (<see cref="UpdatePolicy.ShouldAutoInstall"/>) setup'ı başlatır. Oturum açılışında
    /// takılı diskler salt okunursa (1.9.2) önce onlar zorlamadan çıkarılır; biri meşgulse kurulmaz, yalnız "hazır" haberi.
    /// </summary>
    private async Task TryAutoInstallAsync(bool atStartup)
    {
        // Elle "Kur" sürüyorsa kurulumu o sahiplenir (1.9.1): çıkardığı diskleri ret ya da hata olursa yalnız o geri bağlar. Hizmet sessiz
        // kuruyorsa (1.9.5) tepsi izin penceresiyle kurmaz
        if (_ready is not { } ready || SetupRunning || Updating || ServiceOffers) return;
        // Yalnız hâlâ bildirilen sürüm (sunucu sonradan "güncel" dediyse geri çekilmiştir)
        if (!Version.TryParse(UserSettings.UpdateNotifiedVersion, out var notified) || UpdateChecker.Normalize(notified) != UpdateChecker.Normalize(ready.Version)) return;
        int? disks = await _diskCount();
        bool readOnly = atStartup && disks > 0 && _disks is not null && await _disks.AllReadOnly() == true;
        if (Updating) return; // disk sorgusu sürerken elle Kur başladı
        var c = new UpdateInstallConditions(
            AutoInstall, _ready == ready, disks, _services.IsAdministrator(),
            UpdatePolicy.DeclinedRecently(ready.Version, UserSettings.UpdateDeclinedVersion, UserSettings.UpdateDeclinedUtc, DateTime.UtcNow),
            SetupRunning || _services.AnySetupRunning(), atStartup, readOnly);
        string version = ready.Version.ToString(3);
        if (UpdatePolicy.ShouldAnnounceReady(c))
        {
            AnnounceReady(version);
            ReportUpdate(ready.Version, "busy", "DiskAttached", "auto"); // kendiliğinden kurulumu yalnız takılı disk bekletiyor
        }
        if (!UpdatePolicy.ShouldAutoInstall(c)) return;
        if (WorkInProgress) // başka oturumdaki ya da komut satırındaki iş (1.9.9): kesilmez, yalnız haber
        {
            AnnounceReady(version);
            return;
        }
        if (!UpdatePolicy.ReleasesDisks(c))
        {
            AnnounceInstalling(version);
            StartSetup(ready, trigger: "auto");
            return;
        }
        // Çıkarmadan setup başlayana dek Updating (1.9.2): elle Kur başlamasın, dil/tasarım yeniden başlaması diskler çıkarılmışken
        // tepsiyi kapatmasın (setup başlayınca SetupRunning onu bekletir)
        Updating = true;
        UpdateChanged?.Invoke();
        try
        {
            if (!await _disks!.ReleaseIdle())
            {
                _services.Log(WinText.T("Update.DisksBusy", version));
                ReportUpdate(ready.Version, "busy", "DisksBusy", "auto");
                AnnounceReady(version); // açık dosya ya da çıkarılamayan disk: kurulum anı gelmedi, yalnız haber
                return;
            }
            // Bu arada kullanıcının elle başlattığı başka bir setup, bırakılan sürüm ya da başlayan bir iş
            if (_ready != ready || SetupRunning || _services.AnySetupRunning() || WorkInProgress)
            {
                await _disks.Restore();
                return;
            }
            AnnounceInstalling(version);
            if (!StartSetup(ready, _disks.Restore, "auto")) await _disks.Restore();
        }
        finally
        {
            Updating = false;
            UpdateChanged?.Invoke();
        }
    }

    /// <summary>"Güncelleniyor" balonu, sürüm başına bir kez.</summary>
    private void AnnounceInstalling(string version)
    {
        if (_announcedInstall == version) return;
        _announcedInstall = version;
        // Ayarlar › Bildirimler'den BAĞIMSIZ, "tamamen kapat"ta da (kullanıcı 2026-11-22 "Kalsın"): bildirimden çok hemen açılacak
        // Windows izin penceresinin açıklaması; habersiz izin penceresi şüphe uyandırır
        Balloon?.Invoke(WinText.U("Update.Installing", Branding.ProductName, version));
    }

    /// <summary>
    /// "Hazır" haberi, sürüm başına bir kez (HKCU <c>UpdateReady</c>). Yalnız haber (kullanıcı kararı 2026-11-23): kurulum anı
    /// değişmez; tık ana pencereyi açar (alt bağlantı ve Ayarlar'da Kur). "Yeni sürüm çıkınca haber ver"in sonucu → "yalnız önemli"de de.
    /// </summary>
    private void AnnounceReady(string version)
    {
        if (UserSettings.UpdateReadyAnnounced == version) return;
        UserSettings.UpdateReadyAnnounced = version;
        Announce(WinText.U("Update.Ready", Branding.ProductName, version), requested: true);
    }

    /// <summary>
    /// 6 saatlik denetimin indirdiği sürüm (1.9.1): kurulmaz, kendiliğinden kurulumun öbür koşulları tutuyorsa (disk sayısı hariç:
    /// şimdi kurulmayacak) "hazır" haberi verilir. Yalnız hâlâ bildirilen sürüm, Kur ya da setup sürmüyorken.
    /// </summary>
    private void AnnounceTimerReady(DownloadedSetup ready)
    {
        if (UpdateBusy || _ready != ready) return;
        if (!Version.TryParse(UserSettings.UpdateNotifiedVersion, out var notified) || UpdateChecker.Normalize(notified) != UpdateChecker.Normalize(ready.Version)) return;
        var c = new UpdateInstallConditions(AutoInstall, true, null, _services.IsAdministrator(),
            UpdatePolicy.DeclinedRecently(ready.Version, UserSettings.UpdateDeclinedVersion, UserSettings.UpdateDeclinedUtc, DateTime.UtcNow),
            _services.AnySetupRunning());
        if (UpdatePolicy.ShouldAnnounceTimerReady(c)) AnnounceReady(ready.Version.ToString(3));
    }

    /// <summary>
    /// Doğrulanmış setup'ı sessiz kurulum kipinde başlatır (<c>runas</c> yok: Inno izni kendisi ister) ve izler. Setup tepsiyi
    /// kapatır; tepsi hâlâ yaşarken setup sıfırdan farklı kodla biterse (izin verilmedi, hata) o sürüm 24 saat kendiliğinden
    /// önerilmez ve <paramref name="afterFailure"/> çalışır (elle güncellemenin çıkardığı diskler yeniden bağlansın). Aynı anda tek
    /// setup (başka oturumdaki dahil). Başlatılamazsa false (<paramref name="afterFailure"/> çağıranın işi).
    /// </summary>
    /// <param name="trigger">Kim başlattı (1.9.5): <c>manual</c> (düğme) ya da <c>auto</c>; olaylara gider ve setup tepsiyi kapatacağı
    /// için HKCU <c>UpdateTrigger</c>'a yazılır (yeni tepsinin <c>--updated</c> olayı için).</param>
    public bool StartSetup(DownloadedSetup setup, Func<Task>? afterFailure = null, string trigger = "manual")
    {
        if (SetupRunning || _services.AnySetupRunning()) return false;
        string version = setup.Version.ToString(3);
        UserSettings.UpdateTrigger = trigger;
        System.Diagnostics.Process? process;
        try
        {
            process = _services.StartProcess(setup.Path, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /HASHIDOUPDATE=1");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            _services.Log(WinText.T("Update.StartFailed", version, e.Message));
            Decline(setup.Version);
            ReportUpdate(setup.Version, "fail", "StartFailed", trigger);
            return false;
        }
        if (process is null) return false;
        _services.Log(WinText.T("Update.Started", version));
        SetupRunning = true;
        UpdateChanged?.Invoke();
        _ = WatchSetupAsync(process, setup, afterFailure, trigger);
        return true;
    }

    private async Task WatchSetupAsync(System.Diagnostics.Process process, DownloadedSetup setup, Func<Task>? afterFailure, string trigger)
    {
        bool failed = false;
        try
        {
            await process.WaitForExitAsync();
            int code = process.ExitCode;
            if (code != 0)
            {
                // Başarılı kurulumda tepsi buraya gelmeden kapatılır (PrepareToInstall); yaşıyorsak kurulum olmadı
                _services.Log(WinText.T("Update.Declined", setup.Version.ToString(3), code));
                Decline(setup.Version);
                // Inno çıkış 2: kullanıcı izin vermedi ya da vazgeçti; başkası kurulum hatası (negatif kod işaretsiz yazılır: şema deseni)
                ReportUpdate(setup.Version, code == 2 ? "refused" : "fail", "SetupExit" + ((uint)code).ToString(System.Globalization.CultureInfo.InvariantCulture), trigger);
                failed = true;
            }
            // Elle güncellemenin çıkardığı diskler SetupRunning düşmeden geri bağlanır (1.9.1): bekleyen dil/tasarım yeniden
            // başlaması "setup bitti" olayıyla tetiklenip geri bağlamayı kesmesin
            if (failed && afterFailure is not null) await afterFailure();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            process.Dispose();
            SetupRunning = false;
            if (_ready == setup) _ready = null;
            setup.Dispose(); // tutamak bırakılır; dosya klasörde kalır, yeniden indirmeden doğrulanıp kullanılabilir
            UpdateChanged?.Invoke();
        }
    }

    /// <summary>Sürüm 24 saat kendiliğinden indirilmez/kurulmaz: setup reddedildi, uygulanamadı ya da doğrulanamadı.</summary>
    private static void Decline(Version version)
    {
        UserSettings.UpdateDeclinedVersion = version.ToString(3);
        UserSettings.UpdateDeclinedUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// <c>--updated</c>: kurulu sürüm indirilen sürüme ulaştıysa tek balon "güncellendi"; ulaşmadıysa (kurulum yarım kaldı) o sürüm
    /// 24 saat kendiliğinden önerilmez (yoksa her açılışta yeniden denenip izin isterdi).
    /// </summary>
    /// <param name="byService">Tepsiyi hizmetin sessiz kurulumu açtı (<c>--updated=service</c>, 1.9.5): olayın tetiği <c>service</c>.</param>
    private void ReportUpdated(Version current, bool byService)
    {
        // Tetik (1.9.5): sessiz yolda hizmet; izin penceresi yolunda kurulumu başlatan tepsinin HKCU'ya bıraktığı (bir kez okunur)
        string? trigger = byService ? "service" : UserSettings.UpdateTrigger;
        UserSettings.UpdateTrigger = null;
        if (Version.TryParse(UserSettings.UpdateNotifiedVersion, out var notified) && UpdateChecker.Normalize(notified) is var target
            && UpdateChecker.Normalize(current) < target)
        {
            _services.Log(WinText.T("Update.NotApplied", target.ToString(3), current.ToString(3)));
            Decline(target);
            ReportUpdate(target, "fail", "NotApplied", trigger);
            return;
        }
        ReportUpdate(current, "ok", trigger: trigger);
        _ui.Post(_ => Announce(WinText.U("Update.Updated", Branding.ProductName, current.ToString(3)), requested: true), null);
    }

    /// <summary>
    /// Güncelleme balonu, Ayarlar › Bildirimler'e göre (<see cref="TrayModel.ShowsNotice"/>): ikisi de kullanıcının istediği şey ("yeni
    /// sürüm var" yalnız "Yeni sürüm çıkınca haber ver" açıkken gelir; "kuruldu" açtığı kendiliğinden kurulumun sonucu) → "yalnız
    /// önemli"de gösterilir, "tamamen kapat"ta gösterilmez (ana penceredeki bağlantı yine sunar). "Kuruluyor" buradan GEÇMEZ (yukarıda).
    /// </summary>
    private void Announce(string text, bool requested)
    {
        if (TrayModel.ShowsNotice(UserSettings.Notifications, NoticeLevel.Info, requested)) Balloon?.Invoke(text);
    }

    // ---------------- Şimdi güncelle (1.8.0; winuiPlan P1'de MainForm'dan taşındı; 1.9.5'ten beri ana penceredeki düğme) ----------------

    /// <summary>
    /// Ana penceredeki "Güncellemeyi yükle" düğmesi (1.9.5; önce alt bağlantı) ve Ayarlar › Güncellemeler'deki "Kur" (1.8.0; 1.9.0'dan beri sıra indir → çıkar): önce TAZE denetim (yeniden
    /// açılan tepside setup bilgisi bilinmez) → doğrulanabilir setup varsa onay (1.9.5'ten beri yalnız takılı disk varken) → hazır değilse indirilir (bağlantıda yüzde; diskler bu
    /// sırada kullanılabilir kalır) → her takılı disk "Güvenle çıkar" akışıyla çıkarılır (biri çıkarılamaz ya da vazgeçilirse
    /// güncelleme iptal) → hizmete TAZE sorulur: arada takılan disk de çıkarılır, yine kalırsa iptal → setup başlar (izni Windows
    /// sorar). İptalde, setup başlamazsa ya da izin verilmezse bu akışın çıkardığı diskler yeniden taranıp bağlanır. Setup bilgisi
    /// yoksa, denetlenemezse (hizmette hazır setup da yoksa) ya da indirilemezse Release sayfası açılır. Sürerken ya da setup çalışırken yeni tıklama yok sayılır.
    /// </summary>
    /// <param name="owner">Bağlantının penceresi (onay ve çıkarma kutularının sahibi).</param>
    public async Task UpdateNowAsync(AppController app, object? owner)
    {
        if (Updating || SetupRunning) return;
        if (app.Recovering) // kurulum tepsiyi ve hizmeti kapatırdı (1.9.8)
        {
            await AppController.ModalAsync(() => _host.InformAsync(owner, null, WinText.U("Recovery.UpdateBlocked"), InformIcon.Info));
            return;
        }
        Updating = true;
        UpdateChanged?.Invoke();
        try
        {
            var known = AvailableUpdate;
            var result = await CheckNowAsync();
            var info = result.Update;
            // Hizmet sessiz yolu sunuyorsa (1.9.5, P3.6) önce o; kurulum başlamazsa (hizmet vazgeçti, ağına ulaşamıyor) bugünkü UAC'li yol.
            // Bu denetim yanıtsız kaldıysa da, hizmetin elinde doğrulanmış setup varsa (1.9.9): kurmak için ağ gerekmez
            bool readyAnyway = !result.Answered && _serviceUpdate?.Invoke() is { Phase: ServiceUpdateStatus.Ready };
            if ((info is not null || readyAnyway) && ServiceOffers && await ServiceInstallAsync(app, owner)) return;
            if (info?.Setup is null || !_localUpdates) // setup bilgisi yok ya da indirme klasörü ağ yolunda: Release sayfası
            {
                if (result.Answered && info is null) return; // sunucu "güncel" dedi: sürüm geri çekilmiş, bağlantı kalktı (sayfası yok)
                if ((info?.ReleasePage ?? known?.ReleasePage) is { } page) _services.OpenPage(page);
                return;
            }
            string version = info.Version.ToString(3);
            // Onay yalnız takılı disk varken (1.9.5, P2.1): disk yoksa "Güncellemeyi yükle" doğrudan kurar (izni yine Windows sorar)
            if (!await ConfirmUpdateAsync(app, owner, version, WinText.U("Update.ConfirmText"))) return;
            var setup = await DownloadAsync(info, owner: true);
            if (setup is null)
            {
                _services.OpenPage(info.ReleasePage);
                return;
            }
            // Kurulumdan hemen önce: indirme ve çıkarma sürerken takılan disk de (yanıt yoksa hizmet kapalı: setup onu da kurar)
            var (ejectedAll, ejected) = await EjectAllAsync(app, owner);
            if (!ejectedAll) return;
            Func<Task>? restore = ejected ? app.RestoreDisksAsync : null;
            // Tutamak kapandıysa (dosya doğrulandıktan sonra değişmiş olabilir) yeniden doğrulanır (1.9.1)
            if (!setup.IsOpen)
            {
                if (await DownloadAsync(info, owner: true) is not { } fresh)
                {
                    if (restore is not null) await restore();
                    _services.OpenPage(info.ReleasePage);
                    return;
                }
                setup = fresh;
            }
            if (WorkInProgress) // çıkarma sürerken başladı; geri bağlamadan ÖNCE okunur (o, kendi görüntülerimizi açıp işareti geri koyar)
            {
                if (restore is not null) await restore();
                await InformWorkInProgressAsync(owner);
                return;
            }
            if (!StartSetup(setup, restore))
            {
                if (SetupRunning) return; // arada kendiliğinden kurulum başladı: diskler onunla kalır, sayfa açılmaz
                if (restore is not null) await restore();
                _services.OpenPage(info.ReleasePage);
            }
        }
        finally
        {
            Updating = false;
            UpdateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Düğmenin hizmet yolu (1.9.5, P3.6; sıra 1.9.0 kuralıyla aynı, <c>raporlama.md</c>): hizmeti dürt → hizmet setup'ı indirip doğrulayana
    /// dek bekle (düğmede yüzde; diskler bu sırada kullanılır) → disk varsa onay + çıkarma → <c>update-install</c> (koşulları hizmet yine
    /// tartar; setup hizmetin kimliğiyle başlar, izin penceresi yok). true: iş bitti (kurulum başladı ya da kullanıcı vazgeçti); false:
    /// hizmet bu sürümü kuramıyor ya da beklemede kaldı — çağıran UAC'li yola geçer (çıkarılan diskler geri bağlandı).
    /// </summary>
    private async Task<bool> ServiceInstallAsync(AppController app, object? owner)
    {
        if (_services.ServiceRequest is not { } send) return false;
        if (await SendQuietly(send, "update-nudge", false) is null) return false;
        var started = Now;
        try
        {
            while (true)
            {
                await app.PollAsync();
                var s = _serviceUpdate?.Invoke();
                if (s is null || !s.Offers || s.Phase == ServiceUpdateStatus.Waiting) return false; // ağına ulaşamıyor/kuramıyor: UAC'li yol
                if (s.Phase == ServiceUpdateStatus.Installing) return true;
                if (s.Phase == ServiceUpdateStatus.Ready) break;
                // Hizmet sürümü henüz bilmiyor (son denetimi 10 dk'dan yeni, dürtme yok sayıldı): uzun bekletmeden UAC'li yol
                if (s.Phase == ServiceUpdateStatus.Idle && Now - started > ServiceIdleWait) return false;
                if (Now - started > ServiceDownloadWait) return false;
                int? percent = s.Phase == ServiceUpdateStatus.Downloading ? s.Percent ?? 0 : null;
                if (percent != DownloadPercent)
                {
                    DownloadPercent = percent;
                    UpdateChanged?.Invoke();
                }
                await Task.Delay(TimeSpan.FromSeconds(1), _time);
            }
        }
        finally
        {
            if (DownloadPercent is not null)
            {
                DownloadPercent = null;
                UpdateChanged?.Invoke();
            }
        }
        string version = _serviceUpdate?.Invoke()?.Version ?? "";
        if (!await ConfirmUpdateAsync(app, owner, version, WinText.U("Update.ConfirmTextService"))) return true; // izin penceresi yok
        var (ok, ejected) = await EjectAllAsync(app, owner);
        if (!ok) return true; // vazgeçildi ya da çıkarılamadı (çıkarılanlar geri bağlandı)
        var answer = await SendQuietly(send, "update-install", false);
        if (answer is { Ok: true })
        {
            _services.Log(WinText.T("Update.ServiceInstalling", version, "manual"));
            UpdateChanged?.Invoke();
            return true; // setup tepsiyi kapatır; hizmet açılınca "güncellendi"yle yeniden açar
        }
        // Hizmet süren iş yüzünden reddettiyse izin pencereli yol da onu öldürürdü (1.9.9). Geri bağlamadan ÖNCE okunur: o, kendi
        // görüntülerimizi yeniden açıp işareti geri koyar
        bool working = WorkInProgress;
        if (ejected) await app.RestoreDisksAsync();
        if (working) await InformWorkInProgressAsync(owner);
        return working;
    }

    /// <summary>Bu bilgisayarda birinin, kurulumun öldüreceği süren bir işi var (<see cref="UpdateServices.WorkInProgress"/>).</summary>
    private bool WorkInProgress => _services.WorkInProgress?.Invoke() == true;

    private Task InformWorkInProgressAsync(object? owner) =>
        AppController.ModalAsync(() => _host.InformAsync(owner, null, WinText.U("Update.WorkInProgress"), InformIcon.Info));

    /// <summary>Düğmede hizmet sürümü bilmiyorken (boşta) en çok bu kadar beklenir.</summary>
    public static readonly TimeSpan ServiceIdleWait = TimeSpan.FromSeconds(20);

    /// <summary>Düğmede hizmetin indirmesi en çok bu kadar beklenir.</summary>
    public static readonly TimeSpan ServiceDownloadWait = TimeSpan.FromMinutes(15);

    /// <summary>Kurulum onayı: yalnız takılı disk ya da açık disk görüntüsü varken sorulur; görüntüler de kapanacaksa söyler.</summary>
    private async Task<bool> ConfirmUpdateAsync(AppController app, object? owner, string version, string text)
    {
        bool disks = app.Status?.Disks is { Count: > 0 };
        if (!disks && app.Images.Count == 0) return true;
        string images = app.Images.Count > 0 ? WinText.U("Update.ConfirmImages") : "";
        text = !disks ? images : images.Length > 0 ? text + "\n\n" + images : text;
        return await AppController.ModalAsync(() => _host.ConfirmAsync(owner, WinText.U("Update.ConfirmHeading", Branding.ProductName, version), text,
            WinText.U("Action.Install"), ConfirmTone.Caution));
    }

    /// <summary>
    /// Açık disk görüntülerini kapatır, sonra her takılı diski "Güvenle çıkar" akışıyla çıkarır; indirme/çıkarma sürerken takılan disk de (bir tur daha). Biri çıkarılamaz ya da
    /// vazgeçilirse çıkarılanlar geri bağlanır, Ok false. Görüntüler kapanınca hâlâ süren bir iş varsa (1.9.9; başka oturum, komut satırı) hiçbir
    /// disk çıkarılmadan durur ve söyler: Windows çıkarılmış harici diski kendiliğinden geri getirmez. Hizmet yanıt vermiyorsa disk yok sayılır (setup onu da kurar).
    /// </summary>
    private async Task<(bool Ok, bool Ejected)> EjectAllAsync(AppController app, object? owner)
    {
        bool ejected = app.Images.Count > 0;
        if (ejected && !await app.CloseImagesForUpdateAsync(owner))
        {
            await app.RestoreDisksAsync();
            return (false, true);
        }
        if (WorkInProgress)
        {
            await InformWorkInProgressAsync(owner); // önce neden: parolalı görüntü yeniden açılırken parola sorar
            if (ejected) await app.RestoreDisksAsync();
            return (false, ejected);
        }
        for (int round = 0; ; round++)
        {
            foreach (var d in app.Status?.Disks.ToList() ?? [])
            {
                if (!await app.EjectAsync(d, owner))
                {
                    if (ejected) await app.RestoreDisksAsync();
                    return (false, ejected);
                }
                ejected = true;
            }
            if (await _diskCount() is not > 0) return (true, ejected);
            if (round == 1)
            {
                if (ejected) await app.RestoreDisksAsync();
                return (false, ejected);
            }
            await app.PollAsync();
        }
    }

    public void Dispose()
    {
        _startupTimer.Dispose();
        _periodicTimer.Dispose();
        _resumeTimer.Dispose();
        _retryTimer?.Dispose();
        _ready?.Dispose();
        _client?.Dispose();
    }
}
