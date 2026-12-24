using System.Text.Json;
using System.Text.Json.Nodes;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows;

/// <summary>
/// <see cref="ServiceUpdater"/>'ın dış dünyası (testte sahte). Gerçeği hizmetin <c>Program.cs</c>'inde (<c>MountManager</c>, HKLM,
/// <see cref="DetachedProcess"/>).
/// </summary>
/// <param name="UpdatesDirectory">İndirme klasörü (kurulu hizmette <c>ProgramData\Hashido\updates</c>: yalnız SYSTEM + Yöneticiler).</param>
/// <param name="Api">Son Release adresi (kurulu hizmette her zaman <see cref="UpdateChecker.DefaultApi"/>).</param>
/// <param name="Keys">Yayın imzasının açık anahtarları (ürün: <see cref="ReleaseSignature.EmbeddedKeys"/>).</param>
/// <param name="DiskState">Disklerin o anki durumu.</param>
/// <param name="StartSetup">Setup'ı hizmetten bağımsız yaşayan süreç olarak başlatır (yol, argümanlar); başlatılamazsa istisna.</param>
/// <param name="WritePending">HKLM <c>UpdatePending</c> izini yazar (null: siler).</param>
/// <param name="AnySetupRunning">Bir Hashido setup'ı çalışıyor mu (mutex).</param>
/// <param name="Rescan">Kurulum olmadı: diskleri yeniden tara.</param>
/// <param name="Handler">Testte sahte HTTP; null = gerçek.</param>
/// <param name="PrepareHandover">1.9.5: setup'tan hemen önce kilidi açık birimlerin anahtarlarını bellekte devir bölümüne yazar (iz anı
/// verilir: ad ondan türer, <see cref="KeyHandover.NameFor"/>); anahtar yoksa null. Bölüm setup sürecine verilir, sonra bu tanıtıcı kapanır.</param>
public sealed record ServiceUpdateHost(
    string UpdatesDirectory,
    Uri Api,
    IReadOnlyList<string> Keys,
    Func<Version> CurrentVersion,
    Func<DateTime> UtcNow,
    Func<ServiceDiskState> DiskState,
    Func<string, string, (SafeProcessHandle Process, int Id)> StartSetup,
    Action<string?> WritePending,
    Func<bool> AnySetupRunning,
    Func<Task> Rescan,
    Action<string> Log,
    ReportRecorder? Reports,
    HttpMessageHandler? Handler = null,
    Func<DateTime, KeyHandover.Section?>? PrepareHandover = null)
{
    /// <summary>
    /// Gerçek saat: DUVAR saati (UTC). Hizmetin süre ölçümleri tekdüze saatle yapılır; burada istisna, çünkü bekletme (24 sa) ve kurulum
    /// izi (30 dk) hizmet ve bilgisayar yeniden başlasa da geçerli kalmalı (<c>state.json</c>, HKLM; <see cref="TrayRestart"/>'taki kayıt yaşı
    /// gibi). Saat geri alınırsa denetim hemen yapılır, bekletme en çok 24 sa sayılır (<c>IsHeld</c>), iz ileri tarihliyse yok sayılır; ileri
    /// alınırsa denetim erken gelir (zararsız) ve "pencere açık" penceresi kısalır (tepsi 2 sn'de bir tazeler).
    /// </summary>
    public static DateTime WallClock() => DateTime.UtcNow;
}

