using Apfs.Mount;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

/// <summary>
/// Takılı APFS ve HFS+ disklerini bulur ve birimlerini salt okunur bağlar. Şifreli birimler için tepsiden parola bekler.
/// "Donanımı güvenli kaldır" isteğinde birimleri ayırıp disk tanıtıcısını kapatır; disk çekilirse temizlik yapar.
/// Tüm durum değişiklikleri tek kilit altında yapılır.
/// </summary>
internal sealed partial class MountManager : IDisposable
{
    private const int MaxPhysicalDrives = 64;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TrackedDisk> _disks = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Notice> _notices = [];
    // Seyreltmeler tekdüze saatle ve sınırlı (1.8.2): saat geri alınınca iletiler susmaz, düşmanca klasörün sayısız farklı
    // iletisi belleği büyütmez
    private readonly RecentKeys _recentNotices = new(); // AddNotice throttleKey (ve "unreadable#disk") → günlük/bildirim seyreltmesi
    private readonly RecentKeys _recentQueued = new();  // AddNotice queueKey → kuyruk seyreltmesi
    private readonly IReadOnlyList<string>? _imageSources;
    private readonly HashSet<string> _released = new(StringComparer.OrdinalIgnoreCase); // güvenli kaldırma sonrası yeniden bağlanmasın
    private long _noticeId;
    /// <summary>Bu hizmet çalışmasının kimliği ("status" yanıtında): tepsi hizmetin yeniden başladığını buradan anlar.</summary>
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly ReportRecorder? _reports;
    private readonly Dictionary<string, int> _devOpenAttempts = new(StringComparer.OrdinalIgnoreCase); // APFS_DEV_OPEN_FAILURES
    private int _devMountCalls; // APFS_DEV_MOUNT_THROW_AT
    /// <summary>Hizmet durduruluyor (<see cref="Dispose"/>; <see cref="_gate"/> altında): süren tarama diski yayımlamaz, yenisi başlamaz.</summary>
    private bool _disposed;
    /// <summary>
    /// Güç dönemi (1.9.1; <see cref="_gate"/> altında): her uyku başında artar. Yazmaya açma oturumu yayımlamadan önce karşılaştırır:
    /// arada uyku olduysa (bekletilmemiş oturum uyanışta yazardı) var olan geri alma yoluyla salt okunur bağlar.
    /// </summary>
    private long _powerEpoch;
    /// <summary>
    /// Canlı bütün yazma oturumlarının uyku kapıları (1.9.1; <see cref="_gate"/> altında): oluşturulduğu andan kaynakları bırakılana dek
    /// — yayımlanmış, yazmaya açılmakta ya da kaydederek kapanmakta olan. Uyku hepsini dondurur (İnceleme: kapanmakta olan oturum
    /// <c>Writes</c>'ta değil, uykuyu görmeden uyanışta kaydedebiliyordu).
    /// </summary>
    private readonly HashSet<PowerGateDevice> _liveGates = [];

