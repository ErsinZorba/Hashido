using Apfs.Container;
using Apfs.Mount;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Write;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Uyku (1.9.1; karar: kullanıcı 2026-11-25 "kaydet, salt okunura dön") ----------------

    /// <summary>Uykudan önce yazma oturumlarının kaydı için en uzun süre (sistem geri çağrıyı ~2 sn bekler).</summary>
    public static readonly TimeSpan SleepBudget = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Uyku başlıyor (PBT_APMSUSPEND; geri çağrının içinde, eşzamanlı). Güç dönemi artar (süren yazmaya açma oturumu yayımlamaz); her
    /// yazma oturumu işaretlenir ve ÖNCE bekletilir (değiştiren çağrılar ret, okuma sürer, zamanlayıcı/Flush commit etmez), SONRA
    /// bütçe içinde paralel kaydedilir (oturum kilidini en çok kalan süre kadar bekler); en sonda kapısı dondurulur: kayıt bütçeyi
    /// aşıp uyku sırasında yarıda kalırsa da aygıta bundan sonra tek bayt gitmez (önceki checkpoint sağlam). İşaret oturum bırakılana
    /// dek kalır; uyanışta (<see cref="ResumeFromSleep"/>) oturum diske yazmadan bırakılır.
    /// </summary>
    public void PrepareForSleep(TimeSpan budget)
    {
        long start = Environment.TickCount64;
        TimeSpan Remaining() => TimeSpan.FromMilliseconds(Math.Max(0, (long)budget.TotalMilliseconds - (Environment.TickCount64 - start)));
        var held = new List<(ContainerWrite Write, List<ApfsWritableFileSystem> Fs, bool Save)>();
        List<PowerGateDevice> gates;
        EndRecoveryOf(null, RecoveryJob.EndReason.Sleep); // beklemez; yalnız okur, uyanışta diskin aynı disk olduğu bilinmez
        lock (_gate)
        {
            _powerEpoch++;
            // Uyanışta yeniden belirecek diskler "bağlandı" demesin; uyanış iletisi gelmezse de en geç bu süre (ResumeFromSleep yeniler)
            _quietAttachUntil = Environment.TickCount64 + _quietAttachMs;
            _asleep = true;
            OweResumeChecks(); // zamanlanmış tarama uyanış iletisinden önce koşabilir: borç uykudan önce de yazılır
            foreach (var d in _disks.Values)
                foreach (var (p, w) in d.Writes)
                {
                    if (w.Sleep != SleepNone) continue; // (art arda ikinci uyku bildirimi) zaten işaretli
                    w.Sleep = SleepNotSaved;
                    var fsList = WritableFileSystems(d, p);
                    foreach (var fs in fsList) fs.SetWriteHold(true); // ÖNCE bekletme (bayrak işaretle aynı kilitte)
                    // Kimliği doğrulanmamış diske (bir kez okunamadı) uyku kaydı da yazılmaz (1.1.1 güvencesi; inceleme)
                    held.Add((w, fsList, !w.IdentityHold));
                }
            gates = [.. _liveGates]; // yayımlanmış + açılmakta + kapanmakta olan bütün oturumlar
        }
        DevHoldSessionsBusy(held.Select(h => h.Write.Session));
        // SONRA kayıt (oturum başına tek commit, bütün birimleri), paralel
        var saves = held.Select(h => h.Save && h.Fs.Count > 0
            ? Task.Run(() => h.Fs[0].CommitForSleep(Remaining(), () => !h.Write.IdentityHold)) // kilit altında yeniden: bu arada bekletildiyse yazma
            : Task.FromResult(false)).ToArray();
        try { Task.WaitAll(saves, Remaining()); } catch (AggregateException) { }
        // En sonda BÜTÜN kapılar birlikte donar, kapıyı geçmiş yazmalar tek beklemede beklenir; sonra sonuçlar okunur (bütçe sınırında
        // biten kayıt da sayılır: donmadan önce bitmiş olmalı)
        foreach (var g in gates) g.Freeze();
        long until = Environment.TickCount64 + Math.Max(100, (long)Remaining().TotalMilliseconds);
        int busy = gates.Count(g => !g.WaitIdle(TimeSpan.FromMilliseconds(Math.Max(0, until - Environment.TickCount64))));
        int saved = 0;
        lock (_gate)
            for (int i = 0; i < held.Count; i++)
                if (saves[i].IsCompletedSuccessfully && saves[i].Result) { held[i].Write.Sleep = SleepSaved; saved++; }
        ServiceLog.Write(WinText.T("Svc.PowerSuspend", held.Count, saved, Environment.TickCount64 - start, gates.Count, busy));
    }

    /// <summary>
    /// Yalnız geliştirme modu (testler, <c>APFS_DEV_SLEEP_BUSY_MS</c>): uyku kaydından önce her oturumun kilidini bu kadar süre tutan
    /// iş parçacığı başlatır (süren uzun bir yazmayı taklit eder; kayıt kilidi alamaz). Kilit alınınca döner.
    /// </summary>
    private void DevHoldSessionsBusy(IEnumerable<WriteSession> sessions)
    {
        if (_imageSources is null || !int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_SLEEP_BUSY_MS"), out int ms)) return;
        foreach (var session in sessions)
        {
            var taken = new ManualResetEventSlim();
            new Thread(() =>
            {
                lock (session.SyncRoot)
                {
                    taken.Set();
                    Thread.Sleep(ms);
                }
            }) { IsBackground = true }.Start();
            taken.Wait();
        }
        ServiceLog.Write("APFS_DEV_SLEEP_BUSY_MS");
    }

    /// <summary>
    /// Uyanış (iş parçacığı havuzunda; PBT_APMRESUMEAUTOMATIC / PBT_APMRESUMESUSPEND, ikisi de gelebilir). Uyku işaretli her oturum diske
    /// tek bayt yazmadan (blok 0 dahil) bırakılır, bölüm sessizce salt okunur bağlanır, tek bildirim (karar metni; <see cref="CloseWrite(TrackedDisk, int, bool, string, out bool, out bool, out int)"/>
    /// ekler); yazmak için yeniden "Yazmaya izin ver". Oturumu bu arada başka bir yol aldıysa (çıkarma, süren "Salt okunura dön") o yol
    /// işaretli oturumu yine yazmadan bırakır ve aynı bildirimi verir. Sonunda her zaman TEK kimlik denetimi (1.9.9): uykuda disk çıkarılmış ya
    /// da başka bir sistemde kullanılmış olabilir; değiştiyse hemen yeniden bağlanır (15 sn'lik taramaya dek eski görünümden okunuyordu).
    /// Tarama yalnız o zaman: kendi sonunda bir denetim daha yapar, hazır olmayan disk iki kez düşmüş sayılmasın.
    /// </summary>
    public void ResumeFromSleep()
    {
        List<(TrackedDisk Disk, int Container, ContainerWrite Write)> marked;
        lock (_gate)
        {
            _quietAttachUntil = Environment.TickCount64 + _quietAttachMs; // uyanışta yeniden belirecek diskler "bağlandı" demesin
            _asleep = false;
            OweResumeChecks();
            marked = [.. _disks.Values.SelectMany(d => d.Writes.Where(kv => kv.Value.Sleep != SleepNone).Select(kv => (d, kv.Key, kv.Value)))];
        }
        int closedCount = 0;
        foreach (var group in marked.GroupBy(m => m.Disk))
        {
            var disk = group.Key;
            int outcome = SleepNone;
            foreach (var (_, p, w) in group)
            {
                lock (_gate)
                {
                    if (!IsAttached(disk) || !ReferenceEquals(disk.Writes.GetValueOrDefault(p), w)) continue;
                    if (!disk.Switching.Add(p)) continue; // süren geçiş oturumu kendisi bırakır (işaretliyse yazmadan, aynı bildirimle)
                }
                try
                {
                    CloseWrite(disk, p, abandon: true, closeKind: "failed", out bool closed, out _, out int sleep);
                    if (!closed) continue;
                    RemountReadOnly(disk, p, null, notifyFailure: false);
                    outcome = WorseSleep(outcome, sleep);
                    closedCount++;
                }
                finally
                {
                    lock (_gate) disk.Switching.Remove(p);
                }
            }
            if (outcome != SleepNone) AddSleepNotice(disk, outcome); // disk başına tek
        }
        ServiceLog.Write(WinText.T("Svc.PowerResume", closedCount));
        bool changed;
        lock (_scanLock) changed = CheckForRemovedDisks();
        if (changed) Rescan();
    }

    private long _resumeChecks;
    /// <summary>Uyku bildirildi, uyanış daha gelmedi (<see cref="_gate"/> altında).</summary>
    private bool _asleep;

    /// <summary>Takılı her diske uyku denetimi borcu yazar, okuma denemelerini baştan başlatır (<see cref="_gate"/> altında).</summary>
    private void OweResumeChecks()
    {
        _resumeChecks++;
        foreach (var d in _disks.Values)
        {
            d.ResumeCheck = _resumeChecks;
            (d.ResumeCheckFailures, d.NextResumeCheck) = (0, 0);
            d.GraceUntil = Environment.TickCount64 + (long)UnreadableGrace.TotalMilliseconds;
            foreach (var retry in d.OpenRetries.Values) (retry.Failures, retry.NextTry) = (0, 0); // uykudan önce açılamayan bölüm de hemen denensin
        }
    }

    /// <param name="Newer">Diskte, bağlı bir bölümün okunduğundan daha yeni bir checkpoint var.</param>
    /// <param name="Unknown">Bir bölüm okunamadı: daha yenisi gözden kaçmış olabilir.</param>
    /// <param name="Other">Bir bölüm geriye gitmiş (eski bir yedek geri yazılmış) ya da artık açılmıyor.</param>
    private readonly record struct CheckpointChange(bool Newer, bool Unknown, bool Other);

    /// <summary>
    /// Bağlı salt okunur bölümlerin okunduğu checkpoint'i diskteki en yenisiyle karşılaştırır. Kimlik (blok 0) yetmez: düzgün kapanmayan
    /// sistem blok 0'ı güncellemez, yalnız halkaya yazar; eski görünüm sürerse yeniden kullanılan bloklar hatasız yanlış içerik verebilir
    /// (dosya verisinin sağlama toplamı yok).
    /// </summary>
    private CheckpointChange CompareCheckpoints(TrackedDisk disk)
    {
        List<(int Partition, ApfsContainer Container)> open;
        lock (_gate) open = [.. disk.Containers.Select(kv => (kv.Key, kv.Value))];
        var change = new CheckpointChange();
        foreach (var (p, c) in open)
        {
            try
            {
                DevFail(ref _devCompareFailures, disk.Key);
                using var fresh = SourceOpener.OpenContainer(disk.Device, p, ownsDevice: false);
                if (fresh.Xid <= c.Xid && fresh.UnreadableCandidates > c.UnreadableCandidates) change = change with { Unknown = true };
                else if (fresh.Xid != c.Xid && StillOpen(p, c)) change = fresh.Xid > c.Xid ? change with { Newer = true } : change with { Other = true };
            }
            catch (ApfsException e) when (e.Code != ApfsErrorCode.IoError)
            {
                if (StillOpen(p, c)) change = change with { Other = true }; // bağlanırken açılan kapsayıcı artık açılmıyor
            }
            catch (Exception e) // okuma hatası, bu arada bırakılan disk; beklenmeyen istisna öbür disklerin denetimini kesmesin
            {
                change = change with { Unknown = true };
                if (e is not (ApfsException or ObjectDisposedException)) ServiceLog.Write(WinText.T("Svc.DiskCheckFailed", disk.Key, e.Message));
            }
        }
        return change;

        // Okurken bölüm yazmaya açıldıysa (yeni checkpoint bizim) ya da yeniden bağlandıysa sonuç geçersiz: bölüm uyanıştan sonra açılmış demektir
        bool StillOpen(int p, ApfsContainer c)
        {
            lock (_gate) return ReferenceEquals(disk.Containers.GetValueOrDefault(p), c);
        }
    }

    /// <summary>
    /// Uyku borcunu kapatır (1.9.9): disk uykuda değişmediyse borç kalkar; okunamadıysa sonra yeniden denenir; değiştiyse disk bırakılır
    /// (true; çağıran yeniden bağlatır).
    /// </summary>
    /// <param name="debt">Kimlikten önce okunan borç (<see cref="TrackedDisk.ResumeCheck"/>).</param>
    /// <param name="before">Bağlanırkenki kimlik.</param>
    /// <param name="now">Şimdiki kimlik.</param>
    private bool ReleasedAfterSleep(TrackedDisk disk, long debt, string before, string now)
    {
        bool sameIdentity = now == before;
        if (sameIdentity && Environment.TickCount64 < disk.NextResumeCheck) return false;
        var change = CompareCheckpoints(disk);
        bool laterState = PartitionLocator.IsLaterState(before, now);
        // Değiştiği belli ama bir bölüm o an okunamadı: disk yeni uyandıysa hemen yeniden bakılır (macOS'tan olağan dönüşte uyarı çıkmasın)
        bool lookAgain = !sameIdentity && laterState && change is { Unknown: true, Other: false } && Environment.TickCount64 < disk.GraceUntil;
        if (lookAgain || (sameIdentity && !change.Newer && !change.Other))
        {
            long next = change.Unknown ? RetryAt(disk, ref disk.ResumeCheckFailures) : 0;
            lock (_gate)
                if (disk.ResumeCheck == debt)
                {
                    if (change.Unknown) disk.NextResumeCheck = next;
                    // Uyku bildirimi ile uyku arasındaki tarama borcu kapatmasın; uyanış iletisi hiç gelmezse de borç sonsuza dek sürmesin
                    else if (!_asleep || Environment.TickCount64 >= disk.GraceUntil) disk.ResumeCheck = 0;
                }
            return false;
        }
        // Aynı kapsayıcıların sonraki hâli: disk başka bir sistemde kullanılmış (aynı bilgisayardaki macOS'tan dönüş). Kullanıcının bildiği bir
        // şey, disk hemen yeniden bağlanır → "içeriği değiştirildi" uyarısı yok, yalnız günlük. Kuşkuda (başka kapsayıcı, geriye gitmiş ya da
        // okunamayan bölüm, silinmiş tablo, uykusuz değişiklik, açık yazma oturumu) uyarı eskisi gibi
        bool continued = false;
        if (change is { Unknown: false, Other: false } && laterState) lock (_gate) continued = disk.Writes.Count == 0;
        if (continued) ServiceLog.Write(WinText.T("Svc.DiskContinuedElsewhere", disk.Key));
        // Kimlik aynı, yalnız bir bölümün halkası ilerlemişse açık yazma oturumu başka bölümdedir ve uyanıştan sonra açılmıştır: kaydedilir
        ReleaseDisk(disk.Key, continued ? "" : ChangedReason, rememberReleased: false, notify: !continued, abandonWrites: !sameIdentity || change.Other,
            expected: disk, contentChanged: true);
        return true;
    }

    /// <summary>Yalnız geliştirme modu ("dev-power"): uyku (true) ya da uyanış (false), gerçek güç olayının yoluyla.</summary>
    public void DevPower(bool sleep)
    {
        if (_imageSources is null) return;
        if (sleep) PrepareForSleep(SleepBudget);
        else ThreadPool.UnsafeQueueUserWorkItem(_ => // gerçek uyanış gibi arka planda, korumalı
        {
            try { ResumeFromSleep(); }
            catch (Exception e) { ServiceLog.Write(WinText.T("Svc.PowerEventFailed", e.Message)); }
        }, null);
    }
}