/// <summary>
/// Hizmetin sessiz güncellemesi (1.9.5, surum195Plan P3.3–P3.5). İstemciden HİÇBİR veri almaz (yol, adres, sürüm, özet): kendi
/// denetimini <see cref="UpdateChecker"/> ile yapar, setup'ı yalnız SYSTEM + Yöneticiler'e açık klasöre indirir ve doğrulama
/// sırası boyut → SHA-256 (API <c>digest</c>) → ProductVersion = etiket (<see cref="UpdateDownloader"/>) → yayın imzası (gömülü anahtar,
/// <see cref="ReleaseSignature"/>; aynı yazmaya kapalı tutamakta) → sürüm &gt; kurulu (<see cref="UpdateChecker.QueryAsync"/>). Kurulum
/// kararı <see cref="ServiceUpdatePolicy.ShouldInstall"/>; setup <c>/HASHIDOUPDATE=2</c> ile, hizmetten bağımsız süreç olarak başlar.
/// Bütün iş kendi uzun ömürlü döngüsünde (<see cref="Start"/>; kanal isteğinin bağlamı ve kimliği TAŞINMAZ — 🔴 <c>mimari.md</c>):
/// istekler yalnız işaret verir. Durum <see cref="Status"/> ile "status" yanıtına gider.
/// </summary>
public sealed class ServiceUpdater : IDisposable
{
    private readonly ServiceUpdateHost _host;
    private readonly Lock _sync = new();
    // En çok bir bekleyen işaret: istek yağdıran istemci döngüyü art arda koşturamasın
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    // Döngünün kendi durumu (yalnız döngü yazar; Status kilitle okur)
    private string _phase = ServiceUpdateStatus.Idle;
    private Version? _version;
    private int? _percent;
    private string? _reason;
    private DownloadedSetup? _ready;
    private SafeProcessHandle? _setup;
    private DateTime _nextCheck;
    private DateTime _lastCheckAttempt = DateTime.MinValue;
    private int _checkFailures;
    // Düşen indirmeler ayrı sayılır (1.9.9): API her seferinde yanıt verdiği için ortak sayaç hep 1'de kalıyor, setup 2 dakikada bir baştan
    // iniyordu. Yalnız yeni sürümde ya da doğrulanmış setup'ta sıfırlanır.
    private int _downloadFailures;
    private Version? _downloadVersion;
    private string? _lastLogged;

    // İsteklerin işaretleri (_sync altında)
    private bool _nudged;
    private DateTime _uiActiveUntil = DateTime.MinValue;
    private TaskCompletionSource<bool>? _installRequest;
    private uint? _installSession;
    private bool _enabled;

    public ServiceUpdater(ServiceUpdateHost host)
    {
        _host = host;
        _enabled = LoadConfig();
        _nextCheck = host.UtcNow() + ServiceUpdatePolicy.FirstCheckDelay;
    }

    private string ConfigPath => Path.Combine(_host.UpdatesDirectory, "config.json");
    private string StatePath => Path.Combine(_host.UpdatesDirectory, "state.json");
    private string SetupLogPath => Path.Combine(_host.UpdatesDirectory, "setup.log");

