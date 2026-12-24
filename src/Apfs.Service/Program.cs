using Apfs;
using Apfs.Windows;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

// Ürünün arka plan hizmeti (SCM adı APFSforWindows). Windows Hizmet Denetimi (SCM) tarafından LocalSystem olarak başlatılır.
// Geliştirme için: apfs-service --console --image a.img [--image b.img] [--pipe ad] [--lang tr] [--reports-dir klasör]
// (fiziksel diskler yerine görüntüler; yönetici gerekmez; --lang: tepsi bağlanmadan önceki dil — testler makinenin dilinden
// bağımsız olsun diye; --reports-dir: rapor kuyruğu ve onay yapılandırması, kurulu hizmetinkiyle karışmasın)
// 1.9.5: üst düzey kod yerine açık Main ve ad alanı — çökme olayının çerçeveleri yalnız "Apfs." ile başlayan türlerden alınır
// (ReportEvents.Crash); ad alanı dışındaki Program ve ApfsService çökmeyi çerçevesiz bırakıyordu.
internal static class Program
{
    private static int Main(string[] args)
    {
        var images = new List<string>();
        string? reportsDir = null;
        ServiceLog.EchoToConsole = args.Contains("--console");
        // Konsol kipinde çıktı yönlendirilmişse (testler, boru) UTF-8 yaz: varsayılan OEM kod sayfası (ör. İngilizce Windows'ta 437)
        // Türkçe harfleri yazarken kaybeder. Etkileşimli terminalin kod sayfasına dokunulmaz.
        if (ServiceLog.EchoToConsole)
        {
            var utf8 = new System.Text.UTF8Encoding(false);
            if (Console.IsErrorRedirected) Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
            if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        }
        // Kurulu hizmet (LocalSystem): günlük ve rapor klasörünü ilk yazmadan ÖNCE güvenceye al (1.8.1). Geliştirme kipinde dokunulmaz.
        // Güvenceye alınamayan alan (günlük / raporlar) bu çalışmada SYSTEM'in kendi LOCALAPPDATA'sına yazılır (1.9.1).
        bool reportsTrusted = true;
        bool updatesTrusted = false; // 1.9.5: hizmetin güncelleme klasörü güvenceye alındı (yalnız kurulu hizmet)
        if (!ServiceLog.EchoToConsole)
        {
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (me.IsSystem)
            {
                // 1.9.2: eski adlı klasörler (DataPaths.LegacyDirName) önce yeni adlarına; güvence taşınmış (ya da taşınamadıysa eski) klasöre
                var migrated = DataDirSecurity.MigrateServiceDataDirectory();
                var localMigrated = DataPaths.MigrateLocalDirectory();
                // Klasör bir kez seçilir ve sabitlenir: güvenceye alınan klasör, çalışma boyunca yazılan klasördür
                DataPaths.PinServiceDataDirectory(DataPaths.ServiceDirectoryAfter(migrated));
                var secured = DataDirSecurity.SecureServiceDataDirectory();
                reportsTrusted = secured.ReportsTrusted;
                updatesTrusted = secured.UpdatesTrusted;
                if (!secured.LogTrusted) ServiceLog.UseFallbackOnly();
                if (migrated.MovedAside is { } movedAside) ServiceLog.Write(WinText.T("Svc.DataDirMovedAside", movedAside));
                if (migrated.LogLine is { } m1) ServiceLog.Write(m1);
                if (localMigrated.LogLine is { } m2) ServiceLog.Write(m2);
                if (secured.LinksRemoved > 0) ServiceLog.Write(WinText.T("Svc.DataDirLinksRemoved", secured.LinksRemoved));
                foreach (string aside in secured.MovedAside ?? []) ServiceLog.Write(WinText.T("Svc.DataDirMovedAside", aside));
                if (secured.FirstError is not null) ServiceLog.Write(WinText.T("Svc.DataDirSecureFailed", secured.FirstError));
                if (!secured.LogTrusted)
                    ServiceLog.Write(WinText.T("Svc.DataDirUntrusted", Path.GetDirectoryName(ServiceLog.PathName)!, ServiceLog.FallbackPathName));
                if (!secured.ReportsTrusted)
                    ServiceLog.Write(WinText.T("Svc.DataDirUntrusted", ReportRecorder.DefaultServiceDirectory, ReportRecorder.DefaultUserDirectory));
            }
        }
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--image") images.Add(Path.GetFullPath(args[i + 1]));
            if (args[i] == "--pipe" && args.Contains("--console")) Apfs.Windows.Ipc.PipeProtocol.PipeName = args[i + 1];
            if (args[i] == "--lang" && args.Contains("--console")) Apfs.Service.ServiceLanguage.Apply(args[i + 1]);
            if (args[i] == "--reports-dir" && args.Contains("--console")) reportsDir = Path.GetFullPath(args[i + 1]);
        }
        // Geliştirme kipinde "etkin konsol oturumu" hizmetin kendi oturumudur (tepsi de orada); testler başka bir oturumu taklit edebilir
        // (yalnız konsol oturumunun istekleri varsayılan dili değiştirir)
        if (ServiceLog.EchoToConsole)
            Apfs.Service.ServiceLanguage.ConsoleSessionOverride =
                uint.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_CONSOLE_SESSION"), out uint devConsole) ? devConsole
                    : (uint)System.Diagnostics.Process.GetCurrentProcess().SessionId;
        // Konsol kipinde varsayılan kuyruk kanala özgü geçici klasör: kurulu hizmetin ProgramData'daki kuyruğuna dokunulmaz
        reportsDir ??= ServiceLog.EchoToConsole
            ? Path.Combine(Path.GetTempPath(), "apfs-dev-reports", Apfs.Windows.Ipc.PipeProtocol.PipeName)
            : reportsTrusted ? ReportRecorder.DefaultServiceDirectory : ReportRecorder.DefaultUserDirectory;
        var reports = new ReportRecorder(reportsDir);
        reports.HoldCrash(); // önceki çalışmanın çökmesi: izin yoksa tepsi sorar (1.9.9)
        // Çökme olayı (onay varsa) eşzamanlı kuyruğa, yoksa problem.json'a yazılır; istisna yutulmaz, süreç yine çöker ve SCM yeniden başlatır
        AppDomain.CurrentDomain.UnhandledException += (_, e) => reports.RecordCrash(e.ExceptionObject as Exception, "service");
        // Yalnız geliştirme (konsol) kipi: bu kadar sonra yakalanmayan istisna
        if (ServiceLog.EchoToConsole && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_SERVICE_CRASH_MS"), out int crashMs))
            new Thread(() => { Thread.Sleep(crashMs); throw new InvalidOperationException("APFS_DEV_SERVICE_CRASH_MS"); }).Start();
        // WinFsp yoklaması (1.9.5): ApfsService, Fsp.Service'ten türediği için WinFsp DLL'i yüklenemezse daha KURULURKEN
        // TypeInitializationException ile çöker (SCM yeniden başlattıkça yine). Önce sorulur; yoksa günlüğe tek satır ve çökmeden çıkış.
        // Rapor olayını hizmet yazmaz (kuyruğu yalnız kanaldan çekilir, hizmet kapalıyken kalırdı): tepsi kendi kuyruğuna yazar.
        if (!WinFspProbe.IsAvailable(dev: ServiceLog.EchoToConsole))
        {
            ServiceLog.Write(WinText.T("Svc.WinFspMissing", WinFspProbe.DllName));
            return 1;
        }
        return new ApfsService(images.Count > 0 ? images : null, reports, updatesTrusted).Run();
    }
}

