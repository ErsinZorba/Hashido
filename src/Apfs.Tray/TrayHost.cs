using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Tray.Ui;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Reporting;
using Apfs.Windows.Tray;
using static Apfs.Tray.Native;

namespace Apfs.Tray;

/// <summary>
/// Bildirim alanı uygulaması (1.8.0'a kadar WinForms TrayApp): tepsi simgesi (sol tık: küçük panel, sağ tık: menü), ana pencere
/// ve hizmet bildirimleri. Tüm iş hizmette yapılır; tepsi yalnızca arayüzdür. Mantık <see cref="AppController"/> ve
/// <see cref="TrayFeatures"/>'ta (arayüzden bağımsız; winuiPlan P1), arayüz kapısı <see cref="WpfUiHost"/>.
/// </summary>
internal sealed class TrayHost
{
    private readonly TrayIcon _icon;
    private readonly AppController _app;
    private readonly TrayFeatures _features;
    private readonly FlyoutWindow _flyout;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _reveal;
    private readonly RegisteredWaitHandle? _showWait;
    private readonly DeferredRestart _restart;
    private readonly ImageInbox _images;
    private readonly ProblemDesk _problems;
    private MainWindow? _main;
    private readonly Lock _toastGate = new();
    /// <summary>Bu süreçte kullanım günü olarak sayılan son yerel gün (kayıt defteri her değişiklikte okunmasın).</summary>
    private DateTime _usageRecorded;

    /// <summary>Bağlı (açılmış) birim görüldü: bugün destek satırının kullanım günlerine sayılır (1.9.5).</summary>
    private void RecordUsage()
    {
        var today = DateTime.Now.Date;
        if (_usageRecorded == today || _app.Status?.Disks.Any(d => d.Volumes.Any(v => v.State == VolumeStatus.Mounted)) != true) return;
        _usageRecorded = today;
        SupportPrompt.RecordUsage(today);
    }
    private Task _toasts = Task.CompletedTask;
    private readonly ResumeQuiet _resumeQuiet = new();
    private bool _exiting;

    /// <summary>
    /// Tek tıktan sonra bekler; dolarsa kurulu panel yerine gelir. Süre Windows'un çift tık süresinin %40'ı (varsayılan 500 ms →
    /// 200 ms): tam süre ve %60'ı kullanıcıya geç geldi (1.6.0); çift tıkta ikinci basış çoğunlukla bundan önce gelir. Zamanlayıcı
    /// panel kurulmadan ÖNCE başlar: kurulum süresi beklemeye eklenmez.
    /// </summary>
    internal static int RevealDelay => Math.Max(1, (int)GetDoubleClickTime() * 2 / 5);

    /// <summary>Arayüz iş parçacığında, WPF'in eşitleme bağlamı (DispatcherSynchronizationContext) kuruluyken çağrılır.</summary>
    public TrayHost(LaunchOptions options)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        var ui = SynchronizationContext.Current!;
        _icon = new TrayIcon(Branding.ProductName);
        // Arayüzden bağımsız mantık (winuiPlan P1): kutular, parola penceresi, Hello sahibi ve balonlar WPF kapısından
        // Bildirimler Windows toast'u (merkezde kalır; 1.9.4); gönderilemezse eski balon (1.9.3'e dek tek yol)
        var host = new WpfUiHost((text, level) => Notify(5000, text, level, lasting: false));
        _app = new AppController(host, ui);
        _flyout = new FlyoutWindow(_app, ShowMain);
        _app.Changed += UpdateTooltip;

