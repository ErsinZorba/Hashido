using System.Text.Json.Nodes;
using Apfs.Diagnostics;
using Apfs.Mount;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Sessiz güncellemenin disk durumu (1.9.5, surum195Plan P3.4) ----------------

    private int _operations; // süren kilit açma / çıkarma / yazmaya geçiş isteği (kanal; Interlocked)

    /// <summary>Kanaldan gelen disk işi sürüyor (kilit açma, çıkarma, yazmaya aç/kapat): bitene dek sessiz kurulum başlamaz.</summary>
    public IDisposable Operation()
    {
        Interlocked.Increment(ref _operations);
        return new OperationScope(this);
    }

    private sealed class OperationScope(MountManager owner) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Decrement(ref owner._operations); }
    }

    /// <summary>
    /// Sessiz kurulum kararı için disklerin durumu: disk sayısı, yazma oturumu (ya da süren geçiş), bütün açık tanıtıcılar (boşta olanlar
    /// dahil) ve son kullanımdan beri geçen süre (son açılış/okuma/yazma; yeni takılan disk ve yeniden bağlanan bölüm de
    /// "kullanıldı" sayılır: <see cref="TrackedDisk.LastActivity"/>). Açık disk görüntüsü (<see cref="BusyMarker"/>) ve kurtarma da süren iştir (1.9.8).
    /// </summary>
    public ServiceDiskState UpdateDiskState()
    {
        long now = Environment.TickCount64;
        int disks, open = 0;
        bool writable, recovering;
        long idleMs = long.MaxValue;
        lock (_gate)
        {
            disks = _disks.Count;
            recovering = _recovery is { Running: true };
            writable = _disks.Values.Any(d => d.Writes.Count > 0 || d.Switching.Count > 0);
            foreach (var d in _disks.Values)
            {
                idleMs = Math.Min(idleMs, Math.Max(0, now - d.LastActivity));
                foreach (var v in d.Volumes)
                {
                    open += (v.Mount?.FileSystem.OpenFileCount ?? 0) + (v.WritableMount?.FileSystem.OpenFileCount ?? 0);
                    foreach (long last in new[] { v.Mount?.FileSystem.LastIoTicks, v.WritableMount?.FileSystem.LastIoTicks }.OfType<long>())
                        if (last > long.MinValue / 2) idleMs = Math.Min(idleMs, Math.Max(0, now - last));
                }
            }
        }
        var idle = idleMs == long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(idleMs);
        return new ServiceDiskState(disks, writable, open, idle, recovering || Volatile.Read(ref _operations) > 0 || BusyMarker.IsHeld());
    }

    /// <summary>Yalnız geliştirme modu ("dev-disk-state"): disklerin son kullanımını <paramref name="ageMs"/> geriye alır, sonra durumu verir.</summary>
    public ServiceDiskState DevDiskState(int ageMs)
    {
        if (_imageSources is not null)
            lock (_gate) foreach (var d in _disks.Values) d.AgeActivity(Math.Max(0, ageMs));
        return UpdateDiskState();
    }

    /// <summary>
    /// Yalnız geliştirme modu ("dev-identity-fail"): sıradaki <paramref name="count"/> kimlik okuması hata verir
    /// (<paramref name="timedOut"/>: okuma süresi dolmuş gibi; <paramref name="comparing"/>: kimlik değil, uyanıştaki checkpoint karşılaştırması).
    /// </summary>
    public void DevIdentityFail(int count, bool timedOut, bool comparing)
    {
        if (_imageSources is null) return;
        _devIdentityTimeouts = timedOut;
        Interlocked.Exchange(ref (comparing ? ref _devCompareFailures : ref _devIdentityFailures), Math.Clamp(count, 0, 100));
    }

    /// <summary>
    /// Yalnız geliştirme modu ("dev-device-event"): görüntü diskinin tanıtıcı kayıtlarına Windows'un aygıt olayı gelmiş gibi. Yalnız CANLI
    /// kayda iletilir (gerçekte de bırakılmış kayda olay gelmez); hiçbiri canlı değilse false.
    /// </summary>
    public bool DevDeviceEvent(string diskKey, int action)
    {
        List<DeviceNotifications.Registration> watches;
        lock (_gate) watches = [.. _devWatches.GetValueOrDefault(diskKey) ?? []];
        bool delivered = false;
        foreach (var w in watches) delivered |= w.Deliver((DeviceNotifications.NotifyAction)action);
        return delivered;
    }

    /// <summary>Yalnız geliştirme modu: görüntü disk → açılmış taklit tanıtıcı kayıtları (<see cref="_gate"/> altında).</summary>
    private readonly Dictionary<string, List<DeviceNotifications.Registration>> _devWatches = new(StringComparer.OrdinalIgnoreCase);

    private DeviceNotifications.Registration DevWatch(string diskKey, Action<DeviceNotifications.NotifyAction> onEvent)
    {
        var watch = new DeviceNotifications.Registration(onEvent);
        lock (_gate)
        {
            if (!_devWatches.TryGetValue(diskKey, out var list)) _devWatches[diskKey] = list = [];
            list.Add(watch);
        }
        return watch;
    }

    /// <summary>
    /// Yalnız geliştirme modu (testler): <c>APFS_DEV_CONTAINER_FAIL_FILE</c>'daki dosya durdukça APFS bölümü salt okunur bağlanmak için
    /// açılamaz (okuma hatası; diskin kimliği okunur). Her deneme günlükte bir satır.
    /// </summary>
    private void DevContainerFail()
    {
        if (_imageSources is null || Environment.GetEnvironmentVariable("APFS_DEV_CONTAINER_FAIL_FILE") is not { Length: > 0 } flag || !File.Exists(flag)) return;
        ServiceLog.Write("APFS_DEV_CONTAINER_FAIL_FILE");
        throw new ApfsException(ApfsErrorCode.IoError, "APFS_DEV_CONTAINER_FAIL_FILE");
    }

    // ---------------- Raporlama ----------------

    /// <summary>
    /// Olay: ortak alanlar + diskin aygıt bilgileri + (bölüm verildiyse) kapsayıcının yapı bilgileri. Yalnız sayılar ve sabit
    /// simgeler; disk/birim adı, yol, ileti GİRMEZ (<see cref="ReportEvents"/>).
    /// </summary>
    private JsonObject Event(string type, string result, TrackedDisk disk, int? container, ContainerFacts? facts = null)
    {
        if (facts is null && container is int p) lock (_gate) facts = disk.ContainerFacts.GetValueOrDefault(p);
        return ReportEvents.Create(type, result, "service").WithDisk(disk.Facts, facts);
    }

    /// <summary>
    /// Hata olayı (1.9.9): izin varsa kuyruğa, yoksa kullanıcıya sorulmak üzere yalnız belleğe (<see cref="ReportRecorder.RecordProblem"/>).
    /// Bu arada bırakılan diskte ya da uykuda düşen iş (<paramref name="ask"/> false) sorulmaz, izin varsa yine raporlanır.
    /// </summary>
    /// <param name="text">Bu sorunun kullanıcıya zaten söylenen cümlesi (ekranda gösterilir, rapora girmez).</param>
    private void Problem(TrackedDisk disk, int container, string? text, Func<JsonObject> build, bool ask = true)
    {
        if (_reports is null) return;
        if (!ask || disk.Released.IsCancellationRequested)
        {
            _reports.Record(build);
            return;
        }
        _reports.RecordProblem(build, HeldProblems.Partition(disk.Key, container), text);
        if (disk.Released.IsCancellationRequested) _reports.Held.Removed(disk.Key, PulledProblemWindow); // tam o sırada bırakıldı
    }

    /// <summary>İş başardı: aynı bölümün aynı türden bekleyen sorunu sorulmaz.</summary>
    private void ProblemSolved(TrackedDisk disk, int container, string type) => _reports?.Held.Solved(HeldProblems.Partition(disk.Key, container), type);

    /// <summary>Diski çekilmeden önceki bu süredeki sorunlar kablonun sonucu sayılır (15 sn'lik taramadan uzun).</summary>
    private static readonly TimeSpan PulledProblemWindow = TimeSpan.FromSeconds(20);

    // ---------------- Durum ve bildirimler ----------------

    private int _statusTrimLogged; // disk listesinin kırpıldığı günlüğe bir kez

    public StatusResponse Status(long since)
    {
        List<DiskStatus> all;
        List<Notice> notices;
        long lastId;
        lock (_gate)
        {
            // Diskten gelen metinler sınırlı ve gösterilebilir (1.9.1): ad ≤ 255, ileti ≤ 1 024, başlık ≤ 256 karakter
            all = _disks.Values.Select(d => new DiskStatus(d.Key, d.Key, PipeProtocol.ClampDiskDescription(d.Description),
                d.Volumes.OrderBy(v => v.ContainerIndex).ThenBy(v => v.Index)
                    .Select(v => new VolumeStatus(v.Index, PipeProtocol.ClampVolumeName(v.Name), v.State, v.Mount?.MountPoint ?? v.WritableMount?.MountPoint,
                        PipeProtocol.ClampHint(v.Hint), PipeProtocol.ClampVolumeMessage(v.Message),
                        Writable: v.WritableMount is not null, Container: v.ContainerIndex,
                        WriteBlockReason: d.WriteBlockReasons.GetValueOrDefault(v.ContainerIndex),
                        Uuid: v.Uuid?.ToString(), VolumeGuid: v.WritableMount?.VolumeGuid, Format: v.Format,
                        Snapshots: v.Mount?.FileSystem.SnapshotCount ?? 0, SnapshotFolder: v.Mount?.FileSystem.SnapshotFolderName,
                        Damaged: v.State == VolumeStatus.Failed && v.FailureCode != nameof(ApfsErrorCode.Unsupported))).ToList(),
                Writable: d.Writes.Count > 0,
                WriteBlockReason: d.WriteBlockReasons.OrderBy(r => r.Key).Select(r => r.Value).FirstOrDefault())).ToList();
            notices = _notices.Where(n => n.Id > since).ToList();
            lastId = _noticeId;
        }
        // Disk listesi bütçeyle (1.9.1; diskler hep, birimler bütçe dolana dek) ve bildirimler bayt bütçesiyle (en yeniler kalır;
        // LastNoticeId değişmez): yanıt istemcinin sınırını aşınca tepsi hizmetten kopuyordu
        var disks = PipeProtocol.DisksWithinBudget(all, out int omitted);
        if (omitted > 0 && Interlocked.Exchange(ref _statusTrimLogged, 1) == 0)
            ServiceLog.Write(WinText.T("Svc.StatusTrimmed", omitted));
        return new StatusResponse(disks, PipeProtocol.NewestWithinBudget(notices), lastId, _instance);
    }

    /// <param name="throttleKey">Aynı ileti (ör. bozuk bir dosyaya tekrar tekrar erişim) bir dakikada bir kez yazılır: hem
    /// günlükte hem bildirimde.</param>
    /// <param name="queueKey">Bildirim kuyruğunu ayrıca seyreltir: bu anahtarla <paramref name="queueWindow"/> içinde en çok bir
    /// bildirim (ör. birim başına dosya hataları; ileti dosya adı içerdiği için her dosya ayrı ileti). Günlük yalnız
    /// <paramref name="throttleKey"/>'e bağlıdır; ayrıntı kaybolmaz.</param>
    /// <param name="requested">Kullanıcının istediği işin sonucu (<see cref="Notice.Requested"/>; tepsi "yalnız önemli bildirimler"de
    /// de gösterir). Yalnız Güvenle çıkar ve yazmaya aç/kapat yanıtlarında true.</param>
    /// <param name="inPlace">Sonuç isteyen pencerede de görünür (<see cref="Notice.InPlace"/>; tepsi penceresi öndeyse bildirim
    /// gösterilmez). Yalnız yazmaya aç/kapat yanıtlarında true; Güvenle çıkar'da değil.</param>
    private void AddNotice(string level, string text, string? throttleKey = null, string? queueKey = null, TimeSpan queueWindow = default,
        bool requested = false, bool inPlace = false)
    {
        lock (_gate)
        {
            if (throttleKey is not null && !_recentNotices.TryMark(throttleKey, TimeSpan.FromMinutes(1))) return;
            bool queue = queueKey is null || _recentQueued.TryMark(queueKey, queueWindow);
            if (queue)
            {
                // Kuyruktaki metin kısaltılır (tek bildirim yanıt bütçesine sığsın); günlüğe tamamı
                // Diskten gelen ad ve iletideki denetim/yön karakterleri gösterilmez (1.9.1; günlükte kaçışlı)
                _notices.Add(new Notice(++_noticeId, level, PipeProtocol.ClampNoticeText(Apfs.Util.TextSafety.ForDisplay(text)), DateTime.Now, requested, inPlace));
                if (_notices.Count > 200) _notices.RemoveAt(0);
            }
        }
        ServiceLog.Write($"[{level}] {text}");
    }

    /// <summary>
    /// Birimin dosya hatası bildirimleri bu sürede en çok bir kez (günlükte hepsi; bkz. <see cref="AddNotice"/>). Değişiklik
    /// kaybı (<see cref="ApfsWritableFileSystem.ChangeLost"/>) buraya girmez (1.6.4).
    /// </summary>
    private static readonly TimeSpan FileErrorNoticeWindow = TimeSpan.FromMinutes(10);

    private void OnFileError(TrackedDisk disk, string volumeName, string volumeKey, string msg) =>
        AddNotice("uyarı", $"{disk.Description} \"{volumeName}\": {msg}", throttleKey: msg, queueKey: volumeKey, queueWindow: FileErrorNoticeWindow);

    /// <summary>
    /// Disk başlığı (tepsi, menü, bildirimler). Boyut birim satırı ve Gezgin gibi ikili birimle, tek biçimleyiciden
    /// (<see cref="SizeText"/>; 1.7.1'e dek ondalıktı: 1 TB disk "1000,2 GB", birim satırı "931 GB"). Sayı biçimi isteyenin bölge
    /// ayarı (önceden hizmetin sistem yereli: birim satırı "1,81 TB" iken başlık "1.81 TB" olabiliyordu).
    /// </summary>
    /// <param name="model">Aygıtın anlamlı adı (1.9.6): verildiyse "&lt;ad&gt; (&lt;boyut&gt;)", yoksa numaralı başlık.</param>
    private static string DescribeDisk(string key, long length, string? model = null)
    {
        string size = SizeText.Format(length, ServiceLanguage.Format);
        if (model is not null) return $"{model} ({size})";
        return key.StartsWith("PhysicalDrive", StringComparison.OrdinalIgnoreCase) ? WinText.U("Disk.PhysicalName", key[13..], size) : $"{Path.GetFileName(key)} ({size})";
    }
}
