using System.Runtime.CompilerServices;
using Apfs.Container;
using Apfs.Crypto;
using Apfs.Mount;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    /// <summary>
    /// Arka planda tek tarama (Windows çıkarmayı reddetti). Arka plan işi: isteğin dili/biçimi taşınmaz. İstisna günlüğe yazılır
    /// (1.8.2): iş parçacığı havuzunda yakalanmayan istisna hizmet sürecini düşürürdü.
    /// </summary>
    private void QueueRescan() =>
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try { Rescan(); }
            catch (Exception e) { ServiceLog.Write(WinText.T("Svc.ScanError", e.Message)); }
        }, null);

    /// <summary>"Yeniden tara": daha önce ayrılmış (ama çıkarılmamış) diskler de yeniden bağlansın.</summary>
    public void ForgetReleased()
    {
        lock (_gate)
        {
            _released.Clear();
            foreach (var d in _removing.Values) d.RemovalWatch?.Dispose();
            _removing.Clear();
            foreach (var part in _disks.Values.SelectMany(d => d.Hfs)) part.NextTry = 0; // okunamayan HFS+ bölümü de hemen denensin
            foreach (var retry in _disks.Values.SelectMany(d => d.OpenRetries.Values)) retry.NextTry = 0; // APFS bölümü de (1.9.9)
            foreach (var d in _disks.Values) d.NextResumeCheck = 0;
        }
        RawDiskDevice.ForgetStalled(); // okuması yanıt vermediği için bir süre açılmayan diskler de
    }

    /// <summary>
    /// Windows'un çıkarma sorusuyla bırakılmış, sonucu beklenen diskler (<see cref="_gate"/> altında; 1.9.9). Soru önce programlara gelir,
    /// sonra sürücüler başka bir programın açık dosyası yüzünden reddedebilir: tanıtıcılar kapanır ama disk tanıtıcısının KAYDI yaşar (sonuç
    /// ona gelir, tanıtıcı kapandıktan sonra da) ve "çekebilirsiniz" ancak çıkınca denir. Sonuç: ret → disk geri bağlanır; "çıkarıldı" olayı ya
    /// da aygıtın kaybolduğunu gören tarama → bildirim. Gerçek ölçüm (2026-12-23, ST320LT0): ret 2, 3; başarı 2, 4 — "çıkarıldı" (5) gelmedi.
    /// </summary>
    private readonly Dictionary<string, TrackedDisk> _removing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Disk sonuç bekliyorsa beklemeyi bitirir (kaydı ve "yeniden bağlanmasın" işareti kalkar); beklemiyorsa false.</summary>
    private bool TakeRemoving(TrackedDisk disk)
    {
        lock (disk.IdentityLock) // süren bırakma (oturumun kaydı) bitsin: Windows uzun süren yanıtı beklemeden reddetmiş olabilir
            lock (_gate)
            {
                if (!_removing.TryGetValue(disk.Key, out var current) || !ReferenceEquals(current, disk)) return false;
                _removing.Remove(disk.Key);
                _released.Remove(disk.Key);
            }
        disk.RemovalWatch?.Dispose();
        return true;
    }

    private void OnRemoved(TrackedDisk disk)
    {
        if (disk.Removal is not { Quiet: false } removal) return;
        string text = RemovalSentence(disk, removal.Volumes, WinText.U("Release.SafeToRemove"));
        AddNotice(removal.LostChanges ? "uyarı" : "bilgi", removal.LostChanges ? $"{text} {WinText.U("Release.UnsavedLost")}" : text);
    }

    /// <summary>Diskin (salt okunur ya da yazma) tanıtıcısına gelen aygıt olayı; yalnız BU nesneye dokunur, aynı yere sonradan bağlanan diske değil.</summary>
    private void OnHandleEvent(TrackedDisk disk, DeviceNotifications.NotifyAction action)
    {
        switch (action)
        {
            case DeviceNotifications.NotifyAction.QueryRemove:
                // Windows diski çıkarmak istiyor: tanıtıcıyı geri çağrının içinde, eşzamanlı olarak kapat. Sonucu bildirecek kayıt yoksa
                // (kaydolunamadı) hemen söylenir
                if (disk.RemovalWatch is null)
                    ReleaseDisk(disk.Key, WinText.U("Release.SafeToRemove"), rememberReleased: true, closeKind: "eject", expected: disk);
                else if (ReleaseDisk(disk.Key, "", rememberReleased: true, notify: false, closeKind: "eject", expected: disk, awaitOutcome: true))
                    ServiceLog.Write(WinText.T("Svc.RemovalAsked", disk.Key));
                break;
            case DeviceNotifications.NotifyAction.QueryRemoveFailed:
                if (!TakeRemoving(disk)) break; // soru bize gelmeden de gelebilir
                ServiceLog.Write(WinText.T("Svc.RemovalRefused", disk.Key));
                if (disk.Removal is { LostChanges: true }) AddNotice("uyarı", $"{disk.Description}: {WinText.U("Release.UnsavedLost")}");
                QueueRescan();
                break;
            case DeviceNotifications.NotifyAction.RemovePending:
                bool asked;
                lock (_gate) asked = _removing.TryGetValue(disk.Key, out var removing) && ReferenceEquals(removing, disk);
                if (asked) ScanRequested?.Invoke(); // çıkıyor: aygıtın kaybolduğunu tarama görür (CheckForRemovedDisks)
                else ReleaseDisk(disk.Key, WinText.U("Release.Removed"), rememberReleased: false, expected: disk); // aygıt daha yazabilir: oturum kaydedilir
                break;
            case DeviceNotifications.NotifyAction.RemoveComplete:
                if (TakeRemoving(disk)) OnRemoved(disk);
                // Aygıt gitti (kablo çekildi; 1.9.9): ölü aygıta kaydetmek denenmez. Önceden "kaydedilemedi" ve "çıkarıldı" iki ayrı bildirimdi,
                // rapora da kayıt hatası gidiyordu; taramanın aynı durumda yaptığı gibi tek uyarı
                else ReleaseDisk(disk.Key, WinText.U("Release.Removed"), rememberReleased: false, abandonWrites: true, expected: disk);
                break;
            case DeviceNotifications.NotifyAction.CustomEvent:
                // ör. başka bir program bölüm tablosunu yazdı: geri çağrıyı bekletmeden tarama iste (kimlik denetlenir)
                ScanRequested?.Invoke();
                break;
        }
    }

    /// <summary>
    /// Hizmetten tarama isteği (diske özel aygıt olayı geldi ya da takılan disk henüz hazır değil); hizmet kısa bir gecikmeyle
    /// tek tarama yapar.
    /// </summary>
    public event Action? ScanRequested;

    private static string ChangedReason =>
        WinText.U("Release.Changed");

    /// <summary>
    /// "&lt;disk&gt; ("&lt;birim&gt;", …) &lt;Release.*&gt;." bildirimi. Aradaki boşluk ve sondaki nokta dile göre (1.9.9; Japonca ve Çincede
    /// "。", Japonca ve Korecede konu eki diske bitişik).
    /// </summary>
    private static string RemovalSentence(TrackedDisk disk, IReadOnlyList<string> volumes, string reason) =>
        WinText.U("Release.Sentence", volumes.Count == 0 ? disk.Description : $"{disk.Description} ({string.Join(", ", volumes.Select(v => $"\"{v}\""))})", reason);

    /// <summary>Yalnız geliştirme modu: sıradaki bu kadar kimlik okuması hata verir ("dev-identity-fail").</summary>
    private int _devIdentityFailures;
    /// <summary>Yalnız geliştirme modu: uyanıştaki checkpoint karşılaştırmasının sıradaki bu kadar okuması hata verir.</summary>
    private int _devCompareFailures;
    private volatile bool _devIdentityTimeouts;

    private void DevFail(ref int failures, string diskKey)
    {
        if (_imageSources is null || Interlocked.Decrement(ref failures) < 0) return;
        ServiceLog.Write("APFS_DEV_IDENTITY_FAIL");
        throw new ApfsException(ApfsErrorCode.IoError, _devIdentityTimeouts ? WinText.T("Raw.ReadTimedOut", diskKey, 30) : "APFS_DEV_IDENTITY_FAIL");
    }

    /// <summary>Bölümün yazılabilir sürücüleri (<see cref="_gate"/> altında çağrılır).</summary>
    private static List<ApfsWritableFileSystem> WritableFileSystems(TrackedDisk disk, int container) =>
        [.. disk.Volumes.Where(v => v.ContainerIndex == container && v.WritableMount is not null).Select(v => v.WritableMount!.FileSystem)];

    /// <summary>Diskin bütün yazma oturumlarını kimlik yüzünden bekletir (<see cref="TrackedDisk.IdentityLock"/> altında); oturum yoksa false.</summary>
    private bool HoldWritesForIdentity(TrackedDisk disk)
    {
        bool any = false;
        lock (_gate) // bayrak kararla aynı kilitte (uyku bekletmesiyle yarışmasın)
            foreach (var (p, w) in disk.Writes)
            {
                w.IdentityHold = true;
                foreach (var fs in WritableFileSystems(disk, p)) fs.SetWriteHold(true);
                any = true;
            }
        return any;
    }

    /// <summary>Okuma süresi doldu (disk yanıt vermiyor), başka bir okuma hatası değil.</summary>
    private static bool TimedOut(Exception e) => e is ApfsException { DetailKey: "Raw.ReadTimedOut" };

    /// <summary>Kimlik doğrulandı: kimlik bekletmesi kalkar (uyku işaretli oturum bekletmede kalır; <see cref="TrackedDisk.IdentityLock"/> altında).</summary>
    /// <returns>Bekletilen oturum vardı.</returns>
    private bool ReleaseIdentityHold(TrackedDisk disk)
    {
        bool any = false;
        lock (_gate) // karar ve bayrak aynı kilitte: araya giren uyku işaretli oturumu bekletmesiz bırakamaz (inceleme)
            foreach (var (p, w) in disk.Writes)
            {
                if (!w.IdentityHold) continue;
                w.IdentityHold = false;
                any = true;
                if (w.Sleep == SleepNone)
                    foreach (var fs in WritableFileSystems(disk, p)) fs.SetWriteHold(false);
            }
        return any;
    }

    /// <summary>
    /// Kaybolan (okuma hatası veren) ve içeriği değişen (APFS kimliği tutmayan: ör. Rufus ile biçimlendirilmiş) diskleri
    /// bırakır. Değişen diskte yazma oturumu kaydedilmeden terk edilir; disk "bırakıldı" sayılmaz, yeni içerik APFS ise
    /// sonraki tarama onu bağlar.
    /// </summary>
    /// <returns>Uykudan sonra değişmiş bulunan bir disk bırakıldı: hemen yeniden bağlansın.</returns>
    private bool CheckForRemovedDisks()
    {
        List<TrackedDisk> disks;
        lock (_gate) disks = [.. _disks.Values];
        List<TrackedDisk> verified = [];
        bool changedAsleep = false;
        foreach (var d in disks)
        {
            long resumeCheck; // kimlikten önce okunur: bu arada gelen yeni uykunun borcu aşağıda silinmesin
            lock (_gate) resumeCheck = d.ResumeCheck;
            string? now; // null = okunamadı (çıkarılmış)
            string before;
            // Kimlik oku-karşılaştır-uygula, bir bölümün Close'uyla (kimliği değiştirir ve tazeler) aynı kilit altında
            lock (d.IdentityLock)
            {
                lock (_gate) if (!_disks.TryGetValue(d.Key, out var current) || !ReferenceEquals(current, d)) continue;
                bool timedOut = false;
                try
                {
                    DevFail(ref _devIdentityFailures, d.Key); // yalnız geliştirme modu (testler, "dev-identity-fail")
                    now = PartitionLocator.Fingerprint(d.Device);
                }
                catch (ApfsException e) when (e.Code is ApfsErrorCode.IoError or ApfsErrorCode.NotFound) { (now, timedOut) = (null, TimedOut(e)); }
                catch (ObjectDisposedException) { now = null; } // bu arada başka bir istek diski bıraktı
                catch (ApfsException) { now = ""; }              // bölüm tablosu/kapsayıcı başı bozuk: içerik değişmiş
                catch (Exception e)
                {
                    ServiceLog.Write(WinText.T("Svc.DiskCheckFailed", d.Key, e.Message));
                    continue;
                }
                // Yazma oturumlu diskte İLK okuma hatası (1.9.1): oturum HEMEN bekletilir (commit yok, değiştiren çağrı ret) ve
                // tarama istenir; uyanıştaki geçici G/Ç hatası kaydedilmemiş değişiklikleri attırmasın. Sonraki denetim karar verir:
                // kimlik tutarsa bekletme kalkar; yine hata ya da farklı kimlik → aşağıdaki gibi kaydedilmeden bırakılır. Bekletme
                // 1.1.1 güvencesini korur (biçimlendirme okuma hatası da doğurabilir: bekletilen oturum diske yazmaz).
                if (now is null)
                {
                    bool writing, gone = d.IdentityStrikes.Add(timedOut);
                    lock (_gate)
                    {
                        writing = d.Writes.Count > 0;
                        d.IdentityInDoubt = true;
                    }
                    if (writing && !d.WritesHeldUnread && HoldWritesForIdentity(d))
                    {
                        d.WritesHeldUnread = true;
                        ServiceLog.Write(WinText.T("Svc.WritesHeldUnreadable", d.Key));
                        ScanRequested?.Invoke();
                        continue;
                    }
                    // Salt okunur diskte (1.9.9) kaydedilecek bir şey yok, süren kopya var: bağlı kalır, hemen yeniden denenir. Süresi dolan
                    // okumada hızlı tarama istenmez (aynı bozuk yerin arkasında beklerdi): sıradaki 15 sn'lik tarama bakar. Uyanışın hemen
                    // ardından hatalar sayılmaz: hazır olması birkaç saniye süren disk düşmesin (çıkarılmış diski RemoveComplete bırakır)
                    bool waking = resumeCheck != 0 && Environment.TickCount64 < d.GraceUntil;
                    if (!writing && (!gone || waking))
                    {
                        if (!timedOut) ScanRequested?.Invoke();
                        continue;
                    }
                    // Yazma oturumundaki disk doğrulanamıyorsa da kaydedilmeden bırakılır: biçimlendirme okuma hatası da
                    // doğurabilir; gerçekten çekilmiş diske zaten yazılamaz.
                    ReleaseDisk(d.Key, WinText.U("Release.Removed"), rememberReleased: false, abandonWrites: true, expected: d);
                    continue;
                }
                d.IdentityStrikes.Reset();
                before = d.Fingerprint;
                bool writes;
                lock (_gate)
                {
                    d.IdentityInDoubt = now != before; // aşağıda karşılaştırılırken açılan yazma oturumu değişmiş diske yazmasın
                    writes = d.Writes.Count > 0;
                }
                if (now != before && (resumeCheck == 0 || writes))
                {
                    ReleaseDisk(d.Key, ChangedReason, rememberReleased: false, abandonWrites: true, expected: d, contentChanged: true);
                    changedAsleep |= resumeCheck != 0;
                    continue;
                }
                if (now == before)
                {
                    d.WritesHeldUnread = false;
                    if (ReleaseIdentityHold(d)) ServiceLog.Write(WinText.T("Svc.WritesResumedVerified", d.Key));
                }
            }
            // Uyku borcu kimlik kilidi DIŞINDA (halka bozuk yerde yavaş okunabilir; "Güvenle çıkar" ve Windows'un çıkarma sorusu onu beklemesin)
            if (resumeCheck != 0 && ReleasedAfterSleep(d, resumeCheck, before, now)) changedAsleep = true;
            else verified.Add(d);
        }
        // HFS+ bölümleri en sonda (yavaş bir bölüm hiçbir diskin APFS denetimini bekletmesin) ve kimlik kilidi DIŞINDA (birim bağlamak uzun
        // sürebilir, yazma oturumunun kapanışı onu beklemesin)
        foreach (var d in verified)
        {
            ReopenContainers(d);
            CheckHfsParts(d);
        }
        // Güvenli kaldırılmış ama aslında hâlâ takılı olmayan diskler listeden düşsün (yeniden takılınca bağlansın)
        List<string> released;
        lock (_gate) released = [.. _released];
        foreach (var key in released)
        {
            // Aygıt yolu \\.\ önekiyle (1.8.2): öneksiz ad göreli dosya yoluydu, çıkarılamayan disk hemen yeniden bağlanıyordu
            if (_imageSources is null ? RawDiskDevice.IsPresent(key) : File.Exists(key)) continue;
            TrackedDisk? removed;
            lock (_gate)
            {
                _released.Remove(key);
                removed = _removing.GetValueOrDefault(key);
            }
            if (removed is not null && TakeRemoving(removed)) OnRemoved(removed);
        }
        return changedAsleep;
    }

    /// <summary>
    /// Düşen bir okumanın sıradaki denemesi: disk takılalı ya da uyanalı az olduysa (<see cref="TrackedDisk.GraceUntil"/>) hemen (tarama
    /// istenir; aynı taramada ya da hemen ardındakinde ikinci kez değil); sonra HFS+ bölümündeki gibi (<see cref="Postpone"/>) bir sonraki
    /// taramada, ardından 1, 2, 4 … en çok 16 dakikada bir.
    /// </summary>
    private long RetryAt(TrackedDisk disk, ref int failures)
    {
        long now = Environment.TickCount64;
        if (now < disk.GraceUntil)
        {
            ScanRequested?.Invoke();
            return now + 900; // istenen tarama 1 sn sonra
        }
        return ++failures < 2 ? 0 : now + 60_000L * (1 << Math.Min(failures - 2, 4));
    }

    /// <param name="abandonWrites">Yazma oturumları varsa kaydetmeden bırak (bkz. <see cref="CloseWrite"/>).</param>
    /// <param name="expected">Verilirse yalnız anahtardaki disk hâlâ BU nesneyse bırakılır: tarama eski bir anlık görüntüyle
    /// çalışırken aynı anahtara yeni bağlanmış diski düşürmesin.</param>
    /// <param name="contentChanged">Disk başka bir programca değiştirildi (bildirimde kaydedilmeyen değişikliklerin nedeni farklı).</param>
    /// <remarks>
    /// Tekrar çağrılabilir: diskin her açık tanıtıcısının (salt okunur + her yazma tanıtıcısı) güvenli kaldırma kaydı buraya gelir;
    /// ilk çağrı BÜTÜN tanıtıcıları eşzamanlı kapatır (QueryRemove geri çağrısının içinde), sonrakiler bir şey bulmaz.
    /// </remarks>
    /// <param name="closeKind">Yazma oturumu varsa raporda kapanış biçimi (bkz. <see cref="CloseWrite"/>).</param>
    /// <param name="awaitOutcome">Windows'un çıkarma sorusu: sonucu daha belli değil (<see cref="_removing"/>). Kendi "Güvenle çıkar"ımız bunu
    /// VERMEZ: her ret denemesinde gelen "reddedildi" olayı diski denemelerin arasında geri bağlardı.</param>
    /// <returns>true: disk bu çağrıyla bırakıldı; false: listede yoktu ya da <paramref name="expected"/> değildi.</returns>
    private bool ReleaseDisk(string key, string reason, bool rememberReleased, bool notify = true, bool abandonWrites = false,
        TrackedDisk? expected = null, bool contentChanged = false, string closeKind = "removed", StrongBox<bool>? saveFailed = null,
        bool awaitOutcome = false)
    {
        TrackedDisk? disk;
        lock (_gate)
        {
            if (!_disks.TryGetValue(key, out disk) || (expected is not null && !ReferenceEquals(disk, expected))) return false;
            _disks.Remove(key);
            // Süren kilit açma (PBKDF2) sıradaki kayda geçmeden, süren bağlama (MountContainer) listeye eklemeden dursun: listeden çıkmasıyla
            // AYNI kilitte (iptali yalnız yoklayan var, burada çalışan geri çağrı yok)
            disk.Released.Cancel();
            if (rememberReleased) _released.Add(key);
            if (awaitOutcome) _removing[key] = disk;
            if (!contentChanged) _hfsChanged.Remove(key); // çıkarıldı: aynı yere takılan disk (başkası da olabilir) bildirimini alsın
            RefreshNameClashes();
        }
        // Okunan içerik değişiyor; çekilen diskin kurtarmasını kendi tutamağının olayı bitirir (bozuk diskte kimlik okunamaması çekilme değildir)
        if (contentChanged) EndRecoveryOf(key, RecoveryJob.EndReason.Changed);
        bool abandoned, lostChanges = false, notSaved = false;
        int sleepOutcome = SleepNone, plainWrites = 0;
        List<TrackedVolume> mounted;
        List<int> writes;
        lock (disk.IdentityLock) // süren bir bölüm kapatması bitsin; aygıtlar onun altından çekilmesin
        {
            // Kablo çekildi: az önceki hatalar (az önce biten arızalı kapanış dahil) onun sonucuydu, sorulmaz (1.9.9)
            if (closeKind == "removed") _reports?.Held.Removed(key, PulledProblemWindow);
            lock (_gate)
            {
                writes = [.. disk.Writes.Keys];
                mounted = [.. disk.Volumes];
            }
            foreach (int p in writes)
            {
                bool saved = CloseWrite(disk, p, abandonWrites, contentChanged ? "changed" : closeKind, out bool closed, out bool lost, out int sleep);
                // Kaydederek kapatma düştü (bildirimini CloseWrite verdi; 1.9.6): çağıran "bırakıldı" demesin
                if (closed && !saved && !abandonWrites && sleep == SleepNone) notSaved = true;
                lostChanges |= lost;
                if (sleep != SleepNone) sleepOutcome = WorseSleep(sleepOutcome, sleep);
                else if (closed) plainWrites++;
            }
            abandoned = abandonWrites && plainWrites > 0;
            foreach (var tv in mounted)
            {
                // Sürücü alınıp boşaltılır (_gate altında): o anda kilit açan istek aynı sürücüyü ikinci kez ayırmasın
                ApfsMount? mount;
                lock (_gate) (mount, tv.Mount) = (tv.Mount, null);
                try { mount?.Dispose(); } catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", key, e.Message)); }
            }
            List<ApfsContainer> containers;
            lock (_gate) containers = [.. disk.Containers.Values];
            foreach (var c in containers) c.Dispose();
            disk.Device.Dispose();
            if (awaitOutcome)
                disk.Removal = new RemovalOutcome([.. mounted.Where(v => v.State == VolumeStatus.Mounted).Select(v => v.Name)], lostChanges,
                    Quiet: (notSaved && !lostChanges) || (sleepOutcome != SleepNone && plainWrites == 0));
            else disk.RemovalWatch?.Dispose();
            List<VolumeKey> keys;
            lock (_gate) { keys = [.. disk.Keys.Values]; disk.Keys.Clear(); }
            foreach (var k in keys) k.Dispose(); // çıkarılan/değişen diskin anahtarı bellekte kalmasın
        }
        if (saveFailed is not null) saveFailed.Value = notSaved;
        // Yalnız geliştirme modu (testler): bırakılan diskten sonra bellekte kalan çözülmüş anahtar sayısı
        if (_imageSources is not null && Environment.GetEnvironmentVariable("APFS_DEV_LIVE_KEYS") == "1")
            ServiceLog.Write($"APFS_DEV_LIVE_KEYS released {VolumeKey.LiveCount} crypto {VolumeCrypto.LiveCount}");
        bool repeated = contentChanged && HfsChangedRecently(disk, mark: true);
        if (contentChanged && !repeated) _reports?.Record(() => Event("disk-changed", abandoned ? "abandoned" : "ok", disk, null));
        if (reason.Length > 0) ServiceLog.Write($"{key}: {reason}.");
        // Uyku işaretli oturumların diski (uyanışta çekilip gelen USB, ya da uyanış gelmeden Güvenle çıkar): karar bildirimi her yolda,
        // disk başına tek (1.9.1; inceleme: Güvenle çıkar'ın notify:false'u yutuyordu). Diskte uykudan sonra açılmış işaretsiz bir
        // oturum da terk edildiyse onun bildirimi ayrıca verilir
        if (sleepOutcome != SleepNone) AddSleepNotice(disk, sleepOutcome);
        if (!notify || repeated) return true;
        if (sleepOutcome != SleepNone && plainWrites == 0) return true;
        // Salt okunur diskin kablosu çekildi: veri riski yok, kullanıcı biliyor (Windows da USB çekilince susar) → yalnız günlük.
        // Yazma oturumu vardıysa ya da içerik değiştiyse uyarı kalır. Karar türle verilir, çevrilmiş metinle değil.
        if (closeKind == "removed" && !contentChanged && plainWrites == 0) return true;
        string text = RemovalSentence(disk, [.. mounted.Where(v => v.State == VolumeStatus.Mounted).Select(v => v.Name)], reason);
        // Kayıp cümlesi yalnız terk edilen oturumda kaydedilmemiş değişiklik varsa (1.9.1): önceden son değişiklikler zaten
        // kaydedilmişken de "kaydedilmemiş son değişiklikler yazılamadı" deniyordu. Düzey yazma oturumu terk edildiyse yine "uyarı".
        if (lostChanges)
            text += " " + (contentChanged
                ? WinText.U("Release.UnsavedNotWrittenChanged")
                : WinText.U("Release.UnsavedLost"));
        AddNotice(abandoned ? "uyarı" : "bilgi", text);
        return true;
    }
}
