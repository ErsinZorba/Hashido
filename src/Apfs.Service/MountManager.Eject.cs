using System.Runtime.CompilerServices;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Çıkarma ----------------

    /// <summary>
    /// Tepsideki "Güvenle çıkar": birimleri ayırır, disk tanıtıcısını kapatır ve diskin çıkarılabilir üst aygıtını Windows'a
    /// çıkarttırır. Windows reddederse (başka bir program diski kullanıyorsa) disk yeniden bağlanır ve neden bildirilir.
    /// </summary>
    /// <param name="force">false ise diskte açık dosya veya süren kopyalama varken hiçbir şey yapılmaz, Busy yanıtı döner.</param>
    public UnlockResponse Eject(string diskKey, bool force = false)
    {
        TrackedDisk? disk;
        bool recovering;
        lock (_gate) (disk, recovering) = (_disks.GetValueOrDefault(diskKey), IsRecovering(diskKey));
        if (disk is null) return new UnlockResponse(false, WinText.U("Disk.Gone"));
        if (recovering)
        {
            if (!force) return new UnlockResponse(false, WinText.U("Recovery.EjectBusy", disk.Description), Busy: true);
            EndRecoveryOf(diskKey, RecoveryJob.EndReason.DiskGone, wait: true); // kendi tutamağı çıkarmayı reddettirirdi
        }
        List<string> busy = force ? [] : BusyAfterSecondLook(disk);
        List<Action<bool>> refuseOpens = [];
        if (busy.Count == 0)
        {
            // Ayırma kararı verildi: yeni açılışlar reddedilir — karar ile ayırma arasında başlayan kopyalama yarıda
            // kesilmesin, hiç başlamasın. Denetimi reddin açılmasından önce geçmiş, henüz sayılmamış açılışlar biter (en çok
            // OpeningWaitMs); sonra açık dosya varsa yine "kullanımda" ve açılışlar geri açılır. Uyarı verilecekse ret hiç açılmaz:
            // kullanıcıya "kopyalama sürüyor" sorulurken kopyanın sonraki dosyası reddedilmesin.
            lock (_gate) refuseOpens = OpenGates(disk);
            foreach (var refuse in refuseOpens) refuse(true);
            bool settled = WaitForOpens(disk);
            if (!force)
                lock (_gate)
                    busy = settled
                        ? [.. disk.Volumes.Where(v => OpenFiles(v) > 0).Select(VolumeLabel)]
                        : [.. disk.Volumes.Where(v => OpenFiles(v) + Opening(v) > 0).Select(VolumeLabel)];
        }
        if (busy.Count > 0)
        {
            foreach (var refuse in refuseOpens) refuse(false);
            ServiceLog.Write(WinText.T("Svc.EjectDeferred", diskKey, string.Join(", ", busy)));
            _reports?.Record(() => Event("eject", "busy", disk, null));
            return new UnlockResponse(false,
                WinText.U("Eject.Busy", disk.Description, string.Join(", ", busy)), Busy: true);
        }
        // Yalnız geliştirme modu (testler): karar ile ayırma arasındaki pencereyi genişletir (bu arada açılış reddedilmeli)
        DevPause("APFS_DEV_EJECT_DELAY_MS");

        DiskEjector.Target? target = null;
        if (_imageSources is null && diskKey.StartsWith("PhysicalDrive", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(diskKey.AsSpan(13), out int number))
            target = _ejector.Find(number);
        else if (_ejector is DevEjector dev)
            target = dev.Find(0);

        // Yalnız denetlenen disk nesnesi (ikinci bakış sırasında çekilip yeniden takılan diskin yerine geçen yeni nesne değil)
        var saveFailed = new StrongBox<bool>();
        if (!ReleaseDisk(diskKey, "", rememberReleased: true, notify: false, closeKind: "eject", expected: disk, saveFailed: saveFailed))
            return new UnlockResponse(false, WinText.U("Disk.Gone"));
        if (target is not { Removable: true })
        {
            _reports?.Record(() => Event("eject", "detached", disk, null));
            // Kayıt düştüyse yalnız "kaydedilemedi" uyarısı kalır: yanında "bırakıldı" iki ayrı sonuç gibi okunuyordu
            if (!saveFailed.Value) AddNotice("bilgi", WinText.U("Notice.Detached", disk.Description), requested: true);
            return new UnlockResponse(true, WinText.U("Eject.Detached"));
        }
        // Windows aygıtta başkasının açık tanıtıcısı varken reddeder (ölçüldü: aynı diskte Windows'un bağladığı başka bölümde açık
        // dosya; başka bir programın diskin kendisine açtığı tanıtıcı). Tanıtıcı geçici olabilir (virüs taraması, disk izleme aracı):
        // kısa aralıkla birkaç kez denenir. Windows bazı retleri saniyeler sonra verir; kullanıcı uzun beklemesin diye yeniden deneme
        // yalnız ilk denemeden beri EjectRetryWindowMs geçmediyse yapılır. Her ret günlüğe yazılır; hepsi reddedilirse son reddin kodu
        // rapora girer ve disk yeniden bağlanır.
        DiskEjector.Result result = default;
        long firstAttempt = Environment.TickCount64;
        for (int attempt = 1; attempt <= EjectAttempts; attempt++)
        {
            if (attempt > 1)
            {
                if (Environment.TickCount64 - firstAttempt > EjectRetryWindowMs) break;
                Thread.Sleep(EjectRetryMs);
            }
            result = _ejector.Eject(target);
            if (result.AlreadyRemoved) ServiceLog.Write(WinText.T("Svc.EjectAlreadyRemoved", diskKey));
            if (result.Ok) break;
            ServiceLog.Write(WinText.T("Svc.EjectRefused", diskKey, result.Error));
        }
        string? refusal = result.Ok ? null : result.Code;
        _reports?.Record(() => Event("eject", refusal is null ? "ok" : "fail", disk, null).WithCode(refusal));
        if (result.Ok)
        {
            // Bırakılan diskteki gibi: kayıt düştüyse yalnız "kaydedilemedi" uyarısı kalır (disk yine de çıkarıldı, yanıt başarı)
            if (!saveFailed.Value) AddNotice("bilgi", WinText.U("Notice.Ejected", disk.Description), requested: true);
            return new UnlockResponse(true, WinText.U("Eject.Ejected"));
        }
        string? error = result.Error;
        lock (_gate) _released.Remove(diskKey);
        QueueRescan();
        return new UnlockResponse(false, WinText.U("Eject.Remounting", error));
    }

    private static List<string> BusyVolumes(TrackedDisk disk, int? container = null) =>
        [.. disk.Volumes.Where(v => container is null || v.ContainerIndex == container)
            .Where(v => v.Mount?.FileSystem.IsBusy == true || v.WritableMount?.FileSystem.IsBusy == true)
            .Select(VolumeLabel)];

    private static string VolumeLabel(TrackedVolume v) => $"{v.Mount?.MountPoint ?? v.WritableMount?.MountPoint} \"{v.Name}\"";

    /// <summary>
    /// Güvenle çıkar'ın ikinci bakışının en uzun süresi ve "sessiz" sayılan süre. Sessizlik ilk bakışınkiyle (IsBusy) aynı
    /// 3 sn: dosyalar arasında 1–3 sn duraklayan kopya (yavaş hedef, her dosyayı tarayan virüs koruması) eskisi gibi yakalanır.
    /// </summary>
    private const int SecondLookMs = 4500, QuietMs = 3000;

    /// <summary>Windows çıkarmayı reddederse toplam deneme sayısı, denemeler arası bekleme ve yeniden denemenin yapılacağı süre.</summary>
    private const int EjectAttempts = 3, EjectRetryMs = 700, EjectRetryWindowMs = 4000;

    /// <summary>Reddi açtıktan sonra süren açılışların bitmesi için en uzun bekleme.</summary>
    private const int OpeningWaitMs = 5000;

    /// <summary>
    /// Çıkarmayı durduran açık dosyalar (1.9.3): kopyalama/yazma tanıtıcıları ve yakın zamanda açılmış ya da okunmuş olanlar. Uzun
    /// süredir boşta duran salt okunur açılış (duraklatılmış oynatıcı, açık unutulmuş belge) sayılmaz; bkz. <see cref="Apfs.Mount.HandleActivity"/>.
    /// </summary>
    private static int OpenFiles(TrackedVolume v) => (v.Mount?.FileSystem.ActiveFileCount ?? 0) + (v.WritableMount?.FileSystem.ActiveFileCount ?? 0);
    private static int Opening(TrackedVolume v) => (v.Mount?.FileSystem.OpeningCount ?? 0) + (v.WritableMount?.FileSystem.OpeningCount ?? 0);

    /// <summary>Diskin bütün sürücülerinde süren açılışlar bitene dek bekler (en çok <see cref="OpeningWaitMs"/>); bittiyse true.</summary>
    private bool WaitForOpens(TrackedDisk disk)
    {
        long until = Environment.TickCount64 + OpeningWaitMs;
        while (true)
        {
            int opening;
            lock (_gate) opening = disk.Volumes.Sum(Opening);
            if (opening == 0) return true;
            if (Environment.TickCount64 >= until) return false;
            Thread.Sleep(10);
        }
    }

    /// <summary>
    /// Güvenle çıkar'ın meşguliyet denetimi (1.8.2). İlk bakış: etkin açık dosya ya da son 3 sn'de okuma; meşgul
    /// görünürse uyarmadan önce kısa bir ikinci bakış: Gezgin'in önizleme/küçük resmi ya da virüs taraması dosyayı birkaç yüz ms
    /// açık tutup okur ve bırakır, önceden "kopyalama sürüyor gibi" yanlış alarmı veriyordu. En çok <see cref="SecondLookMs"/>
    /// beklenir; açık dosya kalmadıysa ve son <see cref="QuietMs"/>'de okuma/yazma olmadıysa meşgul değil. Kopya sürerse (yeni
    /// okuma, açık dosya) ve okumayı sürdüren uzun yaşayan tanıtıcıda uyarı verilir; uzun süredir boşta duran açık dosya (1.9.3)
    /// hiçbir bakışta meşgul sayılmaz.
    /// </summary>
    /// <param name="container">Yalnız bu APFS bölümünün birimleri ("Salt okunura dön" / "Yazmaya izin ver"; 1.9.1); null = bütün disk.</param>
    private List<string> BusyAfterSecondLook(TrackedDisk disk, int? container = null)
    {
        List<string> busy;
        lock (_gate) busy = BusyVolumes(disk, container);
        if (busy.Count == 0) return busy;
        long until = Environment.TickCount64 + SecondLookMs;
        while (true)
        {
            Thread.Sleep(100);
            long now = Environment.TickCount64;
            lock (_gate)
                busy = [.. disk.Volumes.Where(v => container is null || v.ContainerIndex == container)
                    .Where(v => OpenFiles(v) > 0
                        || now - Math.Max(v.Mount?.FileSystem.LastIoTicks ?? long.MinValue / 2, v.WritableMount?.FileSystem.LastIoTicks ?? long.MinValue / 2) < QuietMs)
                    .Select(VolumeLabel)];
            if (busy.Count == 0 || now >= until) return busy;
        }
    }

    /// <summary>Diskin bağlı bütün sürücülerinin (iki tür) yeni açılışları reddetme anahtarları (<see cref="_gate"/> altında).</summary>
    private static List<Action<bool>> OpenGates(TrackedDisk disk)
    {
        var list = new List<Action<bool>>();
        foreach (var v in disk.Volumes)
        {
            if (v.Mount?.FileSystem is { } ro) list.Add(x => ro.RefuseOpens = x);
            if (v.WritableMount?.FileSystem is { } rw) list.Add(x => rw.RefuseOpens = x);
        }
        return list;
    }
}