/// <param name="updatesTrusted">1.9.5: kurulu hizmetin <c>updates</c> klasörü güvenceye alındı → sessiz güncelleme açılır; alınamadıysa
/// bu çalışmada yok (tepsi kendi UAC'li yolunu kullanır).</param>
internal sealed class ApfsService(IReadOnlyList<string>? images, ReportRecorder reports, bool updatesTrusted) : Fsp.Service("APFSforWindows")
{
    private MountManager? _manager;
    private PipeServer? _pipe;
    private ServiceUpdater? _updater;
    private PowerEvents? _power;
    private DeviceNotifications.Registration? _diskWatch;
    private Timer? _timer;
    private int _scanning;

    protected override void OnStart(string[] args)
    {
        ServiceLog.Write(images is null ? WinText.T("Svc.Started") : WinText.T("Svc.StartedDev", images.Count));
        // 1.9.6: kurulu WinFsp sürümü yalnız günlüğe (yükseltme yalnız sessiz güncellemede; rapora ve şemaya girmez)
        ServiceLog.Write(WinText.T("Svc.WinFspVersion", WinFspProbe.InstalledVersion(dev: ServiceLog.EchoToConsole) ?? "?"));
        _manager = new MountManager(images, reports);
        TakeKeyHandover(_manager); // taramadan ve SCM'ye "çalışıyor" demeden önce; sessiz kurulumun setup'ı "devri okudum" işaretini bekler (1.9.6)
        _manager.ScanRequested += () => ScheduleScan(TimeSpan.FromSeconds(1));
        _updater = CreateUpdater(_manager);
        _pipe = new PipeServer(_manager, reports, _updater);
        _pipe.Start();
        _updater?.Start();
        // Uyku/uyanış (1.9.1): uykudan önce yazma oturumları kaydedilip bekletilir, uyanışta salt okunura döner
        var manager = _manager;
        _power = new PowerEvents(() => manager.PrepareForSleep(MountManager.SleepBudget), manager.ResumeFromSleep);
        // Disk takıldığında/çıkarıldığında hemen; ayrıca bildirim kaçarsa diye 15 saniyede bir tara.
        _diskWatch = DeviceNotifications.WatchDiskInterfaces(_ =>
        {
            RawDiskDevice.ForgetStalled(); // takılan/çıkarılan aygıt: okuması bırakılmış diskler yeniden denensin
            ScheduleScan(TimeSpan.FromSeconds(1));
        });
        _timer = new Timer(_ => ScheduleScan(TimeSpan.Zero), null, TimeSpan.Zero, TimeSpan.FromSeconds(15));
        // Kurulu hizmet (LocalSystem): setup'ın kapattığı öbür oturumların tepsileri yeniden açılır (1.9.0; kanal artık dinliyor).
        // 1.9.5: önce sessiz güncellemenin izi (hedefe ulaşıldıysa tepsiler "güncellendi"yle, düğmeye basanınki pencereyle açılır)
        var updater = _updater;
        if (images is null && !ServiceLog.EchoToConsole)
            using (ExecutionContext.SuppressFlow()) Task.Run(() => RestartTrays(updater));
    }

