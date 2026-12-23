using Apfs.Mount;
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
    /// işaretli oturumu yine yazmadan bırakır ve aynı bildirimi verir. Tarama istenir (uykuda disk çıkarılmış/değişmiş olabilir).
    /// </summary>
    public void ResumeFromSleep()
    {
        List<(TrackedDisk Disk, int Container, ContainerWrite Write)> marked;
        lock (_gate)
        {
            _quietAttachUntil = Environment.TickCount64 + _quietAttachMs; // uyanışta yeniden belirecek diskler "bağlandı" demesin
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
        if (marked.Count > 0) ScanRequested?.Invoke();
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