    /// <summary>Döngüyü başlatır (bağlam akışı kesilir: çağıranın dili/kimliği taşınmaz).</summary>
    public void Start()
    {
        using (ExecutionContext.SuppressFlow())
            _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try { UpdateDownloader.CleanUp(_host.UpdatesDirectory, _host.CurrentVersion()); }
        catch (Exception e) { _host.Log(WinText.T("Update.CleanUpFailed", e.GetType().Name, e.Message)); }
        while (!ct.IsCancellationRequested)
        {
            try { await StepAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { AfterError(e); } // döngü hiç durmaz
            var wait = _setup is not null ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(15);
            try { await _signal.WaitAsync(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private DateTime _lastErrorLog = DateTime.MinValue;
    private string? _lastError;

    /// <summary>
    /// Adımda beklenmeyen hata: süren indirme "bekliyor"a döner (elde tutamak kalmaz), günlüğe aynı hata en çok 10 dk'da bir.
    /// </summary>
    private void AfterError(Exception e)
    {
        if (_phase == ServiceUpdateStatus.Downloading) DownloadFailed(_version, "Error");
        string line = WinText.T("Update.ServiceError", e.GetType().Name, e.Message);
        var now = _host.UtcNow();
        if (line == _lastError && now - _lastErrorLog < TimeSpan.FromMinutes(10)) return;
        _lastError = line;
        _lastErrorLog = now;
        _host.Log(line);
    }

    /// <summary>
    /// İndirme düştü (1.9.9): 2 dk, sonra 10 dk beklenir; üçüncüden sonra iş tepsiye bırakılır (<c>unavailable</c>) ve 6 saatte bir denenir
    /// (saatte bir, tarifeli hatta günde 1 GB'ı aşardı). Bekleme denemenin bittiği andan sayılır.
    /// </summary>
    private void DownloadFailed(Version? v, string reason)
    {
        _downloadFailures++;
        bool giveUp = _downloadFailures >= ServiceUpdatePolicy.MaxFailures;
        _nextCheck = _host.UtcNow() + (giveUp ? ServiceUpdatePolicy.CheckInterval : UpdatePolicy.RetryDelay(_downloadFailures));
        Set(giveUp ? ServiceUpdateStatus.Unavailable : ServiceUpdateStatus.Waiting, v, reason: reason);
    }

    /// <summary>Yanıt ya da setup bilgisi alınamadı: kademeli yeniden deneme; üçüncüden sonra (ya da indirme zaten bırakıldıysa) iş tepside.</summary>
    private void CheckUnanswered(Version? v, DateTime now, string reason)
    {
        _checkFailures++;
        _nextCheck = now + UpdatePolicy.RetryDelay(_checkFailures);
        // Elde doğrulanmış setup varsa o kalır (bu çalışmada API yanıtıyla doğrulandı)
        if (_ready is not null) return;
        bool giveUp = Math.Max(_checkFailures, _downloadFailures) >= ServiceUpdatePolicy.MaxFailures;
        Set(giveUp ? ServiceUpdateStatus.Unavailable : ServiceUpdateStatus.Waiting, v, reason: reason);
    }

    /// <summary>Döngüyü uyandırır (bekleyen işaret varsa yenisi eklenmez).</summary>
    private void Signal()
    {
        try { _signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Durum ("status" yanıtı).</summary>
    public ServiceUpdateStatus Status()
    {
        lock (_sync) return new ServiceUpdateStatus(_version?.ToString(3), _phase, _percent, _reason);
    }

    /// <summary>Tepsi "pencere/kutu açık" dedi (<c>status</c> + <c>UiActive</c>).</summary>
    public void NoteUiActive()
    {
        lock (_sync) _uiActiveUntil = _host.UtcNow() + ServiceUpdatePolicy.UiActiveWindow;
    }

    /// <summary>"update-nudge": son denetimden <see cref="ServiceUpdatePolicy.NudgeInterval"/> geçtiyse bir denetim (yoksa yok sayılır).</summary>
    public void Nudge()
    {
        lock (_sync) _nudged = true;
        Signal();
    }

    /// <summary>
    /// "update-config" (yalnız yönetici arayan; denetimi çağıran yapar): seçim kaydedilir, son yönetici seçimi geçerli. Kapatınca elde
    /// tutulan setup bırakılır, GitHub'a sorulmaz.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        bool changed;
        lock (_sync)
        {
            changed = _enabled != enabled;
            _enabled = enabled;
        }
        if (!changed) return;
        SaveConfig(enabled);
        _host.Log(enabled ? WinText.T("Update.ServiceEnabled") : WinText.T("Update.ServiceDisabled"));
        Signal();
    }

    public bool Enabled { get { lock (_sync) return _enabled; } }

    /// <summary>
    /// "update-install" (kullanıcı düğmeye bastı): hazır setup varsa döngü koşulları (ui/5 dk hariç) yeniden tartar ve kurar. Kurulum
    /// başladıysa true; hazır değilse, koşul tutmazsa ya da <paramref name="timeout"/> içinde karar çıkmazsa false.
    /// </summary>
    /// <param name="session">İsteyenin oturumu (hizmet kanaldan okur): kurulumdan sonra o oturumun tepsisi pencereyle açılır.</param>
    public async Task<bool> RequestInstallAsync(uint? session, TimeSpan timeout)
    {
        TaskCompletionSource<bool> tcs;
        lock (_sync)
        {
            if (_phase != ServiceUpdateStatus.Ready) return false;
            // Süren istek varsa ona katılır (ilk isteyenin oturumu kalır)
            if (_installRequest is null)
            {
                _installRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _installSession = session is 0 ? null : session;
            }
            tcs = _installRequest;
        }
        Signal();
        try { return await tcs.Task.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // Süresi dolan istek geride kalmaz: döngü sonradan onu "kullanıcı istedi" sayıp pencere/disk kuralını aşmasın
            lock (_sync)
                if (_installRequest == tcs)
                {
                    _installRequest = null;
                    _installSession = null;
                }
            tcs.TrySetResult(false);
            return await tcs.Task.ConfigureAwait(false);
        }
    }

    // ---------------- Döngünün bir adımı (testler doğrudan çağırır) ----------------

    internal async Task StepAsync(CancellationToken ct = default)
    {
        var now = _host.UtcNow();
        bool enabled, nudged;
        lock (_sync)
        {
            enabled = _enabled;
            nudged = _nudged;
            _nudged = false;
        }
        if (_setup is not null)
        {
            WatchSetup(now);
            CompleteInstallRequest(false);
            return;
        }
        if (!enabled)
        {
            DropReady();
            Set(ServiceUpdateStatus.Off, null);
            CompleteInstallRequest(false);
            return;
        }
        if (!ReleaseSignature.HasKeys(_host.Keys))
        {
            // Anahtar yok: hiçbir setup doğrulanamaz, GitHub'a da sorulmaz (tepsi kendi yolunu kullanır)
            Set(ServiceUpdateStatus.Unavailable, null, reason: "NoKey");
            CompleteInstallRequest(false);
            return;
        }
        // Dürtme yanıtsız denetimden sonraki yeniden deneme kademesini de bekler (düşen indirme her dürtmede baştan inmesin)
        bool nudgeDue = nudged && now - _lastCheckAttempt >= ServiceUpdatePolicy.NudgeInterval
            && ((_checkFailures == 0 && _downloadFailures == 0) || now >= _nextCheck);
        // Yeniden açıldı (1.9.9): sıradaki denetim 6 saat sonra olabilir, o zamana dek "kapalı" kalmasın. Evre denetimden ÖNCE değişir:
        // denetim hata verirse her adımda yeniden sorulmasın
        bool reenabled = _phase == ServiceUpdateStatus.Off;
        if (reenabled) Set(ServiceUpdateStatus.Idle, null);
        if (now >= _nextCheck || nudgeDue || reenabled || now < _lastCheckAttempt) await CheckAsync(now, ct).ConfigureAwait(false);
        TryInstall(_host.UtcNow());
    }

    private async Task CheckAsync(DateTime now, CancellationToken ct)
    {
        _lastCheckAttempt = now;
        var current = _host.CurrentVersion();
        UpdateCheckResult result;
        using (var checker = new UpdateChecker(_host.Api, handler: _host.Handler is { } h ? new NonDisposing(h) : null, log: _host.Log))
            result = await checker.QueryAsync(current, ct).ConfigureAwait(false);
        if (!result.Answered)
        {
            LogOnce(WinText.T("Update.CheckFailed", result.Failure ?? "Unknown"));
            CheckUnanswered(_version, now, "Check" + (result.Failure ?? "Unknown"));
            return;
        }
        int unanswered = _checkFailures;
        _checkFailures = 0;
        _lastLogged = null;
        _nextCheck = now + ServiceUpdatePolicy.CheckInterval;
        if (result.Update is not { } info)
        {
            DropReady(); // sunucu "güncel": bilinen daha yeni sürüm geri çekilmiş, kurulmaz
            Set(ServiceUpdateStatus.Idle, null);
            return;
        }
        var v = UpdateChecker.Normalize(info.Version);
        if (_ready is { } r && UpdateChecker.Normalize(r.Version) == v && r.IsOpen)
        {
            Set(ServiceUpdateStatus.Ready, v);
            return;
        }
        DropReady();
        if (_downloadVersion != v) (_downloadVersion, _downloadFailures) = (v, 0);
        var state = LoadState();
        if (state.IsFor(v) && state.Failures >= ServiceUpdatePolicy.MaxFailures)
        {
            Set(ServiceUpdateStatus.Unavailable, v, reason: "TooManyFailures");
            return;
        }
        if (state.IsHeld(v, now))
        {
            Set(ServiceUpdateStatus.Unavailable, v, reason: "Held");
            return;
        }
        if (info.Setup is not { } setup)
        {
            if (result.RateLimited) // GitHub'ın saatlik sınırı (1.9.9): setup bilgisi birazdan gelir, 6 saat beklenmez
            {
                _checkFailures = unanswered;
                CheckUnanswered(v, now, "RateLimited");
                return;
            }
            Set(ServiceUpdateStatus.Unavailable, v, reason: "NoSetup");
            return;
        }
        if (setup.Signature is not { } signature)
        {
            LogOnce(WinText.T("Update.NoSignature", v.ToString(3)));
            Set(ServiceUpdateStatus.Unavailable, v, reason: "NoSignature");
            return;
        }
        Set(ServiceUpdateStatus.Downloading, v, percent: 0);
        using var downloader = new UpdateDownloader(_host.UpdatesDirectory, handler: _host.Handler is { } h2 ? new NonDisposing(h2) : null);
        DownloadedSetup got;
        try
        {
            var progress = new SyncProgress(p => { lock (_sync) if (_phase == ServiceUpdateStatus.Downloading) _percent = p; });
            got = await downloader.DownloadAsync(info, progress, ct).ConfigureAwait(false);
        }
        catch (UpdateDownloadException e)
        {
            _host.Log(e.Message);
            if (e.Unverifiable)
            {
                Hold(v, now, countFailure: false);
                Report(v, "fail", "Unverifiable");
                Set(ServiceUpdateStatus.Unavailable, v, reason: "Held");
            }
            else DownloadFailed(v, "Download");
            return;
        }
        // İmza AYNI yazmaya kapalı tutamak üstünde: doğrulanan baytlar kurulacak baytlardır
        if (!got.Check(s => ReleaseSignature.Verify(s, signature, _host.Keys)))
        {
            string path = got.Path;
            got.Dispose();
            TryDelete(path);
            _host.Log(WinText.T("Update.BadSignature", v.ToString(3)));
            Hold(v, now, countFailure: false);
            Report(v, "fail", "BadSignature");
            Set(ServiceUpdateStatus.Unavailable, v, reason: "BadSignature");
            return;
        }
        _ready = got;
        _downloadFailures = 0;
        _host.Log(WinText.T("Update.ServiceReady", v.ToString(3)));
        Set(ServiceUpdateStatus.Ready, v);
    }

    private void TryInstall(DateTime now)
    {
        TaskCompletionSource<bool>? request;
        uint? session;
        DateTime uiUntil;
        lock (_sync)
        {
            request = _installRequest;
            session = _installSession;
            uiUntil = _uiActiveUntil;
        }
        if (_ready is not { } ready || _phase != ServiceUpdateStatus.Ready || _version is not { } v)
        {
            CompleteInstallRequest(false);
            return;
        }
        var disks = _host.DiskState();
        var state = LoadState();
        var c = new ServiceInstallConditions(Enabled, ready.IsOpen, state.IsHeld(v, now) || (state.IsFor(v) && state.Failures >= ServiceUpdatePolicy.MaxFailures),
            _host.AnySetupRunning(), disks.OperationInProgress, now < uiUntil, disks.Disks, disks.AnyWritable, ServiceUpdatePolicy.DisksIdle(disks),
            request is not null, FilesOpen: disks.OpenFiles > 0);
        if (!ServiceUpdatePolicy.ShouldInstall(c))
        {
            CompleteInstallRequest(false);
            return;
        }
        var current = UpdateChecker.Normalize(_host.CurrentVersion());
        var pending = new ServiceUpdatePolicy.Pending(current, v, now, request is not null ? session : null);
        _host.WritePending(ServiceUpdatePolicy.Format(pending));
        // Kilidi açık birimlerin anahtarları yeni sürüme bellekte (1.9.5): bölüm setup'a verilir, bu tanıtıcı her yolda kapanır (setup
        // başlamazsa nesne hemen yok olur)
        KeyHandover.Section? handover = null;
        try
        {
            handover = _host.PrepareHandover?.Invoke(pending.AtUtc);
            var (process, _) = _host.StartSetup(ready.Path, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /HASHIDOUPDATE=2 /LOG=\"{SetupLogPath}\"");
            _setup = process;
            if (handover is not null && !handover.GiveTo(process)) _host.Log(WinText.T("Svc.KeyHandoverFailed", "duplicate"));
        }
        // Erişim reddi de (ör. setup'ın geçici klasörü): iz kalırsa 30 dk içindeki bir açılış olmamış kurulumu bir kez daha sayardı
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or ArgumentException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            _host.WritePending(null);
            _host.Log(WinText.T("Update.StartFailed", v.ToString(3), e.Message));
            Failed(v, now, "StartFailed");
            CompleteInstallRequest(false);
            return;
        }
        finally { handover?.Dispose(); }
        _host.Log(WinText.T("Update.ServiceInstalling", v.ToString(3), request is not null ? "manual" : "auto"));
        Set(ServiceUpdateStatus.Installing, v);
        CompleteInstallRequest(true);
    }

    /// <summary>
    /// Setup sürüyor: başarılı kurulumda setup bu hizmeti durdurur (buraya dönülmez). Hizmet yaşarken biterse kurulum olmadı: iz silinir,
    /// sürüm bekletilir, diskler yeniden taranır.
    /// </summary>
    private void WatchSetup(DateTime now)
    {
        if (_setup is not { } process || !DetachedProcess.TryGetExitCode(process, out int code)) return;
        process.Dispose();
        _setup = null;
        var v = _version!;
        _host.WritePending(null);
        _host.Log(WinText.T("Update.Declined", v.ToString(3), code));
        Failed(v, now, "SetupExit" + ((uint)code).ToString(System.Globalization.CultureInfo.InvariantCulture));
        _ = _host.Rescan();
    }

    /// <summary>Kurulum olmadı: sayaç +1, 24 sa bekleme (3. kez sonra bu sürüm için sessiz yol kapalı), olay.</summary>
    private void Failed(Version v, DateTime now, string code)
    {
        DropReady();
        int failures = Hold(v, now, countFailure: true);
        Report(v, "fail", code);
        Set(ServiceUpdateStatus.Unavailable, v, reason: failures >= ServiceUpdatePolicy.MaxFailures ? "TooManyFailures" : "Held");
    }

    // ---------------- Yeni hizmetin açılışı (P3.5) ----------------

    /// <summary>
    /// Açılışta önceki kurulumun izi (HKLM'den okunup silindi): hedefe ulaşıldıysa tepsilerin açılış argümanı ve düğmeye basanın oturumu;
    /// ulaşılmadıysa (setup yarıda kaldı, hizmeti yeniden başlattı) o sürüm bekletilir ve olay yazılır.
    /// </summary>
    public PendingOutcome ResolvePending(string? raw)
    {
        var now = _host.UtcNow();
        if (ServiceUpdatePolicy.Parse(raw, now) is not { } p) return PendingOutcome.None;
        var installed = UpdateChecker.Normalize(_host.CurrentVersion());
        if (installed >= p.To)
        {
            _host.Log(WinText.T("Update.ServiceApplied", p.From.ToString(3), installed.ToString(3)));
            var state = LoadState();
            if (state.IsFor(p.To)) SaveState(state with { Failures = 0, HeldUntilUtc = null });
            return new PendingOutcome(true, p.To, p.Session);
        }
        _host.Log(WinText.T("Update.NotApplied", p.To.ToString(3), installed.ToString(3)));
        int failures = Hold(p.To, now, countFailure: true);
        Report(p.To, "fail", "NotApplied");
        Set(ServiceUpdateStatus.Unavailable, p.To, reason: failures >= ServiceUpdatePolicy.MaxFailures ? "TooManyFailures" : "Held");
        return PendingOutcome.None;
    }

    /// <summary>Hiç tepsi açılamadıysa "güncellendi" olayını hizmet yazar (tepsi açıldıysa olayı o üretir).</summary>
    public void ReportApplied(Version target) => Report(target, "ok", null);

    /// <param name="Applied">Hedef sürüme ulaşıldı: tepsiler <c>--updated=service</c> ile açılır.</param>
    /// <param name="Session">Düğmeye basanın oturumu (tepsisi pencereyle, <c>--show</c>).</param>
    public sealed record PendingOutcome(bool Applied, Version? Target, uint? Session)
    {
        public static readonly PendingOutcome None = new(false, null, null);
    }

    // ---------------- Yardımcılar ----------------

    private void Set(string phase, Version? version, int? percent = null, string? reason = null)
    {
        lock (_sync)
        {
            _phase = phase;
            _version = version;
            _percent = percent;
            _reason = reason;
        }
    }

    private void CompleteInstallRequest(bool started)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_sync)
        {
            tcs = _installRequest;
            _installRequest = null;
            _installSession = null;
        }
        tcs?.TrySetResult(started);
    }

    private void DropReady()
    {
        _ready?.Dispose();
        _ready = null;
    }

    private void LogOnce(string line)
    {
        if (_lastLogged == line) return;
        _lastLogged = line;
        _host.Log(line);
    }

    /// <summary>Olay: hedef sürüm + sonuç + kod başına bir kez (son 20, <c>state.json</c>).</summary>
    private void Report(Version v, string result, string? code)
    {
        if (_host.Reports is not { } reports) return;
        if (!reports.Enabled)
        {
            // İzin yok: hata sorulabilir (1.9.9); "raporlandı" işareti konmaz
            if (result == "fail") reports.RecordProblem(() => ReportEvents.Create("update", result, "service").WithCode(code).WithTrigger("service"), "update", null);
            return;
        }
        string key = $"{v.ToString(3)}:{result}{(code is null ? "" : "." + code)}";
        var state = LoadState();
        var done = state.Reported ?? [];
        if (done.Contains(key, StringComparer.Ordinal)) return;
        SaveState(state with { Reported = [.. done.Append(key).TakeLast(20)] });
        reports.Record(() => ReportEvents.Create("update", result, "service").WithCode(code).WithTrigger("service"));
    }

    /// <summary>Sürümü 24 sa bekletir; <paramref name="countFailure"/> ise deneme sayacı +1. Yeni sayaç döner.</summary>
    private int Hold(Version v, DateTime now, bool countFailure)
    {
        var state = LoadState();
        int failures = (state.IsFor(v) ? state.Failures : 0) + (countFailure ? 1 : 0);
        SaveState(state with { Version = v.ToString(3), Failures = failures, HeldUntilUtc = now + ServiceUpdatePolicy.Hold });
        return failures;
    }

    /// <summary><c>state.json</c>: son hedef sürümün bekletmesi ve deneme sayacı, bildirilmiş olaylar.</summary>
    internal sealed record PersistedState(string? Version = null, int Failures = 0, DateTime? HeldUntilUtc = null, List<string>? Reported = null)
    {
        public bool IsFor(Version v) => System.Version.TryParse(Version, out var p) && UpdateChecker.Normalize(p) == UpdateChecker.Normalize(v);

        public bool IsHeld(Version v, DateTime now) => IsFor(v) && HeldUntilUtc is { } t && now < t && t - now <= ServiceUpdatePolicy.Hold;
    }

    private PersistedState LoadState()
    {
        try
        {
            var text = File.ReadAllText(StatePath);
            return JsonSerializer.Deserialize<PersistedState>(text, PipeProtocol.Json) ?? new PersistedState();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new PersistedState(); }
    }

    private void SaveState(PersistedState state)
    {
        try
        {
            Directory.CreateDirectory(_host.UpdatesDirectory);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state, PipeProtocol.Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _host.Log(WinText.T("Update.StateWriteFailed", e.Message)); }
    }

    private bool LoadConfig()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            return !(doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("enabled", out var e)
                && e.ValueKind == JsonValueKind.False);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return true; } // varsayılan açık
    }

    private void SaveConfig(bool enabled)
    {
        try
        {
            Directory.CreateDirectory(_host.UpdatesDirectory);
            File.WriteAllText(ConfigPath, new JsonObject { ["enabled"] = enabled }.ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _host.Log(WinText.T("Update.StateWriteFailed", e.Message)); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(2000); } catch (AggregateException) { }
        _ready?.Dispose();
        _setup?.Dispose();
        _cts.Dispose();
    }

    /// <summary>İlerleme bildirimi bağlamsız, eşzamanlı (Progress&lt;T&gt; yakalanan bağlama gönderirdi).</summary>
    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    /// <summary>Testin sahte işleyicisi her HttpClient'la atılmasın.</summary>
    private sealed class NonDisposing(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing) { }
    }
}
