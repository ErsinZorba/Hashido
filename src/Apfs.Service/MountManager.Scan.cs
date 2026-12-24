using Apfs.IO;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Tarama ----------------

    /// <summary>
    /// Taramalar tek tek çalışır: disk ancak bütün birimleri bağlandıktan sonra <see cref="_disks"/>'e girer; aynı anda iki tarama
    /// (zamanlanmış + "Yeniden tara", ya da hata yollarındaki yeniden tarama) onu ikisi de yeni sanıp birimleri iki kez bağlıyordu.
    /// Bekleyen ikinci tarama ilki bitince diski listede görür.
    /// </summary>
    private readonly Lock _scanLock = new();

    /// <summary>Yeni diskleri bağlar, kaybolanları temizler.</summary>
    public void Rescan()
    {
        lock (_scanLock) RescanCore();
    }

    private readonly Lock _rescanQueue = new();
    /// <summary>Henüz başlamamış birleşik tarama (<see cref="_rescanQueue"/> altında); yeni "Yeniden tara" istekleri buna katılır.</summary>
    private TaskCompletionSource? _nextRescan;
    private bool _rescanWorkerRunning;

    /// <summary>
    /// Kanaldan "Yeniden tara" (1.9.1): istekler birleşir. Süren birleşik tarama varsa onun bitişi, sonra bu istekten SONRA başlayan
    /// TEK tarama beklenir; o tarama başlamadan gelen bütün istekler aynısını bekler (aynı <see cref="TaskCompletionSource"/>).
    /// Önceden her istek bir havuz iş parçacığını <see cref="_scanLock"/>'ta bekletip ayrı tarama yapıyordu (N istek → N iş parçacığı).
    /// Tarama arka plan işidir: isteğin dili/biçimi taşınmaz (kuyruk <c>UnsafeQueueUserWorkItem</c>), hata günlüğe yazılır ve
    /// bekleyenlerin her biri yine tek yanıt alır.
    /// </summary>
    public Task RescanAsync()
    {
        lock (_rescanQueue)
        {
            var next = _nextRescan ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_rescanWorkerRunning)
            {
                _rescanWorkerRunning = true;
                ThreadPool.UnsafeQueueUserWorkItem(_ => RunRescans(), null); // arka plan işi: çağıranın dili/biçimi taşınmaz
            }
            return next.Task;
        }
    }

    /// <summary>Bekleyen birleşik taramaları sırayla yapar (tek iş parçacığı); bekleyen kalmayınca biter.</summary>
    private void RunRescans()
    {
        while (true)
        {
            TaskCompletionSource current;
            lock (_rescanQueue)
            {
                if (_nextRescan is null)
                {
                    _rescanWorkerRunning = false;
                    return;
                }
                current = _nextRescan;
                _nextRescan = null; // bundan sonra gelen istek bir sonraki taramayı bekler
            }
            try
            {
                DevPause("APFS_DEV_RESCAN_DELAY_MS"); // yalnız geliştirme modu: birleşik tarama süresini uzatır, her tarama günlükte bir satır
                try { Rescan(); }
                catch (Exception e) { ServiceLog.Write(WinText.T("Svc.ScanError", e.Message)); }
            }
            finally { current.TrySetResult(); }
        }
    }

    private void RescanCore()
    {
        foreach (var (key, open) in EnumerateSources())
        {
            lock (_gate)
            {
                if (_disposed) return; // hizmet durduruluyor
                if (_disks.ContainsKey(key) || _released.Contains(key)) continue;
            }
            IBlockDevice? device = null;
            bool mac = false; // üstünde Mac bölümü görüldü
            try
            {
                device = open();
                if (device is null) { ForgetUnreadable(key); continue; }
                var survey = PartitionLocator.Survey(device);
                if (survey.Apfs.Count == 0 && survey.Hfs.Count == 0)
                {
                    ForgetUnreadable(key);
                    device.Dispose();
                    continue;
                }
                mac = true;
                if (AttachDisk(key, device)) device = null; // sahipliği TrackedDisk'e geçti (durdurulurken yayımlanmadıysa finally bırakır)
                ForgetUnreadable(key);
            }
            catch (ApfsException e) when (e.Code is ApfsErrorCode.NotFound or ApfsErrorCode.AccessDenied)
            {
                // disk yok veya erişilemiyor: sessizce geç
                ForgetUnreadable(key);
            }
            catch (Exception e)
            {
                OnDiskUnreadable(key, e, mac);
            }
            finally
            {
                device?.Dispose();
            }
        }
        if (CheckForRemovedDisks()) ScanRequested?.Invoke();
    }

    /// <summary>Aygıtın anlamlı adı; geliştirme modunda görüntülerin adı <c>APFS_DEV_DISK_MODEL</c>'den (hepsine aynı).</summary>
    private string? ModelOf(IBlockDevice device) => DiskName.Meaningful(device is RawDiskDevice raw ? raw.Model
        : _imageSources is not null ? Environment.GetEnvironmentVariable("APFS_DEV_DISK_MODEL") : null);

    /// <summary>
    /// Takılı iki diskin başlığı aynı olmasın: aynı ad + boyutlu diskler numaralı başlığa döner.
    /// <see cref="_gate"/> altında; disk listesi her değiştiğinde.
    /// </summary>
    private void RefreshNameClashes()
    {
        var counts = _disks.Values.Select(d => (d.Model, d.Length))
            .Where(k => k.Model is not null).GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
        foreach (var d in _disks.Values) d.NameClash = d.Model is not null && counts[(d.Model, d.Length)] > 1;
    }

    /// <summary>Henüz listeye girmemiş disk, takılı birinin adını ve boyutunu taşıyor mu (<see cref="_gate"/> altında).</summary>
    private bool ClashesWithTracked(string? model, long length) => model is not null
        && _disks.Values.Any(d => d.Model == model && d.Length == length);

    /// <summary>
    /// Takılan diskin aygıtı birkaç saniye hazır olmayabilir (ARM sanal makinesinde her takışta "Var olmayan bir aygıt", disk
    /// 5–16 sn sonra bağlanıyordu). İlk okuma hatasından sonra bu süre boyunca uyarı yerine sessizce (1 sn gecikmeli tarama
    /// isteğiyle) yeniden denenir; süre dolunca uyarı eskisi gibi çıkar ve 15 sn'lik zamanlayıcıya dönülür. Boş kart okuyucu yuvası (1.9.9)
    /// arıza değildir: süre dolunca da uyarı ve günlük satırı yok.
    /// </summary>
    private static readonly TimeSpan UnreadableGrace = TimeSpan.FromSeconds(20);

    /// <summary>Disk anahtarı → okunamadığı ilk an (<see cref="Environment.TickCount64"/>, <see cref="_gate"/> altında) ve o an yuvası boş
    /// muydu; okunabilince ya da kaybolunca silinir. Boş yuva başka bir hata vermeye başlarsa (kart takıldı) süre baştan başlar.</summary>
    private readonly Dictionary<string, (long Since, bool NoMedium)> _unreadableSince = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="mac">Mac bölümü bulundu ama disk bağlanamadı: okunamayan diskten farklı olarak rapor olayı da olur (1.9.9).</param>
    private void OnDiskUnreadable(string key, Exception e, bool mac)
    {
        long now = Environment.TickCount64; // tekdüze saat
        bool first, warn = false, noMedium = RawDiskDevice.IsNoMedium(e);
        TimeSpan elapsed;
        lock (_gate)
        {
            first = !_unreadableSince.TryGetValue(key, out var known) || (known.NoMedium && !noMedium);
            if (first) known.Since = now;
            _unreadableSince[key] = known = (known.Since, noMedium);
            elapsed = TimeSpan.FromMilliseconds(now - known.Since);
            if (noMedium) _unreadableWarned.Remove(key); // kart çıkarıldı: sıradaki kartın uyarısı onunkine sayılmasın
            else if (elapsed >= UnreadableGrace) warn = _unreadableWarned.Add(key);
        }
        if (elapsed < UnreadableGrace)
        {
            if (first) ServiceLog.Write(WinText.T("Svc.DiskNotReady", key, (int)UnreadableGrace.TotalSeconds, e.Message));
            ScanRequested?.Invoke();
            return;
        }
        if (noMedium) return;
        // Okunamaz kaldığı sürece BİR kez (önceden takılı kaldıkça dakikada bir yineleniyordu); AddNotice kilit dışında
        string text = WinText.U("Notice.DiskUnreadable", key, e.Message), level = "uyarı"; // Notice.Level protokol anahtarı
        if (warn)
        {
            AddNotice(level, text);
            var (code, detail) = ReportEvents.Failure(e);
            if (mac) _reports?.RecordProblem(() => ReportEvents.Create("mount", "fail", "service").WithCode(code).WithDetail(detail), HeldProblems.Partition(key, 0), text);
        }
        else
        {
            // Sonraki hatalar yalnız günlüğe, önceki gibi dakikada bir (hata iletisi değişse de iz kalsın)
            bool log;
            lock (_gate) log = _recentNotices.TryMark("unreadable#" + key, TimeSpan.FromMinutes(1));
            if (log) ServiceLog.Write($"[{level}] {text}"); // AddNotice'in günlük satırıyla aynı biçim
        }
    }

    /// <summary>Okunamadığı için uyarılmış diskler (<see cref="_gate"/> altında); okunabilince ya da kaybolunca silinir.</summary>
    private readonly HashSet<string> _unreadableWarned = new(StringComparer.OrdinalIgnoreCase);

    private void ForgetUnreadable(string key)
    {
        lock (_gate)
        {
            _unreadableSince.Remove(key);
            _unreadableWarned.Remove(key);
        }
    }

    private IEnumerable<(string Key, Func<IBlockDevice?> Open)> EnumerateSources()
    {
        if (_imageSources is not null)
        {
            // Yalnız geliştirme modu (testler): her görüntünün ilk N açılışı okuma hatası verir (takılan diskin aygıtı henüz
            // hazır değil). Her deneme günlüğe yazılır; testler tarama sıklığını buradan sayar. APFS_DEV_OPEN_ERROR="nomedium@<dosya>": dosya
            // durdukça hata "yuvada ortam yok" (boş kart okuyucu), sonra sıradan okuma hatası.
            int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_OPEN_FAILURES"), out int failures);
            foreach (var path in _imageSources)
                yield return (path, () =>
                {
                    if (failures > 0)
                    {
                        int n;
                        lock (_gate) n = _devOpenAttempts[path] = _devOpenAttempts.GetValueOrDefault(path) + 1;
                        if (n <= failures)
                        {
                            ServiceLog.Write($"APFS_DEV_OPEN_FAILURES #{n}");
                            if (Environment.GetEnvironmentVariable("APFS_DEV_OPEN_ERROR") is { } error && error.StartsWith("nomedium@", StringComparison.Ordinal)
                                && File.Exists(error["nomedium@".Length..]))
                                throw new ApfsException(ApfsErrorCode.IoError, WinText.T("Raw.NoMedium", path));
                            throw new ApfsException(ApfsErrorCode.IoError, "APFS_DEV_OPEN_FAILURES");
                        }
                    }
                    return File.Exists(path) ? new FileImageDevice(path) : null;
                });
            yield break;
        }
        for (int n = 0; n < MaxPhysicalDrives; n++)
        {
            int disk = n;
            yield return ($"PhysicalDrive{disk}", () => new RawDiskDevice(disk));
        }
    }
}
