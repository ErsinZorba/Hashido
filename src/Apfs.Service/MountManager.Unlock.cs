using System.Diagnostics;
using Apfs.Crypto;
using Apfs.Mount;
using Apfs.Volume;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Parola ----------------

    /// <summary>
    /// Parola denemesi sınırı (1.8.2; kullanıcı kararı 2026-11-24 "disk kimliğine bağla"): sayaç bölümün APFS kimliği
    /// (kapsayıcı UUID'si) + deneyen hesabın SID'i başına, hizmetin belleğinde. İlk <see cref="FreeAttempts"/> yanlış beklemesiz;
    /// sonra her deneme 1, 2, 4… en çok <see cref="MaxDelayUnits"/> birim (1 sn) bekler — eşzamansız, <see cref="_gate"/> ve
    /// <c>Switching</c> dışında. Doğru parolada sıfırlanır; disk çıkarılıp takılınca SÜRER (çıkar + yeniden tara döngüsüyle aşılmasın),
    /// başka disk kendi sayacını alır. Başka hesabın denemeleri sahibini bekletmez. Aynı sayaca bekleyen/süren deneme varken yenisi
    /// "önceki istek bitmedi". Toplam: kilit açma bütçesi (≤ ~20 sn) + 20 sn, tepsinin 60 sn'sinin altında. Arayüz metni değişmez.
    /// </summary>
    private sealed class UnlockAttempts
    {
        public int Failures;
        public bool Busy;
        public long LastUse;
    }

    private const int FreeAttempts = 5, MaxDelayUnits = 20, MaxAttemptCounters = 1024;
    private readonly Dictionary<string, UnlockAttempts> _attempts = new(StringComparer.Ordinal); // _gate altında

    /// <summary>Bekleme birimi: 1 sn; yalnız geliştirme modunda (testler) <c>APFS_DEV_UNLOCK_DELAY_UNIT_MS</c> ile kısaltılır.</summary>
    private int DelayUnitMs =>
        _imageSources is not null && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_UNLOCK_DELAY_UNIT_MS"), out int ms) && ms > 0 ? ms : 1000;

    /// <summary>Kanalda hesabı öğrenilemeyen çağıranın kimliği (<c>PipeServer.CallerOf</c>).</summary>
    public const string AnonymousCaller = "?";

    /// <summary>Kanaldan gelen kilit açma: deneme sınırından geçer, sonra <see cref="Unlock"/>.</summary>
    /// <param name="caller">İsteyen hesabın SID'i (öğrenilemezse "?").</param>
    public async Task<UnlockResponse> UnlockAsync(string diskKey, int container, int volumeIndex, string password, string caller)
    {
        // Hesabını vermeyen (anonim düzeyle bağlanan) istemci parola denemez (1.9.1): önceden ortak "?" sayacıyla her hesaba
        // ikinci bir deneme hakkı açılıyordu. Ürünün istemcileri hep Identification düzeyiyle bağlanır.
        if (caller == AnonymousCaller) return new UnlockResponse(false, WinText.U("Unlock.Failed"));
        string? counter = null;
        lock (_gate)
            // Sayaç yalnız gerçekten parola bekleyen salt okunur bölümde (öbür durumlarda Unlock parolaya bakmadan reddeder)
            if (_disks.GetValueOrDefault(diskKey) is { } disk && disk.Containers.GetValueOrDefault(container) is { } c
                && disk.Volumes.Any(v => v.ContainerIndex == container && v.Index == volumeIndex && v.State == VolumeStatus.NeedsPassword))
                counter = $"{c.Superblock.Uuid:D}|{caller}";
        return await LimitAttemptsAsync(counter, diskKey, () => Task.Run(() => Unlock(diskKey, container, volumeIndex, password)));
    }

    /// <summary>Parola denemesini sayacıyla sınırlar (<see cref="UnlockAttempts"/>); kurtarmanın kilit açması da buradan geçer.</summary>
    /// <param name="id">Sayaç: kapsayıcının UUID'si ve hesap; null: sınırsız (parolaya bakılmayacak).</param>
    private async Task<UnlockResponse> LimitAttemptsAsync(string? id, string diskKey, Func<Task<UnlockResponse>> unlock)
    {
        UnlockAttempts? attempts = null;
        int delayMs = 0;
        if (id is not null)
            lock (_gate)
            {
                if (!_attempts.TryGetValue(id, out attempts))
                {
                    if (_attempts.Count >= MaxAttemptCounters) ForgetOldestAttempts();
                    _attempts[id] = attempts = new UnlockAttempts();
                }
                if (attempts.Busy) return new UnlockResponse(false, WinText.U("Write.PreviousRequestPending"));
                attempts.Busy = true;
                attempts.LastUse = Environment.TickCount64;
                if (attempts.Failures >= FreeAttempts)
                    delayMs = DelayUnitMs * Math.Min(MaxDelayUnits, 1 << Math.Min(attempts.Failures - FreeAttempts, 5));
            }
        try
        {
            if (delayMs > 0)
            {
                ServiceLog.Write(WinText.T("Svc.UnlockDelayed", diskKey, delayMs));
                await Task.Delay(delayMs);
            }
            var r = await unlock();
            if (attempts is not null)
                lock (_gate)
                {
                    if (r.Ok) attempts.Failures = 0;
                    else if (r.Code == nameof(ApfsErrorCode.WrongPassword)) attempts.Failures++;
                }
            return r;
        }
        finally
        {
            if (attempts is not null) lock (_gate) attempts.Busy = false;
        }
    }

    /// <summary>Sayaç sınırı dolunca en uzun süredir kullanılmayan boştaki sayaç bırakılır (<see cref="_gate"/> altında).</summary>
    private void ForgetOldestAttempts()
    {
        string? oldest = null;
        long when = long.MaxValue;
        foreach (var (id, a) in _attempts)
            if (!a.Busy && a.LastUse < when) (oldest, when) = (id, a.LastUse);
        if (oldest is not null) _attempts.Remove(oldest);
    }

    /// <param name="container">APFS bölüm sırası (birim sırası bölüm içindedir; çok bölümlü diskte ikisi de gerekir).</param>
    public UnlockResponse Unlock(string diskKey, int container, int volumeIndex, string password)
    {
        TrackedDisk? disk;
        TrackedVolume? tv;
        lock (_gate)
        {
            disk = _disks.GetValueOrDefault(diskKey);
            if (disk is null) return new UnlockResponse(false, WinText.U("Unlock.NotWaiting"));
            // Kilit açma da bölümün durumunu değiştirir: yazma geçişiyle (aynı bölümün birimleri ayrılıp yeniden kurulurken) yarışmasın
            if (disk.Switching.Contains(container)) return new UnlockResponse(false, WinText.U("Write.PreviousRequestPending"));
            tv = disk.Volumes.FirstOrDefault(x => x.ContainerIndex == container && x.Index == volumeIndex && x.State == VolumeStatus.NeedsPassword);
            // Çipli şifre (1.9.4): parola denenmez (anahtar diskte değil)
            if (tv is null && disk.Volumes.Any(x => x.ContainerIndex == container && x.Index == volumeIndex && x.State == VolumeStatus.HardwareEncrypted))
                return new UnlockResponse(false, WinText.U("Volume.HardwareEncrypted"), Code: nameof(ApfsErrorCode.Unsupported));
            if (tv is null) return new UnlockResponse(false, WinText.U("Unlock.NotWaiting"));
            // Yazma açıkken kilitli birim dokunulmadan kalır (1.7.0): kapsayıcısı oturumdan önceki hâlidir, açılırsa bayat okurdu
            if (disk.Writes.ContainsKey(container)) return new UnlockResponse(false, WinText.U("Unlock.ReadOnlyFirst"));
            disk.Switching.Add(container);
        }
        try
        {
            return UnlockCore(disk, tv, container, password);
        }
        finally
        {
            lock (_gate) disk.Switching.Remove(container);
        }
    }

    /// <remarks>
    /// 1.8.2: kilit açma sürerken disk bırakılabilir (Güvenle çıkar, kablo, içerik değişti). <see cref="ReleaseDisk"/> o anda
    /// diskin anahtarlarını siler ve bağlı sürücülerini ayırır; ama bu çağrının henüz eklemediği anahtarı ve henüz bağlamadığı
    /// sürücüyü göremez. Bu yüzden anahtar ancak disk hâlâ listedeyken eklenir (<see cref="_gate"/> altında: ekleme ya bırakmadan
    /// önce olur — bırakma onu siler — ya da hiç olmaz), bağlamadan sonra yeniden bakılır: disk gittiyse sürücü burada ayrılır ve
    /// "bağlandı" denmez (önceden sahipsiz bir sürücü harfi, yanlış "bağlandı" yanıtı ve bellekte kalan anahtar olabiliyordu).
    /// </remarks>
    private UnlockResponse UnlockCore(TrackedDisk disk, TrackedVolume tv, int container, string password)
    {
        VolumeKey? key = null;
        ApfsVolume? opened = null; // TryMount'a geçene dek bu yöntemin (disk giderse finally atar: şifreleyici bellekte kalmasın)
        Guid? uuid = null;
        UnlockResponse? gone = null;
        var watch = Stopwatch.StartNew();
        try
        {
            uuid = tv.Container!.VolumeUuid(tv.Oid);
            key = VolumeKey.Unlock(tv.Container, uuid.Value, password, disk.Released.Token);
            var v = opened = ApfsVolume.Open(tv.Container, tv.Oid, key);
            // Yalnız geliştirme modu (testler): kilit açma ↔ çıkarma yarışını sınamak için pencereyi genişletir — anahtar türetildi, henüz eklenmedi
            DevPause("APFS_DEV_UNLOCK_DELAY_MS");
            lock (_gate)
            {
                if (!IsAttached(disk)) return gone = DiskGoneDuringUnlock(disk, tv, uuid); // anahtar eklenmez, finally siler
                if (disk.Keys.Remove(uuid.Value, out var old)) old.Dispose();
                disk.Keys[uuid.Value] = key;
            }
            key = null; // sahipliği diske geçti (disk bundan sonra bırakılırsa ReleaseDisk siler)
            opened = null; // birim TryMount'un (bağlarsa sürücünün, bağlamazsa atar)
            TryMount(disk, tv, v, notifyFailure: false); // sonuç yalnız yanıtta: tepsi balonu ya da parola penceresi
            DevPause("APFS_DEV_UNLOCK_MOUNTED_DELAY_MS"); // yalnız geliştirme modu: birim bağlandı, yanıt henüz yok
            // Bağlılık, durum, bağlama noktası ve ileti AYNI kilit altında okunur: arada disk bırakılırsa (ReleaseDisk sürücüyü
            // boşaltır, durumu değiştirmez) yanıt boş sürücüye erişip istisnayla yanıtsız kalıyordu
            bool attached;
            string state;
            string? mountPoint, message, failureCode, failureDetail;
            lock (_gate) (attached, state, mountPoint, message, failureCode, failureDetail) =
                (IsAttached(disk), tv.State, tv.Mount?.MountPoint, tv.Message, tv.FailureCode, tv.FailureDetail);
            if (!attached) return gone = DiskGoneDuringUnlock(disk, tv, uuid);
            DevPause("APFS_DEV_UNLOCK_RESPOND_DELAY_MS"); // yalnız geliştirme modu: bağlılık denetlendi, yanıt henüz kurulmadı
            if (state == VolumeStatus.Mounted && mountPoint is null) return gone = DiskGoneDuringUnlock(disk, tv, uuid);
            Func<System.Text.Json.Nodes.JsonObject> build = () => Event("unlock", state == VolumeStatus.Mounted ? "ok" : "fail", disk, container)
                .WithCode(failureCode).WithDetail(state == VolumeStatus.Mounted ? null : failureDetail).WithDuration(watch.Elapsed);
            if (state == VolumeStatus.Mounted)
            {
                ProblemSolved(disk, container, "unlock");
                _reports?.Record(build);
            }
            else Problem(disk, container, message ?? WinText.U("Unlock.MountFailed"), build);
            return state == VolumeStatus.Mounted
                ? new UnlockResponse(true, WinText.U("Unlock.Mounted", v.Name, mountPoint))
                : new UnlockResponse(false, message ?? WinText.U("Unlock.MountFailed"));
        }
        catch (ApfsException e)
        {
            // Bu arada bırakılan diskte (PBKDF2 iptal edildi, aygıt kapandı) sonuç parola hakkında bir şey söylemez
            bool attached;
            lock (_gate) attached = IsAttached(disk);
            if (!attached) return gone = DiskGoneDuringUnlock(disk, tv, uuid);
            // Parola yanlışsa günlüğe yalnızca olay yazılır, parola asla.
            ServiceLog.Write(WinText.T("Svc.UnlockFailed", disk.Key, tv.Name, e.Code));
            Problem(disk, container, e.Message, () => Event("unlock", "fail", disk, container).WithCode(e.Code.ToString()).WithDetail(e.DetailKey)
                .WithDuration(watch.Elapsed));
            return new UnlockResponse(false, e.Message, Code: e.Code.ToString());
        }
        catch (ObjectDisposedException)
        {
            // Bırakılan diskin kapsayıcısı/aygıtı kapatıldı (önceden yakalanmıyordu: istek yanıtsız kalıyordu)
            return gone = DiskGoneDuringUnlock(disk, tv, uuid);
        }
        finally
        {
            opened?.Dispose();
            key?.Dispose();
            // Yalnız geliştirme modu (testler): yarıştan sonra bellekte kalan anahtar ve şifreleyici sayısı (0 olmalı)
            if (gone is not null && _imageSources is not null) ServiceLog.Write($"APFS_DEV_LIVE_KEYS {VolumeKey.LiveCount} crypto {VolumeCrypto.LiveCount}");
        }
    }

    /// <summary>
    /// Kilit açılırken disk bırakıldı: bu çağrının bağladığı sürücü (bırakma onu görmediyse) ayrılır; yanıt "disk artık takılı
    /// değil", kod yok (tepsi kayıtlı parolaya dokunmaz). Anahtarı finally (eklenmediyse) ya da bırakma siler; bırakmadan SONRA
    /// eklenmiş olsa da (ekleme öncesi denetim bunu zaten önler) burada silinir: hiçbir yolda bellekte kalmaz.
    /// </summary>
    private UnlockResponse DiskGoneDuringUnlock(TrackedDisk disk, TrackedVolume tv, Guid? uuid)
    {
        ApfsMount? mount;
        VolumeKey? orphan = null;
        lock (_gate)
        {
            (mount, tv.Mount) = (tv.Mount, null);
            if (uuid is Guid u && disk.Keys.Remove(u, out var k)) orphan = k;
        }
        orphan?.Dispose();
        try { mount?.Dispose(); } catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", disk.Key, e.Message)); }
        ServiceLog.Write(WinText.T("Svc.UnlockDiskGone", disk.Key, tv.Name));
        return new UnlockResponse(false, WinText.U("Disk.Gone"));
    }
}
