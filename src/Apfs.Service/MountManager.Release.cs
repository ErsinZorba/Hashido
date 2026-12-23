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
            foreach (var part in _disks.Values.SelectMany(d => d.Hfs)) part.NextTry = 0; // okunamayan HFS+ bölümü de hemen denensin
        }
        RawDiskDevice.ForgetStalled(); // okuması yanıt vermediği için bir süre açılmayan diskler de
    }

    private void OnHandleEvent(string key, DeviceNotifications.NotifyAction action)
    {
        switch (action)
        {
            case DeviceNotifications.NotifyAction.QueryRemove:
                // Windows diski çıkarmak istiyor: tanıtıcıyı geri çağrının içinde, eşzamanlı olarak kapat.
                ReleaseDisk(key, WinText.U("Release.SafeToRemove"), rememberReleased: true, closeKind: "eject");
                break;
            case DeviceNotifications.NotifyAction.QueryRemoveFailed:
                lock (_gate) _released.Remove(key);
                QueueRescan();
                break;
            case DeviceNotifications.NotifyAction.RemovePending:
            case DeviceNotifications.NotifyAction.RemoveComplete:
                ReleaseDisk(key, WinText.U("Release.Removed"), rememberReleased: false);
                lock (_gate) _released.Remove(key);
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

    /// <summary>Yalnız geliştirme modu: sıradaki bu kadar kimlik okuması hata verir ("dev-identity-fail").</summary>
    private int _devIdentityFailures;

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

    /// <summary>Kimlik doğrulandı: kimlik bekletmesi kalkar (uyku işaretli oturum bekletmede kalır; <see cref="TrackedDisk.IdentityLock"/> altında).</summary>
    private void ReleaseIdentityHold(TrackedDisk disk)
    {
        lock (_gate) // karar ve bayrak aynı kilitte: araya giren uyku işaretli oturumu bekletmesiz bırakamaz (inceleme)
            foreach (var (p, w) in disk.Writes)
            {
                if (!w.IdentityHold) continue;
                w.IdentityHold = false;
                if (w.Sleep == SleepNone)
                    foreach (var fs in WritableFileSystems(disk, p)) fs.SetWriteHold(false);
            }
    }

    /// <summary>
    /// Kaybolan (okuma hatası veren) ve içeriği değişen (APFS kimliği tutmayan: ör. Rufus ile biçimlendirilmiş) diskleri
    /// bırakır. Değişen diskte yazma oturumu kaydedilmeden terk edilir; disk "bırakıldı" sayılmaz, yeni içerik APFS ise
    /// sonraki tarama onu bağlar.
    /// </summary>
    private void CheckForRemovedDisks()
    {
        List<TrackedDisk> disks;
        lock (_gate) disks = [.. _disks.Values];
        List<TrackedDisk> verified = [];
        foreach (var d in disks)
        {
            // Kimlik oku-karşılaştır-uygula, bir bölümün Close'uyla (kimliği değiştirir ve tazeler) aynı kilit altında
            lock (d.IdentityLock)
            {
                lock (_gate) if (!_disks.TryGetValue(d.Key, out var current) || !ReferenceEquals(current, d)) continue;
                string? now; // null = okunamadı (çıkarılmış)
                try
                {
                    // Yalnız geliştirme modu (testler, "dev-identity-fail"): sıradaki n kimlik okuması okuma hatası verir
                    if (_imageSources is not null && Interlocked.Decrement(ref _devIdentityFailures) >= 0)
                    {
                        ServiceLog.Write("APFS_DEV_IDENTITY_FAIL");
                        throw new ApfsException(ApfsErrorCode.IoError, "APFS_DEV_IDENTITY_FAIL");
                    }
                    now = PartitionLocator.Fingerprint(d.Device);
                }
                catch (ApfsException e) when (e.Code is ApfsErrorCode.IoError or ApfsErrorCode.NotFound) { now = null; }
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
                if (now is null && !d.IdentityUnreadOnce && HoldWritesForIdentity(d))
                {
                    d.IdentityUnreadOnce = true;
                    ServiceLog.Write(WinText.T("Svc.WritesHeldUnreadable", d.Key));
                    ScanRequested?.Invoke();
                    continue;
                }
                // Yazma oturumundaki disk doğrulanamıyorsa da kaydedilmeden bırakılır: biçimlendirme okuma hatası da
                // doğurabilir; gerçekten çekilmiş diske zaten yazılamaz.
                if (now is null)
                    ReleaseDisk(d.Key, WinText.U("Release.Removed"), rememberReleased: false, abandonWrites: true, expected: d);
                else if (now != d.Fingerprint)
                    ReleaseDisk(d.Key, ChangedReason, rememberReleased: false, abandonWrites: true, expected: d, contentChanged: true);
                else if (d.IdentityUnreadOnce)
                {
                    d.IdentityUnreadOnce = false;
                    ReleaseIdentityHold(d);
                    ServiceLog.Write(WinText.T("Svc.WritesResumedVerified", d.Key));
                    verified.Add(d);
                }
                else verified.Add(d);
            }
        }
        // HFS+ bölümleri en sonda (yavaş bir bölüm hiçbir diskin APFS denetimini bekletmesin) ve kimlik kilidi DIŞINDA (birim bağlamak uzun
        // sürebilir, yazma oturumunun kapanışı onu beklemesin)
        foreach (var d in verified) CheckHfsParts(d);
        // Güvenli kaldırılmış ama aslında hâlâ takılı olmayan diskler listeden düşsün (yeniden takılınca bağlansın)
        if (_imageSources is null)
        {
            List<string> released;
            lock (_gate) released = [.. _released];
            // Aygıt yolu \\.\ önekiyle (1.8.2): öneksiz ad göreli dosya yoluydu, çıkarılamayan disk hemen yeniden bağlanıyordu
            foreach (var key in released)
                if (!RawDiskDevice.IsPresent(key)) lock (_gate) _released.Remove(key);
        }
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
    /// <returns>true: disk bu çağrıyla bırakıldı; false: listede yoktu ya da <paramref name="expected"/> değildi.</returns>
    private bool ReleaseDisk(string key, string reason, bool rememberReleased, bool notify = true, bool abandonWrites = false,
        TrackedDisk? expected = null, bool contentChanged = false, string closeKind = "removed", StrongBox<bool>? saveFailed = null)
    {
        TrackedDisk? disk;
        lock (_gate)
        {
            if (!_disks.TryGetValue(key, out disk) || (expected is not null && !ReferenceEquals(disk, expected))) return false;
            _disks.Remove(key);
            if (rememberReleased) _released.Add(key);
            if (!contentChanged) _hfsChanged.Remove(key); // çıkarıldı: aynı yere takılan disk (başkası da olabilir) bildirimini alsın
            RefreshNameClashes();
        }
        // Okunan içerik değişiyor; çekilen diskin kurtarmasını kendi tutamağının olayı bitirir (bozuk diskte kimlik okunamaması çekilme değildir)
        if (contentChanged) EndRecoveryOf(key, RecoveryJob.EndReason.Changed);
        disk.Released.Cancel(); // süren kilit açma (PBKDF2) sıradaki kayda geçmeden dursun
        bool abandoned, lostChanges = false;
        int sleepOutcome = SleepNone, plainWrites = 0;
        List<TrackedVolume> mounted;
        List<int> writes;
        lock (disk.IdentityLock) // süren bir bölüm kapatması bitsin; aygıtlar onun altından çekilmesin
        {
            lock (_gate)
            {
                writes = [.. disk.Writes.Keys];
                mounted = [.. disk.Volumes];
            }
            foreach (int p in writes)
            {
                bool saved = CloseWrite(disk, p, abandonWrites, contentChanged ? "changed" : closeKind, out bool closed, out bool lost, out int sleep);
                // Kaydederek kapatma düştü (bildirimini CloseWrite verdi; 1.9.6): çağıran "bırakıldı" demesin
                if (closed && !saved && !abandonWrites && sleep == SleepNone && saveFailed is not null) saveFailed.Value = true;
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
            disk.RemovalWatch?.Dispose();
            List<VolumeKey> keys;
            lock (_gate) { keys = [.. disk.Keys.Values]; disk.Keys.Clear(); }
            foreach (var k in keys) k.Dispose(); // çıkarılan/değişen diskin anahtarı bellekte kalmasın
        }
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
        var names = mounted.Where(v => v.State == VolumeStatus.Mounted).Select(v => $"\"{v.Name}\"").ToList();
        string text = $"{disk.Description}{(names.Count > 0 ? " (" + string.Join(", ", names) + ")" : "")} {reason}.";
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