        // Tek tık: panel hemen (ekran dışında) kurulup etkinleşir, kısa bekleme dolunca yerine gelir. Çift tık: panel hiç görünmeden
        // gizlenir, ana pencere açılır.
        _reveal = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(RevealDelay) };
        _reveal.Tick += (_, _) =>
        {
            _reveal.Stop();
            _flyout.Reveal();
        };
        _icon.Click += () =>
        {
            _reveal.Stop();
            _reveal.Start(); // tıklama anından say (Arm'ın kurulum süresi beklemenin içinde kalsın)
            if (!_flyout.Arm()) _reveal.Stop();
        };
        _icon.DoubleClick += () =>
        {
            _reveal.Stop();
            _flyout.Cancel();
            ShowMain();
        };
        _icon.RightClick += ShowMenu;
        // Her balon tıklanınca ana pencere (1.8.0: "yeni sürüm" balonu da; güncelleme alt bağlantıdan yapılır)
        _icon.BalloonClicked += ShowMain;
        WindowsToast.Activated += () => _dispatcher.BeginInvoke(ShowMain);
        // Windows teması değişince açık/koyu yeniden başlamadan uygulanır (Ek A R2 ⟳)
        _icon.SettingChanged += () => _dispatcher.BeginInvoke(Look.Refresh);
        // Uyanıştan hemen sonraki bildirim kilit ekranında görünsün diye bekletilir (1.9.4, ResumeQuiet)
        _icon.PowerChanged += suspending => { if (suspending) _resumeQuiet.Suspended(); else _resumeQuiet.Resumed(); };

        if (options.ShowEvent is { } showEvent)
            _showWait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) => _dispatcher.BeginInvoke(ShowMain), null, Timeout.Infinite, executeOnlyOnce: false);
        // Kendiliğinden kurulum koşulu: hizmete taze sorulan disk sayısı (yanıt yoksa null = kurma); yoklamanın yan etkisi yok,
        // açık parola penceresini beklemez (1.9.1). Oturum açılışında salt okunur ve boş diskler çıkarılıp kurulur (1.9.2).
        // 1.9.5: hizmetin sessiz güncellemesinin durumu son yoklamadan; ana pencere görünürken hizmet kendiliğinden kurmaz
        _features = new TrayFeatures(ui, host, options.Reports, _app.FreshDiskCountAsync, disks: _app.UpdateDiskAccess,
            serviceUpdate: () => _app.Status?.Update);
        _app.WindowVisible = () => _main is { IsShown: true };
        _features.Balloon += text => Notify(8000, text, NoticeLevel.Info, lasting: true); // güncelleme haberleri merkezde kalır
        // Uyanıştan ~60 sn sonra güncelleme denetimi (1.9.5): zamanlayıcı uykuda saymaz (ileti gizli pencerenin, yani arayüz iş parçacığının)
        _icon.PowerChanged += suspending => { if (!suspending) { _features.Resumed(); _problems?.Resumed(); } };
        // Dil/tasarım yeniden başlaması süren işi (Kur, setup, kutu, çıkarma…) kesmez: bitince bir kez (1.9.1)
        _restart = new DeferredRestart(ui, () => TrayModel.RestartMustWait(_features.Updating, _features.SetupRunning, _app.Idle), () => Restart());
        _features.UpdateChanged += _restart.Recheck;
        _app.Changed += _restart.Recheck;
        // Destek satırı (1.9.5, bir kez): ilk çalıştırma anı ve disk bağlı görülen ayrı günler (SupportPrompt)
        SupportPrompt.EnsureFirstRun(DateTime.UtcNow);
        _app.Changed += RecordUsage;
        // Hizmet WinFsp yüzünden başlamıyor (1.9.5): olayı tepsi yazar (sürüm başına bir kez)
        _app.Changed += () => _features.ReportWinFspMissing(_app.WinFspMissing);
        // Otomatik raporlara izin yokken sorunlar tek tek sorulur (1.9.9)
        bool dev = PipeProtocol.PipeName != PipeProtocol.DefaultPipeName;
        _app.Problems = _problems = new ProblemDesk(host, PipeChannel.Instance, options.Reports, _features.SendNow, sessionActive: SessionState.IsActive,
            serviceReports: dev ? Path.Combine(Path.GetTempPath(), "apfs-dev-reports", PipeProtocol.PipeName) : ReportRecorder.DefaultServiceDirectory);
        if (dev && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_TRAY_CRASH_MS"), out int crashMs))
        {
            var crash = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(crashMs) };
            crash.Tick += (_, _) => throw new InvalidOperationException("APFS_DEV_TRAY_CRASH_MS");
            crash.Start();
        }
        _app.Start();
        // Disk görüntüleri (1.9.8): başka örneğe "Birlikte aç" ile verilenler ve bu örneğin komut satırındakiler (sahipsiz kutularla)
        _images = new ImageInbox(path => Post(async () => await _app.OpenImageAsync(path, null)));
        foreach (string path in options.Images ?? []) Post(async () => await _app.OpenImageAsync(path, null, reveal: !options.Reopen));
        _features.Start(options.Updated, options.UpdatedByService);
        if (options.Show) ShowMain();
        WatchQuestions(options.Updated);
    }

    /// <summary>
    /// Kendiliğinden sorulan iki soru tek zamanlayıcıda (1.9.9): önce sorunlar (<see cref="ProblemDesk"/>), hiçbiri yoksa raporlama onayı
    /// (<see cref="ConsentPrompt"/>; bir diskin sonucu göründükten sonra, her çalışmada en çok bir kez). Onay gelene kadar hiçbir şey
    /// kendiliğinden toplanmaz. Beklenmeyen istisna yutulmaz (async void: süreci düşürür, çökme kaydı kalır).
    /// </summary>
    private void WatchQuestions(bool afterUpdate)
    {
        var prompt = new ConsentPrompt(afterUpdate, UserSettings.FirstRunUtc, DateTime.UtcNow);
        bool consentAsked = false;
        var timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) =>
        {
            if (_exiting)
            {
                timer.Stop();
                return;
            }
            bool free = await _problems.TickAsync(_app.Status, _app.ServiceDown, () => _app.Idle && !_exiting);
            if (!free || consentAsked || _exiting) return;
            // Cevap Ayarlar'dan verilmiş olabilir: her seferinde kayıttan
            if (!prompt.Due(ConsentPrompt.Pending(), _app.Status, _app.Idle, _main is { IsShown: true }, DateTime.UtcNow)) return;
            consentAsked = true;
            await _features.AskConsentAsync(ask => ConsentWindow.AskAsync(_main is { IsShown: true } m ? m : null, ask));
        };
        timer.Start();
    }

    /// <summary>
    /// Bildirim: Windows toast'u sıralı bir arka plan işinde (arayüzü bekletmez, sıra korunur); Windows kabul etmezse (eski Windows,
    /// beklenmeyen hata) aynı metin eski balonla. Uyanıştan hemen sonra gelen bildirim kilit ekranında görünsün diye bekletilir (<see cref="ResumeQuiet"/>). <paramref name="balloonMs"/> yalnız balonun süresi. Süzme (<c>ShowsNotice</c>) çağıranda.
    /// </summary>
    private void Notify(int balloonMs, string text, NoticeLevel level, bool lasting)
    {
        var lifetime = WindowsToast.Lifetime(level, lasting);
        // Bildirim merkezinden tıklama kurulumun kaydettiği adresle (1.9.4); geliştirme tepsisi adresi kullanmaz (kurulu tepsiyi açardı)
        string? launch = PipeProtocol.PipeName == PipeProtocol.DefaultPipeName ? WindowsToast.LaunchUri : null;
        lock (_toastGate)
            _toasts = _toasts.ContinueWith(async previous =>
            {
                await _resumeQuiet.WaitAsync().ConfigureAwait(false);
                int hr = WindowsToast.Show(text, lifetime, launch);
                if (hr == 0) return;
                Trace.WriteLine($"Toast 0x{hr:X8}; balon");
                _ = _dispatcher.BeginInvoke(() => { if (!_exiting) _icon.ShowBalloon(balloonMs, text, level); });
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    /// <summary>İşi arayüz kuyruğuna koyar. Async iş "async void" olarak çalışır: istisnası yutulmaz, süreci düşürür (A9).</summary>
    private void Post(Action work) => _dispatcher.BeginInvoke(work);

    private void ShowMain()
    {
        if (_exiting) return;
        if (_main is null)
        {
            _main = new MainWindow(_app, _features);
            _main.HiddenToTray += () => Notify(4000, WinText.U("Tray.StillRunning"), NoticeLevel.Info, lasting: false);
            _main.RestartRequested += _restart.Request;
            _main.ClosedToTray += _features.MainWindowClosed;
        }
        bool wasVisible = _main.IsShown;
        _main.ShowAndActivate();
        if (!wasVisible) _features.MainWindowShown();
    }

    private void UpdateTooltip()
    {
        int volumes = _app.ShownVolumes.Count();
        _icon.Tip = TrayModel.Tooltip(_app.ServiceDown && volumes == 0, volumes); // hizmet kapalıyken de açık görüntü olabilir
    }

    /// <summary>Sağ tık menüsü: öğeler <see cref="TrayModel.Menu"/>'den, her açılışta yeniden (Windows'un menüsü; koyu temada koyu).</summary>
    private void ShowMenu()
    {
        var items = TrayModel.Menu(_app.Status, _app.ServiceDown, _app.IsEjecting, _app.Images);
        var rows = items.Select((item, i) => (Id: i + 1, Text: item.Kind == TrayMenuKind.Separator ? null : TrayModel.MenuText(item.Text), item.Enabled,
            Default: item.Kind == TrayMenuKind.OpenMain)).ToList();
        int chosen = _icon.ShowMenu(rows, Look.IsDark);
        if (chosen <= 0 || chosen > items.Count) return;
        var picked = items[chosen - 1];
        switch (picked.Kind)
        {
            case TrayMenuKind.OpenMain: ShowMain(); break;
            // Menüden çıkarma sahipsiz kutularla (ekranın ortasında, en üstte; J5)
            case TrayMenuKind.Eject: Post(async () => await _app.EjectAsync(picked.Disk!, null)); break;
            case TrayMenuKind.Rescan: Post(async () => await _app.RescanAsync()); break;
            case TrayMenuKind.OpenImage: Post(async () => await ImagePicker.OpenFilesAsync(_app, null)); break;
            case TrayMenuKind.Recover: Post(async () => await _app.RecoverAsync()); break;
            case TrayMenuKind.OpenLog: Post(async () => await _app.OpenLogAsync()); break;
            // Süren kurtarma (1.9.8) ya da görüntüden süren kopya (1.9.9) varsa sorulur; yoksa eskisi gibi hemen
            case TrayMenuKind.Exit: Post(async () => { if ((!_app.Recovering || await _app.Recovery.MayExitAsync()) && await _app.MayCloseImagesAsync()) Exit(); }); break;
        }
    }

    /// <summary>
    /// Dil ya da tasarım değişti: yeni örneği başlat ve kapan. Yeni örnek bu süreç tek örnek kilidini bırakana kadar bekler
    /// (`--restart`). Başlatılamazsa (ör. Uygulama Denetimi engelledi) bu örnek açık kalır; seçim kaydedildiği için bir sonraki
    /// açılışta geçerli olur (A14). Yeni örnek ana pencereyi açar (dil ve tasarım ana pencereden seçilir).
    /// </summary>
    private void Restart(bool show = true)
    {
        if (_exiting) return; // Çıkış seçildikten sonra yeni örnek başlamaz
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        List<string> args = ["--restart", RestartHandoff.FromArg, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        if (show) args.Add("--show");
        if (PipeProtocol.PipeName != PipeProtocol.DefaultPipeName) args.AddRange(["--pipe", PipeProtocol.PipeName]);
        // Açık görüntülerin süreçleri bu örnekle kapanır; yeni örnek aynı dosyaları yeniden açar (1.9.8)
        foreach (string path in _app.ImagePaths) args.AddRange([ImageInbox.Argument, path]);
        if (_app.ImagePaths.Count > 0) args.Add("--reopen");
        foreach (string arg in args) info.ArgumentList.Add(arg);
        try { Process.Start(info); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return; }
        Exit();
        _app.WaitForImageHosts(TimeSpan.FromSeconds(3)); // yeni örnek bu sürecin çıkmasını bekler: harfler o zamana dek boşalsın
    }

    /// <summary>Çıkış: onaysız ve hemen (A16; menüden gelince soru önceden sorulmuştur); simge kalkar, zamanlayıcılar durur, pencereler kapanır (A13). Diskler hizmette bağlı kalır.</summary>
    private void Exit()
    {
        if (_exiting) return;
        _exiting = CrashRestart.Exiting = true;
        _reveal.Stop();
        _showWait?.Unregister(null);
        _images.Dispose();
        _app.Dispose();
        _restart.Dispose();
        _features.Dispose();
        _icon.Dispose();
        _flyout.CloseForExit();
        _main?.CloseForExit();
        Application.Current.Shutdown();
    }
}