    private static void RestartTrays(ServiceUpdater? updater)
    {
        try
        {
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (!me.IsSystem) return;
            string? raw = TakePending();
            var outcome = updater?.ResolvePending(raw) ?? ServiceUpdater.PendingOutcome.None;
            Func<uint, string>? args = outcome.Applied ? s => s == outcome.Session ? "--updated=service --show" : "--updated=service" : null;
            int started = TrayRestart.RunOnce(Path.Combine(AppContext.BaseDirectory, "apfs-tray.exe"), ServiceLog.Write, args,
                outcome.Applied ? outcome.Session : null);
            // Hiç tepsi açılmadıysa "güncellendi" olayını hizmet yazar (açıldıysa tepsi yazar)
            if (outcome.Applied && started == 0 && outcome.Target is { } target) updater!.ReportApplied(target);
        }
        catch (Exception e) // en iyi çabayla yapılan arka plan işi: hizmeti etkilemez, iz günlükte kalır
        {
            ServiceLog.Write(WinText.T("Svc.TrayRestartFailed", "?", e.Message));
        }
    }

    // ---------------- Sessiz güncelleme (1.9.5, surum195Plan P3.3–P3.5) ----------------

    /// <summary>
    /// Güncellemeden hemen sonra (1.9.5): geçerli kurulum izi varsa önceki hizmetin bellekte devrettiği anahtarlar alınır (<see cref="KeyHandover"/>;
    /// iz burada yalnız OKUNUR, silmesi <see cref="RestartTrays"/>'te). İz yoksa (olağan açılış) devir okunmaz. Kurulu hizmette nesnenin sahibi
    /// SYSTEM olmalı; geliştirme kipinde (testler) bu kullanıcı ve <c>Local\</c> ad.
    /// 1.9.6: iz varken devir boş kalırsa nedeni teknik günlükte; okuma HER çıkış yolunda bitince "devri okudum" işareti yazılır
    /// (<see cref="SignalHandoverDone"/>; tepsileri açan iş izi silmeden önce, çünkü bu metot OnStart'ta ondan önce biter): sessiz kurulumun
    /// setup'ı (nesnenin tek tutucusu) onu bekleyip öyle çıkar.
    /// </summary>
    private void TakeKeyHandover(MountManager manager)
    {
        bool dev = ServiceLog.EchoToConsole;
        string pipe = Apfs.Windows.Ipc.PipeProtocol.PipeName;
        string? raw = null;
        try
        {
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (!dev && (images is not null || !me.IsSystem)) return;
            raw = dev ? ReadDevPending(pipe) : PeekPending();
            if (raw is null) return; // olağan açılış
            if (ServiceUpdatePolicy.Parse(raw, ServiceUpdateHost.WallClock()) is not { } p)
            {
                ServiceLog.Write(WinText.T("Svc.KeyHandoverEmpty", "trace-stale-or-invalid"));
                return;
            }
            var owner = dev ? me.User! : new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            var keys = KeyHandover.Take(KeyHandover.NameFor(p.AtUtc, dev ? pipe : null), owner, out string? why);
            if (keys.Count == 0) ServiceLog.Write(WinText.T("Svc.KeyHandoverEmpty", why ?? "-"));
            manager.AcceptHandover(keys);
        }
        catch (Exception e) // en iyi çaba: devir olmazsa parola sorulur
        {
            ServiceLog.Write(WinText.T("Svc.KeyHandoverFailed", e.GetType().Name));
        }
        finally
        {
            SignalHandoverDone(dev, pipe, raw);
        }
    }