    /// <param name="imageSources">Yalnızca geliştirme (konsol) modunda: fiziksel diskler yerine bu görüntü dosyaları kullanılır.</param>
    /// <param name="reports">Raporlama (onay verilmediyse kayıt hiçbir şey yapmaz; bkz. <see cref="ReportRecorder"/>).</param>
    public MountManager(IReadOnlyList<string>? imageSources = null, ReportRecorder? reports = null)
    {
        _imageSources = imageSources;
        _reports = reports;
        _ejector = imageSources is not null && DevEjector.FromEnvironment() is { } dev ? dev : DiskEjector.Default;
        // Yalnız geliştirme modu (testler): boşta sayılma süresini kısaltır
        if (imageSources is not null && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_HANDLE_IDLE_MS"), out int idle) && idle > 0)
            Apfs.Mount.HandleActivity.DefaultIdleMs = idle;
        // Yalnız geliştirme modu (testler): bütün aygıt adı adayları ayrılmış sayılır (Windows 10 kuralı; yeni Windows'ta yalnız NUL öyle)
        if (imageSources is not null && Environment.GetEnvironmentVariable("APFS_DEV_RESERVED_NAMES") == "all")
            Apfs.Util.WindowsNames.ReservedRule = static _ => true;
        // Geliştirme modunda (testler) varsayılan 0: testlerin çoğu açılışta takılı görüntünün "bağlandı" bildirimine bakar
        _quietAttachMs = imageSources is null ? (long)QuietAttachWindow.TotalMilliseconds
            : int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_QUIET_ATTACH_MS"), out int quiet) && quiet > 0 ? quiet : 0;
        _quietAttachUntil = Environment.TickCount64 + _quietAttachMs;
    }

    /// <summary>
    /// Hizmet açıldıktan ve bilgisayar uyandıktan sonra bu süre içinde bağlanan diske "bağlandı" bildirimi eklenmez, yalnız günlük
    /// (1.9.5, kullanıcı 2026-12-09): disk zaten takılıydı, kullanıcı bir şey yapmadı (Windows da açılışta takılı diske bildirim
    /// göstermez). Tepsi hizmetten önce sorarsa (kurulum, güncelleme, hızlı oturum açılışı) bildirim "canlı" sayılıp gösteriliyordu
    /// (gerçek 1.9.4 kurulumunda ölçüldü); tepsinin açılış süzgeci (<c>AppController.MissedNotices</c>) bu yarışı kapatamıyordu.
    /// USB diskin önyüklemede ya da uyanışta geç belirmesi için 60 sn. Uyarılar ve hatalar bu kurala girmez.
    /// </summary>
    public static readonly TimeSpan QuietAttachWindow = TimeSpan.FromSeconds(60);
    private readonly long _quietAttachMs;
    /// <summary>"Bağlandı" bildiriminin susturulduğu sürenin sonu (<see cref="Environment.TickCount64"/>; <see cref="_gate"/> altında).</summary>
    private long _quietAttachUntil;

    /// <summary>Güvenle çıkar'ın aygıt adımı (geliştirme modunda <c>APFS_DEV_EJECT_VETO</c> ile sahtesi).</summary>
    private readonly IDiskEjector _ejector;

    /// <summary>
    /// Yalnız geliştirme modu (testler): kaydederek kapatmanın başarısız olması (ör. disk bu sırada çekildi). <c>APFS_DEV_CLOSE_FAIL</c>:
    /// "1" anahtarsız G/Ç hatası (1.6.5'ten beri), "key" kaynak anahtarlı hata, "win32" Windows hata numaralı hata (1.9.6).
    /// </summary>
    private void DevCloseFail()
    {
        if (_imageSources is null) return;
        switch (Environment.GetEnvironmentVariable("APFS_DEV_CLOSE_FAIL"))
        {
            case "1": throw new ApfsException(ApfsErrorCode.IoError, "APFS_DEV_CLOSE_FAIL");
            case "key": throw new ApfsException(ApfsErrorCode.IoError, WinText.T("Raw.WriteTimedOut", "APFS_DEV_CLOSE_FAIL", 30));
            case "win32":
                const int errorDeviceNotConnected = 1167;
                throw new ApfsException(ApfsErrorCode.IoError, "APFS_DEV_CLOSE_FAIL") { NativeError = errorDeviceNotConnected };
        }
    }

    /// <summary>
    /// Yalnız geliştirme modu (testler, <c>--image</c>): ortam değişkeninde ms verilmişse günlüğe değişkenin adını yazıp o kadar bekler
    /// (test o satırı görünce yarışan isteği gönderir).
    /// </summary>
    private void DevPause(string variable, bool endsOnStop = false)
    {
        if (_imageSources is null || !int.TryParse(Environment.GetEnvironmentVariable(variable), out int ms)) return;
        ServiceLog.Write(variable);
        if (endsOnStop) _devStopSignal.Wait(ms);
        else Thread.Sleep(ms);
    }

    /// <summary>
    /// Yalnız geliştirme modu: <see cref="Dispose"/> kurar; durdurmayı bekleyen <see cref="DevPause"/> (bağlama penceresi) hemen biter.
    /// Önceden bağlama penceresi sabit 3 sn'ydi: yüklü tam koşuda testin durdurma süreci pencereden sonra geliyordu (1.9.3).
    /// </summary>
    private readonly ManualResetEventSlim _devStopSignal = new();

    /// <summary>Disk hâlâ bu nesneyle listede mi (<see cref="_gate"/> altında çağrılır).</summary>
    private bool IsAttached(TrackedDisk disk) => _disks.TryGetValue(disk.Key, out var current) && ReferenceEquals(current, disk);

    /// <summary>Yalnız geliştirme modu (testler): görüntü kaynaklı hizmet.</summary>
    public bool IsDevelopment => _imageSources is not null;

    /// <summary>Hizmet durdurulurken süren taramanın bitmesi için en uzun bekleme.</summary>
    private static readonly TimeSpan StopScanWait = TimeSpan.FromSeconds(10);

    public void Dispose()
    {
        // Önce bayrak (1.9.1): süren tarama bundan sonra diski yayımlamaz (bağladıklarını kendisi ayırır), yenisi başlamaz. Süren
        // tarama en çok StopScanWait beklenir; önceden beklenmiyordu, bu arada bağlanan disk hiç bırakılmadan kalıyordu.
        lock (_gate) _disposed = true;
        _devStopSignal.Set();
        EndRecoveryOf(null, RecoveryJob.EndReason.ServiceStopped, wait: true);
        bool scanHeld = _scanLock.TryEnter(StopScanWait);
        try
        {
            // Önce bütün yazma oturumları PARALEL kaydedilir (1.9.1; bekletilmiş oturum hariç: sürücüsü commit etmez), sonra sırayla
            // bırakılır (Close'ta değişiklik kalmadı: yalnız blok 0). Kapanış Windows'un hizmet bekleme süresine (~5 sn) sığsın; önceden
            // her disk kendi commit'ini sırayla yapıyordu.
            List<List<ApfsWritableFileSystem>> sessions;
            lock (_gate) sessions = [.. _disks.Values.SelectMany(d => d.Writes.Keys.Select(p => WritableFileSystems(d, p)))];
            Parallel.ForEach(sessions, fsList =>
            {
                foreach (var fs in fsList)
                {
                    try { fs.CommitIfDirty(); }
                    catch (Exception e) { ServiceLog.Write(WinText.T("Svc.WritableUnmountError", "-", e.Message)); }
                }
            });
            List<string> keys;
            lock (_gate) keys = [.. _disks.Keys];
            foreach (var k in keys) ReleaseDisk(k, WinText.U("Release.ServiceStopped"), rememberReleased: false, closeKind: "service-stop");
            lock (_gate)
            {
                foreach (var d in _removing.Values) d.RemovalWatch?.Dispose();
                _removing.Clear();
            }
        }
        finally
        {
            if (scanHeld) _scanLock.Exit();
            DropHandover(logUnused: false);
        }
    }
}
