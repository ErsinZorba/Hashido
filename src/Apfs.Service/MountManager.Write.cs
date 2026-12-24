using System.Diagnostics;
using Apfs.IO;
using Apfs.Mount;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;
using Apfs.Write;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Yazma (deneysel) ----------------

    /// <summary>
    /// Tepsideki "Yazmaya izin ver" / "Salt okunura dön", APFS bölümü başına (<paramref name="container"/> = bölüm sırası; diskteki
    /// öbür bölümlere dokunulmaz). Açarken: bölümün birimleri ayrılır, bölüm diskten yeniden açılıp yazma kapısından geçirilir;
    /// geçerse yazma izniyle açılıp yazılabilir bağlanır, geçmezse salt okunur yeniden bağlanır ve neden karta yazılır.
    /// Kapatırken: sürücü ayrılır, son değişiklikler kaydedilir (blok 0 dahil), bölüm salt okunur yeniden bağlanır.
    /// Geçiş (<c>Switching</c>) denetimi bölüm denetiminden ÖNCE (Unlock'taki sıra): geçiş sürerken bölüm ne salt okunur ne
    /// yazılabilir listededir; ikinci istek "böyle bir bölüm yok" değil "önceki istek henüz bitmedi" almalı (1.7.1).
    /// </summary>
    /// <param name="recycleBin">1.9.4: yazmayı AÇAN kullanıcının ayarı — silinenler Windows'un Geri Dönüşüm Kutusu'na (sürücü
    /// Bağlama Yöneticisi'ne kayıtlı). Eski tepsi göndermez → false = bugünkü doğrudan silme.</param>
    public UnlockResponse SetWritable(string diskKey, int container, bool enable, bool force, bool recycleBin = false)
    {
        TrackedDisk? disk;
        long epoch;
        for (bool looked = false; ; looked = true)
        {
            lock (_gate)
            {
                // Her bakışta durum yeniden doğrulanır (ikinci bakış sırasında disk gidebilir, başka istek bölümü alabilir)
                disk = _disks.GetValueOrDefault(diskKey);
                if (disk is null) return new UnlockResponse(false, WinText.U("Disk.Gone"));
                if (disk.Switching.Contains(container)) return new UnlockResponse(false, WinText.U("Write.PreviousRequestPending"));
                // HFS+ bölümü yazmaya açılmaz (1.9.7): hiçbir şey ayrılmadan. Düğmeyi yalnız biçimi tanımayan eski tepsi gösterir
                if (disk.Hfs.Any(h => h.Container == container))
                    return enable ? new UnlockResponse(false, WinText.U("Write.HfsReadOnly")) : new UnlockResponse(true, WinText.U("Write.AlreadyReadOnly"));
                if (!disk.Containers.ContainsKey(container) && !disk.Writes.ContainsKey(container))
                    return new UnlockResponse(false, WinText.U("Write.NoSuchPartition"));
                // Yazmak, okunmakta olan eski kayıtların üstüne yazardı (1.9.8)
                if (enable && IsRecovering(diskKey)) return new UnlockResponse(false, WinText.U("Recovery.WriteBlocked"));
                bool writable = disk.Writes.ContainsKey(container);
                if (enable == writable)
                    return new UnlockResponse(true, enable ? WinText.U("Write.AlreadyWritable") : WinText.U("Write.AlreadyReadOnly"));
                List<string> busy = force ? [] : BusyVolumes(disk, container);
                if (busy.Count > 0 && looked)
                    return new UnlockResponse(false,
                        WinText.U("Write.Busy", disk.Description, string.Join(", ", busy)), Busy: true);
                if (busy.Count == 0)
                {
                    if (!disk.Switching.Add(container)) return new UnlockResponse(false, WinText.U("Write.PreviousRequestPending"));
                    epoch = _powerEpoch;
                    break;
                }
            }
            // İlk bakışta meşgul (açık dosya ya da son 3 sn'de okuma/yazma): uyarmadan önce Güvenle çıkar'ınki gibi kısa ikinci bakış
            // (1.9.1), _gate DIŞINDA. Kopyalamadan hemen sonra Defender'ın kapanış taraması dosyayı birkaç yüz ms açık tutuyor,
            // "Salt okunura dön" "dosya açık ya da kopyalanıyor" diyordu; 2,5 sn sonra sorun yoktu.
            BusyAfterSecondLook(disk, container);
        }
        try
        {
            return enable ? EnableWrite(disk, container, epoch, recycleBin) : DisableWrite(disk, container);
        }
        finally
        {
            ContainerWrite? faulted;
            lock (_gate)
            {
                disk.Switching.Remove(container);
                faulted = disk.Writes.GetValueOrDefault(container) is { FaultMessage: not null } w ? w : null;
            }
            // Geçiş sürerken (ör. yazmaya açarken, oturum yayımlanmadan) gelen arıza işleyicide hiçbir şey bulamadı: şimdi yapılır
            if (faulted is not null) QueueFault(disk.Key, container, faulted);
        }
    }

    /// <param name="epoch">İsteğin başındaki güç dönemi (<see cref="_powerEpoch"/>).</param>
    private UnlockResponse EnableWrite(TrackedDisk disk, int container, long epoch, bool recycleBin)
    {
        string key = disk.Key;
        var watch = Stopwatch.StartNew();
        UnmountContainer(disk, container); // bölümün salt okunur sürücüleri; disk ve öbür bölümler bağlı kalır

        // 1) Bölümü diskten yeniden aç ve yazma kapısından geçir (salt okunur)
        GateResult gate;
        string? refusal = null;
        List<string> refusalKeys = []; // raporda metin yerine anahtarlar
        string? failCode = null, failDetail = null;
        var keys = KeysOf(disk); // kapı ve yazıcılar aynı anahtarlarla (kapının kilitli saydığı birim yazıcıda da kilitli)
        try
        {
            // Yalnız geliştirme modu (testler): yazmaya açma süren bir istekle (ya da uykuyla) yarışan işi sınamak için pencereyi genişletir
            DevPause("APFS_DEV_ENABLE_DELAY_MS");
            using var c = SourceOpener.OpenContainer(disk.Device, container, ownsDevice: false);
            // Yalnız geliştirme modu (1.9.5): tam denetimin belleği biterse kapı reddeder, hizmet düşmez (aşağıdaki catch)
            if (_imageSources is not null && Environment.GetEnvironmentVariable("APFS_DEV_GATE_OOM") == "1")
                throw new OutOfMemoryException("APFS_DEV_GATE_OOM");
            gate = WriteGate.Evaluate(c, keys);
            if (!gate.Allowed)
            {
                refusal = string.Join(" ", gate.Reasons);
                refusalKeys.AddRange(gate.ReasonKeys);
                // Tutarsızlıkta tam denetimin ilk hatasının anahtarı (1.9.2: sahada Gate.Inconsistent'in kökü görünmüyordu);
                // 1.9.3: alt nedeniyle, "güncel tutulamayan özellik"te ilk engelin etiketi
                failDetail = gate.DetailKey;
            }
        }
        catch (Exception e)
        {
            gate = new GateResult(false, [], null, null);
            refusal = WinText.U("Write.CheckFailed", e.Message);
            refusalKeys.Add("Write.CheckFailed");
            failCode = e is ApfsException ae ? ae.Code.ToString() : e.GetType().Name;
            failDetail = (e as ApfsException)?.DetailKey;
        }
        if (refusal is not null)
        {
            ServiceLog.Write(WinText.T("Svc.WriteNotEnabled", key, container, refusal));
            // Denetimin ayrıntısı yalnız günlüğe (teşhis için); dosya ve klasör adları gizlenir
            foreach (var e in gate.Report?.Errors.Take(10) ?? [])
                ServiceLog.Write(WinText.T("Svc.WriteCheck", key, container, Apfs.Diagnostics.CheckReport.HideNames(e)));
            RemountReadOnly(disk, container, refusal);
            // Bildirim yok: neden yanıtta (tepsi penceresi açar) ve bölümün satırında
            bool sleptMeanwhile;
            lock (_gate) sleptMeanwhile = _powerEpoch != epoch;
            Problem(disk, container, refusal, () => Event("write-enable", failCode is null ? "refused" : "fail", disk, container)
                .WithGate(refusalKeys).WithCode(failCode).WithDetail(failDetail).WithDuration(watch.Elapsed), ask: !sleptMeanwhile);
            return new UnlockResponse(false, refusal);
        }

        // 2) Yazma izniyle aç, oturumu başlat. Bölümün kilitli olmayan BÜTÜN birimlerinin yazıcısı sürücülerden ÖNCE kurulur: bir
        //    sürücünün ilk commit'inden sonra oturum başka birim açamaz (WriteSession.Volume). Kilitli birim (kapı yanında yazılabilir
        //    birim varsa izin verir) dokunulmadan kalır; adı/ipucu da şimdi, commit'ten önce okunur: yazma açıkken bu kapsayıcıyı
        //    okuyan tek yer budur. Sonra her yazılabilir birim bağlanır; herhangi bir hata hepsini geri alır.
        var grant = gate.Grant!;
        var resources = new List<IDisposable>();
        ContainerWrite? write = null;
        PowerGateDevice? liveGate = null;
        bool slept = false;
        var tracked = new List<TrackedVolume>();
        var writers = new List<TrackedVolume>();
        try
        {
            // Denetim sürerken uyku olduysa yazma aygıtı hiç açılmaz (1.9.1, inceleme)
            lock (_gate) slept = _powerEpoch != epoch;
            if (slept) throw new ApfsException(ApfsErrorCode.IoError, WinText.T("Svc.SleptDuringEnable"));
            IWritableBlockDevice raw = _imageSources is not null ? new FileImageWriter(key, grant) : new RawDiskWriter(int.Parse(key.AsSpan(13)), grant);
            // Yalnız geliştirme modu (testler): her yazma bariyeri hata verir → ilk commit düşer (WriteSession.Open bariyer kullanmaz)
            if (_imageSources is not null && Environment.GetEnvironmentVariable("APFS_DEV_COMMIT_FAIL") == "1")
                raw = new DevFailingFlushDevice(raw, grant);
            // Yalnız geliştirme modu (testler): kapatırken blok 0 yazımı hata verir (bölümsüz görüntü)
            else if (_imageSources is not null && Environment.GetEnvironmentVariable("APFS_DEV_BLOCK0_FAIL") == "1")
                raw = new DevFailingFlushDevice(raw, grant, block0Only: true);
            resources.Add(raw);
            // Uyku kapısı (1.9.1): uykudan önce dondurulur; oturum ve bölüm penceresi aygıta yalnız ondan geçer
            var gateDevice = new PowerGateDevice(raw, grant);
            // Kapı canlılar kümesine dönemle AYNI kilitte girer: ya uyku bundan önceydi (geri alınır) ya da kapıyı görür ve dondurur
            lock (_gate)
            {
                slept = _powerEpoch != epoch;
                if (!slept) _liveGates.Add(liveGate = gateDevice);
            }
            if (slept) throw new ApfsException(ApfsErrorCode.IoError, WinText.T("Svc.SleptDuringEnable"));
            var p = PartitionLocator.FindApfsPartitions(gateDevice)[container];
            IWritableBlockDevice window = p.Offset == 0 && p.Length == raw.Length ? gateDevice : new WritableOffsetDevice(gateDevice, p.Offset, p.Length, grant);
            if (!ReferenceEquals(window, gateDevice)) resources.Insert(0, window);
            var session = WriteSession.Open(window, grant);
            // Commit kaydedildi ama ardından bir aygıt işlemi yapılamadı: yalnız günlük, oturum sağlam
            session.Warning += msg => ServiceLog.Write($"{key}#{container}: {msg}");
            var thisWrite = write = new ContainerWrite(session, resources) { Gate = gateDevice };
            var sc = session.Container;
            for (int i = 0; i < sc.Superblock.FsOids.Count; i++)
            {
                ulong oid = sc.Superblock.FsOids[i];
                if (gate.LockedVolumes.FirstOrDefault(l => l.Index == i) is { } locked)
                {
                    var ltv = new TrackedVolume(sc, container, i, oid, locked.Name);
                    MarkLocked(ltv);
                    tracked.Add(ltv);
                    continue;
                }
                var uuid = sc.VolumeUuid(oid);
                var vw = session.Volume(i, keys.FirstOrDefault(k => k.VolumeUuid == uuid)); // şifreli birimde anahtar şart
                var tv = new TrackedVolume(sc, container, i, vw.Oid, vw.Name);
                tracked.Add(tv);
                writers.Add(tv);
            }
            if (writers.Count == 0) throw new ApfsException(ApfsErrorCode.Unsupported, WinText.T("Svc.NoWritableVolume"));
            bool many = writers.Count > 1;
            foreach (var tv in writers)
            {
                string name = tv.Name, volumeKey = $"{key}#{container}#{tv.Index}";
                tv.WritableMount = ApfsWritableMount.Mount(session, tv.Index, null,
                    msg => OnFileError(disk, name, volumeKey, msg), closeSession: false,
                    // Değişiklik kaybı (kaydedilemedi/silinemedi) birim seyreltmesine girmez: kullanıcı onu başka yerden göremez.
                    // Çok birimde commit bütün oturumundur (hangi sürücünün zamanlayıcısı yazdıysa): ileti diskle, birim adı olmadan
                    onChangeLost: msg => AddNotice("uyarı", many ? $"{disk.Description}: {msg}" : $"{disk.Description} \"{name}\": {msg}", throttleKey: msg),
                    // Commit düştü (oturum başına bir kez): oturum kaydedilmeden bırakılır, bölüm salt okunur bağlanır. Bu bir WinFsp
                    // geri çağrısı (Flush/zamanlayıcı, oturum kilidi altında): sürücü burada ayrılamaz → iş parçacığı havuzuna
                    onFaulted: msg =>
                    {
                        thisWrite.FaultMessage = msg;
                        QueueFault(key, container, thisWrite);
                    },
                    onLog: msg => ServiceLog.Write($"{disk.Description} \"{name}\": {msg}"), recycleBin: recycleBin);
                tv.State = VolumeStatus.Mounted;
            }
            if (raw is RawDiskWriter rw) write.RemovalWatch = DeviceNotifications.WatchHandle(rw.Handle, a => OnHandleEvent(disk, a));
            else if (_imageSources is not null) write.RemovalWatch = DevWatch(key, a => OnHandleEvent(disk, a));
            bool attached, inDoubt = false;
            lock (_gate)
            {
                attached = _disks.TryGetValue(key, out var current) && ReferenceEquals(current, disk);
                // Açarken uyku olduysa (1.9.1): uyku bu oturumu görmedi, bekletmedi; yayımlanmaz, var olan geri alma yolu
                slept = _powerEpoch != epoch;
                if (attached && !slept)
                {
                    disk.Writes[container] = write;
                    disk.WriteBlockReasons.Remove(container);
                    disk.Volumes.AddRange(tracked);
                    // Açarken kimlik okuması düştüyse (1.9.9; salt okunur disk artık ilk hatada bırakılmıyor) oturum bekletilmiş başlar:
                    // kimliği doğrulanmamış diske yazılmaz, sıradaki denetim açar ya da bırakır
                    if (inDoubt = disk.IdentityInDoubt)
                    {
                        write.IdentityHold = true;
                        foreach (var tv in writers) tv.WritableMount!.FileSystem.SetWriteHold(true);
                    }
                }
            }
            if (inDoubt)
            {
                ServiceLog.Write(WinText.T("Svc.WritesHeldUnreadable", key));
                ScanRequested?.Invoke();
            }
            if (!attached) throw new ApfsException(ApfsErrorCode.NotFound, WinText.T("Svc.DiskRemovedMeanwhile"));
            if (slept) throw new ApfsException(ApfsErrorCode.IoError, WinText.T("Svc.SleptDuringEnable"));
            foreach (var tv in writers) ServiceLog.Write(WinText.T("Svc.MountedWritable", key, tv.Name, tv.WritableMount!.MountPoint));
            foreach (var tv in tracked.Where(t => t.State is VolumeStatus.NeedsPassword or VolumeStatus.HardwareEncrypted))
                ServiceLog.Write(WinText.T("Svc.LockedVolumeUntouched", key, tv.Name));
            // Tek balon; çok birimde yanıt da aynı cümle
            string text;
            if (!many)
            {
                AddNotice("bilgi", WinText.U("Notice.MountedWritable", writers[0].Name, writers[0].WritableMount!.MountPoint), requested: true, inPlace: true);
                text = WinText.U("Write.Enabled", writers[0].Name, writers[0].WritableMount!.MountPoint);
            }
            else
            {
                text = WinText.U("Notice.MountedWritableMany", disk.Description, string.Join(", ", writers.Select(t => t.WritableMount!.MountPoint)));
                AddNotice("bilgi", text, requested: true, inPlace: true);
            }
            ProblemSolved(disk, container, "write-enable");
            _reports?.Record(() => Event("write-enable", "ok", disk, container).WithDuration(watch.Elapsed));
            return new UnlockResponse(true, text);
        }
        catch (Exception e)
        {
            lock (_gate) slept |= _powerEpoch != epoch; // (ör. bağlarken donmuş kapıya takıldı) ret nedeni satıra yazılmasın
            // Oturum yayımlanmadan bırakılır: önce bütün sürücülerin zamanlayıcısı durur (commit yok), sonra ayrılır; blok 0
            // yazılmaz, kimlik değişmez
            foreach (var t in writers) { try { t.WritableMount?.FileSystem.Dispose(); } catch { } }
            foreach (var t in writers) { try { t.WritableMount?.Dispose(); } catch { } }
            write?.RemovalWatch?.Dispose();
            write?.Session.Dispose();
            foreach (var r in resources) { try { r.Dispose(); } catch { } }
            if (liveGate is not null) lock (_gate) _liveGates.Remove(liveGate);
            string msg = WinText.U("Write.EnableFailed", e.Message);
            ServiceLog.Write($"{key}: {msg}");
            Problem(disk, container, msg, () => Event("write-enable", "fail", disk, container)
                .WithCode(e is ApfsException ae ? ae.Code.ToString() : e.GetType().Name).WithDetail((e as ApfsException)?.DetailKey)
                .WithDuration(watch.Elapsed), ask: !slept);
            bool stillAttached;
            lock (_gate) stillAttached = _disks.TryGetValue(key, out var current) && ReferenceEquals(current, disk);
            // Uyku yüzünden geri alındıysa bölüm satırına ret nedeni yazılmaz (diskin bir özelliği değil; yeniden denenebilir)
            if (stillAttached) RemountReadOnly(disk, container, slept ? null : msg);
            // Bildirim yok: hata yanıtta (tepsi penceresi açar); günlük satırı yukarıda
            return new UnlockResponse(false, msg);
        }
    }

    private UnlockResponse DisableWrite(TrackedDisk disk, int container)
    {
        // Yalnız geliştirme modu (testler): bölüm geçişteyken (Switching) oturumun hâlâ yayımlı olduğu pencereyi genişletir
        // (arıza işleyicisi bu arada bölüme dokunmamalı: NoticeTests.FaultRacingWithReadOnlyGivesOneLetterAndOneNotice)
        if (_imageSources is not null && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_DISABLE_DELAY_MS"), out int delay))
            Thread.Sleep(delay);
        bool saved = CloseWrite(disk, container, abandon: false, closeKind: "read-only", out _, out _, out int sleep); // son commit + blok 0; kimlik kilit içinde tazelenir
        RemountReadOnly(disk, container, null);
        if (sleep != SleepNone) AddSleepNotice(disk, sleep); // uyku işaretli oturum yazmadan bırakıldı: karar bildirimi
        // "Kaydedildi" yalnız bu çağrı kaydettiyse: Close başarısızsa "kaydedilemedi" (Notice.CloseWriteFailed) zaten eklendi,
        // oturumu bu arada başka bir yol kapattıysa onun bildirimi var; ikisinde de "kaydedildi" çelişirdi (1.6.5)
        if (saved) AddNotice("bilgi", WinText.U("Notice.RemountedReadOnly", disk.Description), requested: true, inPlace: true);
        return new UnlockResponse(true, WinText.U("Write.RemountedReadOnly"));
    }

    /// <summary>Bölümü diskten salt okunur yeniden açıp bağlar (yazma denemesinden ya da oturumdan sonra; bayat önbellek kalmasın).</summary>
    private void RemountReadOnly(TrackedDisk disk, int container, string? writeBlockReason, bool notifyFailure = true)
    {
        lock (_gate) if (!_disks.TryGetValue(disk.Key, out var current) || !ReferenceEquals(current, disk)) return; // bu arada bırakıldı
        MountContainer(disk, container, notifyFailure: notifyFailure);
        lock (_gate)
        {
            if (writeBlockReason is null) disk.WriteBlockReasons.Remove(container);
            else disk.WriteBlockReasons[container] = writeBlockReason;
        }
    }

    /// <summary>
    /// Bir bölümün yazma oturumunu kapatır: sürücü ayrılır (bekleyen veri gelir), son commit ve blok 0, yazılabilir aygıtlar
    /// bırakılır. Kapatma diskin kimliğini değiştirdiği için kimlik denetimiyle aynı kilit altında yapılır ve kimlik tazelenir.
    /// <paramref name="abandon"/>: diskin içeriği başka bir programca değiştirilmiş (veya doğrulanamıyor) — diske HİÇBİR ŞEY
    /// yazılmaz (commit ve blok 0 yok); önce kayıtlar durdurulur ki ayırma sırasında gelen Flush da yazmasın.
    /// </summary>
    /// <param name="closeKind">Raporda kapanış biçimi: read-only, eject, removed, changed, service-stop.</param>
    /// <returns>true yalnız bu çağrı oturumu kaydederek kapattıysa; false: Close başarısız (<c>Notice.CloseWriteFailed</c>
    /// eklendi), terk edildi (<paramref name="abandon"/>) ya da oturum bu arada başka bir yolla kapatılmıştı.</returns>
    /// <param name="closed">true: oturumu bu çağrı kapattı (kaydederek ya da terk ederek); false: başka bir yol kapatmıştı.</param>
    /// <param name="lostChanges">Terk edilen oturumda kaydedilmemiş değişiklik vardı (1.9.1; değer oturum bırakılmadan önce, sürücüler
    /// durduktan sonra okunur): bildirimin "kaydedilmemiş değişiklikler yazılamadı" cümlesi yalnız o zaman.</param>
    /// <param name="sleepOutcome">Oturum uyku işaretliydi ya da kapısı uykuda donduruldu (1.9.1): <see cref="SleepSaved"/> /
    /// <see cref="SleepNotSaved"/>; o zaman HER ZAMAN kaydedilmeden bırakıldı ve çağıran yalnız uyku kararının bildirimini verir
    /// (<see cref="AddSleepNotice"/>, disk başına tek); <see cref="SleepNone"/> değilse <paramref name="lostChanges"/> false.</param>
    private bool CloseWrite(TrackedDisk disk, int container, bool abandon, string closeKind, out bool closed, out bool lostChanges,
        out int sleepOutcome)
    {
        closed = false;
        lostChanges = false;
        sleepOutcome = SleepNone;
        lock (disk.IdentityLock)
        {
            ContainerWrite? write;
            List<TrackedVolume> volumes;
            int sleep;
            lock (_gate)
            {
                if (!disk.Writes.Remove(container, out write)) return false; // başka bir yol (çıkarma, değişme) kapattı
                closed = true;
                volumes = disk.Volumes.Where(v => v.ContainerIndex == container).ToList();
                disk.Volumes.RemoveAll(v => v.ContainerIndex == container);
                disk.NoteActivity(); // sessiz kurulumun "5 dk boşta" koşulu: yazılabilir sürücünün geçmişi onunla gider
                sleep = write.Sleep;
            }
            // Yalnız geliştirme modu (testler): oturum listeden çıktı, henüz kaydedilmedi (bu arada gelen uykuyu sınamak için)
            if (!abandon) DevPause("APFS_DEV_CLOSE_SAVE_DELAY_MS");
            // İşaretsiz ama kapısı uykuda donmuş oturum (uyku geldiğinde kaydederek kapanmak üzereydi): aynı yol, yazmadan bırakılır
            // (1.9.1, inceleme); sonucu sürücüler durduktan SONRA (kaydedilmemiş değişiklik kaldı mı) belirlenir
            bool frozenUnmarked = sleep == SleepNone && write.Gate?.Frozen == true;
            if (frozenUnmarked) sleep = SleepNotSaved;
            if (sleep != SleepNone)
            {
                // Uyku işaretli oturum diske tek bayt yazmadan bırakılır (1.9.1; kararı: kullanıcı 2026-11-25): uykudayken disk başka
                // bir bilgisayarda değişmiş olabilir. Kapı zaten donduruldu
                abandon = true;
                closeKind = sleep == SleepSaved ? "read-only" : "failed";
            }
            else if (!abandon && write.IdentityHold)
            {
                // Kimlik bir kez okunamadığı için bekletilen oturum kaydedilecekse önce kimlik yeniden okunur (1.1.1 güvencesi): tutmazsa
                // ya da okunamazsa kaydedilmeden bırakılır
                string? now = null;
                try { now = PartitionLocator.Fingerprint(disk.Device); }
                catch (Exception e) when (e is ApfsException or ObjectDisposedException) { }
                if (now != disk.Fingerprint) abandon = true;
            }
            var stats = volumes.Select(v => v.WritableMount?.FileSystem.Stats).OfType<WriteStats>()
                .Aggregate(new WriteCounters(0, 0, 0), (a, b) => new WriteCounters(a.Commits + b.Commits, a.Bytes + b.Bytes, a.Operations + b.Operations));
            bool closeFailed = false;
            string? failCode = null, failDetail = null, lost = null; // lost: kullanıcıya da söylenen neden
            // Terk etmede önce BÜTÜN sürücüler durur (commit zamanlayıcısı ve Flush artık yazmaz), sonra ayrılır: tek tek
            // yapılınca ayrılmayı bekleyen kardeş sürücünün zamanlayıcısı arada oturumu commit edebilirdi
            if (abandon)
                foreach (var tv in volumes)
                {
                    try { tv.WritableMount?.FileSystem.Dispose(); }
                    catch (Exception e) { ServiceLog.Write(WinText.T("Svc.WritableUnmountError", disk.Key, e.Message)); }
                }
            foreach (var tv in volumes)
            {
                try
                {
                    tv.WritableMount?.Dispose();
                }
                catch (Exception e) { ServiceLog.Write(WinText.T("Svc.WritableUnmountError", disk.Key, e.Message)); }
                tv.WritableMount = null;
            }
            disk.NoteActivity(); // ayırma sürerken gelen son yazımlar da sayılsın
            if (abandon)
            {
                // Sürücüler durdu (yeni değişiklik gelmez); terk edilen değişiklik var mı, oturum bırakılmadan önce (uykuda: karar bildirimi)
                if (sleep == SleepNone) lock (write.Session.SyncRoot) lostChanges = write.Session.HasUncommittedChanges || write.Session.IsFaulted;
                else if (frozenUnmarked)
                    lock (write.Session.SyncRoot)
                    {
                        sleep = write.Session.HasUncommittedChanges || write.Session.IsFaulted ? SleepNotSaved : SleepSaved;
                        closeKind = sleep == SleepSaved ? "read-only" : "failed";
                    }
                // Arızalanan oturum (HandleFault): neden olaya da (1.9.9; önceden kodsuz gidiyordu)
                if (sleep == SleepNone && closeKind == "failed")
                {
                    if (write.Session.FaultCause is { } fault) (failCode, failDetail) = ReportEvents.Failure(fault);
                    lost = write.FaultMessage ?? CoreText.T("Write.SessionFaulted");
                }
                write.Session.Dispose(); // açık işlem yazılmaz
                ServiceLog.Write(WinText.T("Svc.WriteSessionAbandoned", disk.Key, container, write.Session.CommittedXid));
            }
            else
            {
                // Teknik günlük için kapanışın hangi adımda düştüğü (1.9.6): oturum zaten arızalıydı / bekleyen değişiklikler
                // kaydediliyordu / yalnız son kaydın doğrulanması ve blok 0 kalmıştı
                string step;
                lock (write.Session.SyncRoot)
                    step = write.Session.IsFaulted ? "faulted" : write.Session.HasUncommittedChanges ? "commit" : "final";
                try
                {
                    DevCloseFail();
                    write.Session.Close();
                    ServiceLog.Write(WinText.T("Svc.WriteSessionClosed", disk.Key, container, write.Session.CommittedXid));
                }
                catch (Exception e)
                {
                    closeFailed = true;
                    lost = e.Message;
                    (failCode, failDetail) = ReportEvents.Failure(e, write.Session.FaultCause);
                    var cause = write.Session.FaultCause ?? e;
                    ServiceLog.Write(WinText.T("Svc.WriteSessionCloseFailed", disk.Key, container, closeKind, step,
                        e.GetType().Name, e.Message, cause == e ? (e.InnerException?.Message ?? "-") : $"{cause.GetType().Name}: {cause.Message}"));
                    // Kayıt uyku kapısına takıldı (uyku tam kaydederken geldi; 1.9.1, inceleme): uyku kararının bildirimi (çağıran verir)
                    if (write.Gate?.Frozen == true) sleep = SleepNotSaved;
                    else AddNotice("hata", WinText.U("Notice.CloseWriteFailed", disk.Description, e.Message));
                }
                finally
                {
                    // Kaydederek kapatma da oturumu bırakır: şifreli birimde yazıcının çözülmüş anahtar kopyası ancak Dispose'da
                    // sıfırlanır (Close yalnız kaydeder); önceden her yazma döngüsü bellekte bir kopya bırakıyordu
                    write.Session.Dispose();
                }
            }
            // Kaydederek kapatma düşerse kapanışı kimin istediği kalır (read-only, eject…; 1.9.6: önceden "failed"e eziliyordu),
            // sonuç "fail", kod ve kaynak anahtarı hatadan
            Func<System.Text.Json.Nodes.JsonObject> build = () => Event("write-session", closeFailed ? "fail" : abandon ? "abandoned" : "ok", disk, container)
                .WithWrite(closeKind, stats)
                .WithCode(failCode).WithDetail(failDetail)
                .WithDuration(write.Age.Elapsed);
            // Uyku dışında kaybolan değişiklik, disk bu arada bırakılmış olsa da ("Güvenle çıkar" kaydedemedi) sorulur; olağan kapanışta yalnız rapor
            if (sleep == SleepNone && lost is not null)
                _reports?.RecordProblem(build, HeldProblems.Partition(disk.Key, container), WinText.U("Notice.CloseWriteFailed", disk.Description, lost));
            else _reports?.Record(build);
            // Yalnız geliştirme modu (testler): Close ile kimlik tazeleme arasındaki pencereyi genişletir
            if (_imageSources is not null && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_CLOSE_DELAY_MS"), out int delay))
                Thread.Sleep(delay);
            write.RemovalWatch?.Dispose(); // kayıt kaldırma geri çağrı dışında (Dispose iş parçacığı havuzunda yapar)
            foreach (var r in write.Resources) { try { r.Dispose(); } catch { } }
            if (write.Gate is not null) lock (_gate) _liveGates.Remove(write.Gate);
            if (!abandon)
            {
                // Close blok 0'ı yazdı: kimlik yeni hâline tazelenir (okunamazsa eski kalır; sonraki tarama WinText.U("Release.Removed") der)
                try { disk.Fingerprint = PartitionLocator.Fingerprint(disk.Device); }
                catch (Exception e) when (e is ApfsException or ObjectDisposedException) { }
            }
            sleepOutcome = sleep;
            return !abandon && !closeFailed;
        }
    }

    /// <summary>
    /// Uyku kararının bildirimi (1.9.1; disk başına TEK, çağıran birleştirir): uyarı, kendiliğinden iş (requested yok); kayıt
    /// tuttuysa "değişiklikler kaydedildi", tutmadıysa "son değişikliklerin bir kısmı… uykudan önce kaydedilemedi".
    /// </summary>
    private void AddSleepNotice(TrackedDisk disk, int outcome)
    {
        lock (_gate)
        {
            // Aynı uyku döneminde aynı disk için farklı yollardan (arıza, Salt okunura dön, uyanış, çıkarma) gelen ikinci bildirim yalnız
            // daha kötü haberse verilir (inceleme)
            if (disk.SleepNoticeEpoch == _powerEpoch && (disk.SleepNoticeOutcome == SleepNotSaved || outcome == disk.SleepNoticeOutcome)) return;
            disk.SleepNoticeEpoch = _powerEpoch;
            disk.SleepNoticeOutcome = outcome;
        }
        AddNotice("uyarı", outcome == SleepSaved
            ? WinText.U("Notice.RemountedReadOnly", disk.Description)
            : WinText.U("Notice.CloseWriteFailed", disk.Description, WinText.T("Svc.SleepNotSaved")));
    }

    /// <summary>İki uyku sonucunun kötüsü (birleşik bildirim için).</summary>
    private static int WorseSleep(int a, int b) => a == SleepNotSaved || b == SleepNotSaved ? SleepNotSaved : Math.Max(a, b);

    /// <summary>Arızalı oturumun işini iş parçacığı havuzuna bırakır (WinFsp geri çağrısında sürücü ayırmak kilitlenir).</summary>
    private void QueueFault(string diskKey, int container, ContainerWrite write) =>
        ThreadPool.UnsafeQueueUserWorkItem(_ => // arka plan işi: çağıranın dili/biçimi taşınmaz
        {
            try { HandleFault(diskKey, container, write); }
            catch (Exception e) { ServiceLog.Write($"{diskKey}: {e.Message}"); }
        }, null);

    /// <summary>
    /// Açık depo bildirimi #1: oturumun bir commit'i yarıda kaldı. Oturum bir daha yazamaz (<see cref="WriteSession.IsFaulted"/>);
    /// kaydedilmeden bırakılır, bölüm diskteki son sağlam kayıttan salt okunur yeniden bağlanır, TEK uyarı
    /// (<c>Notice.CloseWriteFailed</c>: "son değişikliklerin bir kısmı… önceki kayıtlı hâliyle açılır").
    /// Bölümün sahibi o anda başkasıysa (geçiş sürüyor: "Salt okunura dön" — onun Close'u arızalı oturumda atar ve aynı uyarıyı
    /// verir —, yazmaya açma — bitince <see cref="SetWritable"/> yeniden bakar —; ya da çıkarma diski zaten bıraktı) hiçbir şey
    /// yapılmaz. Yeniden bağlama hatası SESSİZ (kablo çekildiyse "açılamadı" balonu çıkmasın) ve hemen tarama istenir: çıkarma
    /// algısı olağan yolundan devralır.
    /// </summary>
    private void HandleFault(string diskKey, int container, ContainerWrite write)
    {
        TrackedDisk? disk;
        lock (_gate)
        {
            disk = _disks.GetValueOrDefault(diskKey);
            if (disk is null || !ReferenceEquals(disk.Writes.GetValueOrDefault(container), write)) return;
            if (!disk.Switching.Add(container)) return;
        }
        try
        {
            string msg = write.FaultMessage ?? CoreText.T("Write.SessionFaulted");
            ServiceLog.Write(WinText.T("Svc.WriteSessionFaulted", diskKey, container, msg));
            CloseWrite(disk, container, abandon: true, closeKind: "failed", out bool closed, out _, out int sleep);
            if (!closed) return; // bu arada çıkarma kapattı (kendi bildirimiyle)
            RemountReadOnly(disk, container, null, notifyFailure: false);
            ScanRequested?.Invoke();
            if (sleep != SleepNone) AddSleepNotice(disk, sleep); // uykuda: karar bildirimi tek
            else AddNotice("hata", WinText.U("Notice.CloseWriteFailed", disk.Description, msg));
        }
        finally
        {
            lock (_gate) disk.Switching.Remove(container);
        }
    }
}