    /// <summary>
    /// "Devri okudum" işareti: izin <c>at=</c> alanının ham dizesi HKLM'ye (<see cref="ServiceUpdatePolicy.HandoverDoneValueName"/>; yalnız
    /// SYSTEM ve Yöneticiler yazar) ya da geliştirme kipinde iz dosyasının yanına. Alan bulunamazsa yazılmaz (setup da bulamaz, beklemez).
    /// </summary>
    private static void SignalHandoverDone(bool dev, string pipe, string? raw)
    {
        if (ServiceUpdatePolicy.RawAt(raw) is not { } at) return;
        try
        {
            if (dev)
            {
                File.WriteAllText(ServiceUpdatePolicy.DevHandoverDonePath(pipe), at);
                return;
            }
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.CreateSubKey(TrayRestart.KeyPath, writable: true);
            key.SetValue(ServiceUpdatePolicy.HandoverDoneValueName, at, Microsoft.Win32.RegistryValueKind.String);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ServiceLog.Write(WinText.T("Update.StateWriteFailed", e.Message));
        }
    }

    private static string? ReadDevPending(string pipe)
    {
        try { return File.ReadAllText(ServiceUpdatePolicy.DevPendingPath(pipe)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Kurulu hizmette (SYSTEM, güncelleme klasörü güvenceye alındıysa) gerçek güncelleyici. Geliştirme kipinde yalnız testler açar
    /// (<c>APFS_UPDATE_URL</c> ve <c>APFS_DEV_RELEASE_KEY</c> birlikte; klasör geçici, iz dosyada, "kurulu sürüm" <c>APFS_DEV_APP_VERSION</c>).
    /// </summary>
    private ServiceUpdater? CreateUpdater(MountManager manager)
    {
        bool dev = ServiceLog.EchoToConsole;
        string? devKey = dev ? Environment.GetEnvironmentVariable("APFS_DEV_RELEASE_KEY") : null;
        if (dev ? devKey is null || Environment.GetEnvironmentVariable("APFS_UPDATE_URL") is null : images is not null || !updatesTrusted) return null;
        string dir = dev ? ServiceUpdatePolicy.DevUpdatesDirectory(Apfs.Windows.Ipc.PipeProtocol.PipeName)
            : Path.Combine(DataPaths.ServiceDataDirectory, DataDirSecurity.UpdatesFolder);
        Version devVersion = dev && Version.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_APP_VERSION"), out var dv) ? dv : UpdateChecker.CurrentVersion();
        return new ServiceUpdater(new ServiceUpdateHost(
            dir,
            UpdateChecker.Api, // kurulu kanalda her zaman DefaultApi (ortam değişkeni yalnız --pipe kipinde)
            dev ? devKey!.Split(',') : ReleaseSignature.EmbeddedKeys,
            dev ? () => devVersion : UpdateChecker.CurrentVersion,
            ServiceUpdateHost.WallClock,
            manager.UpdateDiskState,
            (path, args) => StartSetup(dir, path, args),
            dev ? value => WriteDevPending(dir, value) : WritePending,
            UpdatePolicy.SetupMutexHeld,
            manager.RescanAsync,
            ServiceLog.Write,
            reports,
            PrepareHandover: at =>
            {
                using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
                return manager.WriteKeyHandover(KeyHandover.NameFor(at, dev ? Apfs.Windows.Ipc.PipeProtocol.PipeName : null), me.User!);
            }));
    }

    /// <summary>
    /// Setup hizmetten bağımsız süreç olarak; TEMP/TMP hizmetin korumalı güncelleme klasörünün <c>tmp</c> alt klasörü (miras: yalnız SYSTEM +
    /// Yöneticiler): Inno açtığı dosyaları ortak <c>C:\Windows\Temp</c>'e değil oraya çıkarır.
    /// </summary>
    private static (Microsoft.Win32.SafeHandles.SafeProcessHandle, int) StartSetup(string dir, string path, string args)
    {
        string temp = Path.Combine(dir, "tmp");
        Directory.CreateDirectory(temp);
        return DetachedProcess.Start(path, args, new Dictionary<string, string> { ["TEMP"] = temp, ["TMP"] = temp });
    }

    /// <summary>HKLM iz değeri (<see cref="TrayRestart.KeyPath"/> anahtarında; yalnız SYSTEM ve Yöneticiler yazar).</summary>
    private static void WritePending(string? value)
    {
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            if (value is null)
            {
                using var key = hklm.OpenSubKey(TrayRestart.KeyPath, writable: true);
                key?.DeleteValue(ServiceUpdatePolicy.PendingValueName, throwOnMissingValue: false);
            }
            else
            {
                using var key = hklm.CreateSubKey(TrayRestart.KeyPath, writable: true);
                key.SetValue(ServiceUpdatePolicy.PendingValueName, value, Microsoft.Win32.RegistryValueKind.String);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ServiceLog.Write(WinText.T("Update.StateWriteFailed", e.Message));
        }
    }

    /// <summary>İzi okur, silmez (anahtar devri; silmesi <see cref="TakePending"/>).</summary>
    private static string? PeekPending()
    {
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(TrayRestart.KeyPath, writable: false);
            return key?.GetValue(ServiceUpdatePolicy.PendingValueName) as string;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>İzi okur ve siler (bir kez); yoksa null.</summary>
    private static string? TakePending()
    {
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(TrayRestart.KeyPath, writable: true);
            if (key?.GetValue(ServiceUpdatePolicy.PendingValueName) is not string value) return null;
            key.DeleteValue(ServiceUpdatePolicy.PendingValueName, throwOnMissingValue: false);
            return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private static void WriteDevPending(string dir, string? value)
    {
        string path = Path.Combine(dir, "pending.txt");
        try
        {
            if (value is null) File.Delete(path);
            else
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(path, value);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void ScheduleScan(TimeSpan delay)
    {
        // Zamanlanmış tarama arka plan işidir: onu isteyen bir kanal isteğinin dili ve sayı biçimi taşınmaz
        if (ExecutionContext.IsFlowSuppressed()) { StartScanAfter(delay); return; }
        using (ExecutionContext.SuppressFlow()) StartScanAfter(delay);
    }

    private void StartScanAfter(TimeSpan delay)
    {
        Task.Delay(delay).ContinueWith(_ =>
        {
            if (Interlocked.Exchange(ref _scanning, 1) == 1) return; // tarama zaten sürüyor
            try { _manager?.Rescan(); }
            catch (Exception e) { ServiceLog.Write(WinText.T("Svc.ScanError", e.Message)); }
            finally { Interlocked.Exchange(ref _scanning, 0); }
        }, TaskScheduler.Default);
    }

    protected override void OnStop()
    {
        _updater?.Dispose();
        _power?.Dispose();
        _timer?.Dispose();
        _diskWatch?.Dispose();
        _pipe?.Dispose();
        _manager?.Dispose();
        ServiceLog.Write(WinText.T("Svc.Stopped"));
    }
}
