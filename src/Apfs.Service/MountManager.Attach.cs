using System.Diagnostics;
using Apfs.Container;
using Apfs.Crypto;
using Apfs.Diagnostics;
using Apfs.IO;
using Apfs.Mount;
using Apfs.Partitions;
using Apfs.Volume;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    /// <returns>true: disk yayımlandı (aygıtın sahibi artık o); false: hizmet bu arada durduruldu, bağlananlar ayrıldı (aygıtı
    /// çağıran bırakır).</returns>
    private bool AttachDisk(string key, IBlockDevice device)
    {
        long sleeps;
        lock (_gate) sleeps = _resumeChecks;
        string fingerprint = PartitionLocator.Fingerprint(device);
        var survey = PartitionLocator.Survey(device);
        int count = survey.Apfs.Count;
        if (count == 0) RequireReadableHfs(device, survey.Hfs); // yalnız HFS+: aygıt henüz hazır değilse APFS diski gibi sessizce yeniden denenir
        var disk = new TrackedDisk(key, device) { Fingerprint = fingerprint, Model = ModelOf(device), ApfsCount = count, NextHfsContainer = count };
        lock (_gate) disk.NameClash = ClashesWithTracked(disk.Model, disk.Length); // bağlanırken çıkan bildirimler için
        disk.Facts = new DiskFacts(device is RawDiskDevice r ? ReportEvents.BusToken(r.QueryBusType() ?? -1) : "image", device.SectorSize,
            survey.Scheme switch { null => "none", "gpt" => "gpt", _ => null }, count); // MBR ve Apple haritası şemada yok: alan yazılmaz
        try
        {
            for (int p = 0; p < count; p++) MountContainer(disk, p, report: true);
            // Yalnız HFS+ taşıyan disk APFS diski gibi: birimleri bağlanınca yayımlanır. Karışık diskte aşağıda, disk yayımlandıktan sonra
            if (count == 0) foreach (var h in survey.Hfs) MountHfs(disk, AddHfsPart(disk, h), published: false, attaching: true);
            // Yalnız geliştirme modu (testler): bağlama ile diskin listeye girmesi arasındaki pencereyi genişletir
            DevPause("APFS_DEV_ATTACH_DELAY_MS", endsOnStop: true);
            if (device is RawDiskDevice raw)
                disk.RemovalWatch = DeviceNotifications.WatchHandle(raw.Handle, a => OnHandleEvent(disk, a));
            else if (_imageSources is not null)
                disk.RemovalWatch = DevWatch(key, a => OnHandleEvent(disk, a));
        }
        catch
        {
            // Bir bölüm bağlanırken ApfsException dışı istisna (1.9.1): önceki bölümlerin sürücüleri sahipsiz kalıyordu (öksüz
            // harf; disk hiç yayımlanmadı, tarama yeniden denediğinde ikinci harfle bağlanıyordu). İstisna yine yukarı (RescanCore).
            DetachUnpublished(disk);
            throw;
        }
        bool stopping;
        lock (_gate)
        {
            stopping = _disposed;
            if (!stopping)
            {
                _disks[key] = disk;
                if (_resumeChecks != sleeps) disk.ResumeCheck = ++_resumeChecks; // bağlanırken uyku oldu: borç ona yazılamamıştı
                RefreshNameClashes();
            }
        }
        if (stopping)
        {
            // Hizmet bağlarken durduruldu (1.9.1): Dispose diski göremezdi; bağlananlar burada ayrılır, "bağlandı" denmez
            DetachUnpublished(disk);
            ServiceLog.Write(WinText.T("Svc.AttachStopped", key));
            return false;
        }
        // Karışık disk: APFS hazır ve yayımlandı; yavaş ya da okunamayan bir HFS+ bölümü onun kullanılmasını, çıkarılmasını geciktirmez
        if (count > 0)
            foreach (var h in survey.Hfs)
            {
                if (!Attached(disk)) return true;
                MountHfs(disk, AddHfsPart(disk, h), published: true, attaching: true);
            }
        // Harfler kilit altında okunur: disk listede, bu arada çıkarılabilir (o zaman özet de yok)
        List<(string Name, string Letter)> mounted;
        lock (_gate)
            mounted = IsAttached(disk)
                ? [.. disk.Volumes.Where(v => v.State == VolumeStatus.Mounted && v.Mount is not null).OrderBy(v => v.ContainerIndex).ThenBy(v => v.Index)
                    .Select(v => (v.Name, v.Mount!.MountPoint))]
                : [];
        // Disk başına tek özet (çok bölümlü/birimli diskte birim başına bildirim yağıyordu); kilitli birim parola penceresiyle sorulur.
        // Hizmet açılışında ya da uyanıştan hemen sonra bulunan diske özet yok (QuietAttachWindow; birim satırları günlükte)
        bool quiet;
        lock (_gate) quiet = Environment.TickCount64 < _quietAttachUntil || HfsChangedRecently(disk);
        if (!quiet && mounted.Count == 1)
            AddNotice("bilgi", WinText.U("Notice.Mounted", mounted[0].Name, mounted[0].Letter));
        else if (!quiet && mounted.Count > 1)
            AddNotice("bilgi", WinText.U("Notice.DiskMounted", disk.Description, string.Join(", ", mounted.Select(v => v.Letter))));
        return true;
    }

    /// <summary>
    /// Yayımlanmamış diskin (bağlanırken hata ya da hizmet durduruluyor) sürücülerini ayırır, kapsayıcılarını ve aygıt olayı
    /// kaydını bırakır; aygıtı çağıran bırakır. Disk listede olmadığı için başka iş parçacığı ona dokunmaz.
    /// </summary>
    private static void DetachUnpublished(TrackedDisk disk)
    {
        foreach (var tv in disk.Volumes)
        {
            try { tv.Mount?.Dispose(); } catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", disk.Key, e.Message)); }
            tv.Mount = null;
        }
        foreach (var c in disk.Containers.Values) c.Dispose();
        disk.Volumes.Clear();
        disk.Containers.Clear();
        disk.RemovalWatch?.Dispose();
        disk.RemovalWatch = null;
        // Yayımlanmamış diskte anahtar yalnız devirden gelir (kilit açma listedeki diske eklenir): yine de sıfırlanır (1.9.5)
        foreach (var k in disk.Keys.Values) k.Dispose();
        disk.Keys.Clear();
    }

    /// <summary>
    /// <paramref name="p"/>. APFS bölümünü diskin salt okunur aygıtından (yeniden) açar ve birimlerini salt okunur bağlar.
    /// Disk yayımlanmış olabileceği için listeler <see cref="_gate"/> altında değiştirilir.
    /// </summary>
    /// <param name="report">Diskin takılması (rapora "mount" olayı); yazma durumu değişirken yeniden bağlamada olay yok.</param>
    /// <param name="notifyFailure">Açma/bağlama hataları bildirilsin mi (arızalı yazma oturumundan sonra hayır: disk çekilmiş
    /// olabilir, tek uyarı <c>Notice.CloseWriteFailed</c>; hata yalnız günlüğe, tarama devralır).</param>
    private void MountContainer(TrackedDisk disk, int p, bool report = false, bool notifyFailure = true)
    {
        var watch = Stopwatch.StartNew();
        long sleeps;
        lock (_gate) sleeps = _resumeChecks;
        try
        {
            DevContainerFail();
            var c = SourceOpener.OpenContainer(disk.Device, p, ownsDevice: false);
            // Açılış uyarıları (eski checkpoint, bozuk blok 0, okunamayan aday…) salt okunur bağlamada da günlüğe (1.9.1;
            // balon yok: "gerektiği kadar"; yazmaya açma zaten reddeder)
            foreach (var w in c.Warnings) ServiceLog.Write(WinText.T("Svc.ContainerWarning", disk.Key, p, w));
            ContainerFacts? facts = null;
            try { facts = Apfs.Diagnostics.ContainerFacts.Of(c); } catch (Exception e) when (e is ApfsException or ObjectDisposedException) { }
            var volumes = new List<TrackedVolume>();
            var seen = new HashSet<ulong>();
            int duplicates = 0;
            IReadOnlyList<VolumeOpenResult> opened = [];
            try
            {
                AdoptHandover(disk, c); // güncellemeden hemen sonra: önceki sürümün kilidini açtığı birim parola sormaz (1.9.5)
                opened = c.OpenVolumes(keys: KeysOf(disk));
                foreach (var r in opened)
                {
                    ulong oid = c.Superblock.FsOids[r.Index];
                    // Aynı birimi (fs_oid) bir kez bağla (1.9.1): bozuk/düşmanca süper blok aynı oid'i 100 kez listeleyebilir; her biri
                    // ayrı harfle bağlanıyor, status yanıtını şişiriyordu. Tam denetim bunu zaten KİRLİ der (yazmaya açılmaz).
                    if (!seen.Add(oid))
                    {
                        duplicates++;
                        r.Volume?.Dispose();
                        continue;
                    }
                    var tv = new TrackedVolume(c, p, r.Index, oid, r.Volume?.Name ?? WinText.U("Volume.DefaultName", r.Index));
                    volumes.Add(tv);
                    if (r.Volume is { } v) TryMount(disk, tv, v, notifyFailure);
                    else if (r.Role is { } role && !ApfsVolume.IsUserVisibleRole(role))
                    {
                        // 1.9.2: kullanıcıya zaten gösterilmeyecek birim (ör. Mac sistem diskinin mühürlü "Macintosh HD"si,
                        // şifreli iç birim) açılamazsa hata değil: açılsaydı da gizlenecekti. Bildirim yok, olay "ok" + gizli sayısı;
                        // neden yalnız günlükte. Yazma kapısının Gate.Sealed reddi ayrı ve değişmez.
                        tv.State = VolumeStatus.Hidden;
                        tv.Message = WinText.U("Volume.InternalRole", ApfsVolume.RoleNameOf(role));
                        ServiceLog.Write($"{disk.Key}: {tv.Name} ({ApfsVolume.RoleNameOf(role)}): {r.Error!.Message}");
                    }
                    else if (r.Error!.Code == ApfsErrorCode.Encrypted) MarkNeedsPassword(disk, tv);
                    else
                    {
                        tv.State = VolumeStatus.Failed;
                        tv.Message = r.Error.Message;
                        tv.FailureCode = r.Error.Code.ToString();
                        tv.FailureDetail = r.Error.DetailKey;
                        string text = WinText.U("Notice.VolumeOpenFailed", disk.Description, r.Index, r.Error.Message);
                        if (notifyFailure) AddNotice("hata", text);
                        else ServiceLog.Write($"{disk.Key}: {text}");
                    }
                }
            }
            catch
            {
                // Birim döngüsünde istisna (1.9.1; ör. WinFsp'nin bağlama hatası, bu arada kapatılan aygıt): o ana dek bağlanan
                // sürücüler sahipsiz kalıyordu (öksüz harf). Ayrılır, kapsayıcı bırakılır; istisna yine yukarı gider.
                foreach (var tv in volumes)
                {
                    try { tv.Mount?.Dispose(); } catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", disk.Key, e.Message)); }
                    tv.Mount = null;
                }
                foreach (var r in opened) r.Volume?.Dispose(); // bağlanmayan/işlenmeyen birimler de (kapsayıcı zaten kapanıyor; iki kez atmak zararsız)
                c.Dispose();
                throw;
            }
            if (duplicates > 0) ServiceLog.Write(WinText.T("Svc.DuplicateVolumeOid", disk.Key, p, duplicates));
            DevPause("APFS_DEV_CONTAINER_DELAY_MS"); // yalnız geliştirme modu: birimler bağlı, bölüm henüz listede değil
            bool kept;
            lock (_gate)
            {
                // Disk henüz yayımlanmadıysa (AttachDisk) ya da hâlâ bizdeyse eklenir; bu arada bırakıldıysa geri alınır (1.9.9: bırakılan
                // diskin anahtarı listede yoktur, "daha yayımlanmadı" sanılmasın; öksüz sürücü kalırdı)
                kept = !disk.Released.IsCancellationRequested && (!_disks.TryGetValue(disk.Key, out var current) || ReferenceEquals(current, disk));
                if (kept)
                {
                    disk.OpenRetries.Remove(p);
                    // Uykudan önce okunan hâl olabilir: yeni borç (yeni numara: bu bölümü görmeden süren karşılaştırma onu kapatmasın)
                    if (_resumeChecks != sleeps) disk.ResumeCheck = ++_resumeChecks;
                    disk.Containers[p] = c;
                    disk.Volumes.AddRange(volumes);
                    if (facts is not null) disk.ContainerFacts[p] = facts;
                }
            }
            int failed = volumes.Count(v => v.State == VolumeStatus.Failed);
            if (kept && failed == 0) ProblemSolved(disk, p, "mount");
            if (report)
            {
                var firstFailed = volumes.FirstOrDefault(v => v.State == VolumeStatus.Failed);
                Func<System.Text.Json.Nodes.JsonObject> build = () =>
                {
                    // Çipli şifreli birim (1.9.4) "kilitli" sayılır (şema değişmez); hata yoksa nedeni detail'de
                    bool chip = volumes.Any(v => v.State == VolumeStatus.HardwareEncrypted);
                    return Event("mount", failed > 0 ? "fail" : "ok", disk, p, facts)
                        .WithVolumeCounts(volumes.Count(v => v.State == VolumeStatus.Mounted),
                            volumes.Count(v => v.State is VolumeStatus.NeedsPassword or VolumeStatus.HardwareEncrypted),
                            volumes.Count(v => v.State == VolumeStatus.Hidden), failed)
                        .WithCode(firstFailed?.FailureCode)
                        .WithDetail(firstFailed?.FailureDetail ?? (chip ? "Crypto.HardwareEncrypted" : null))
                        .WithDuration(watch.Elapsed);
                };
                if (firstFailed is null) _reports?.Record(build);
                else Problem(disk, p, WinText.U("Notice.MountFailed", firstFailed.Name, firstFailed.Message ?? ""), build);
            }
            if (kept) return;
            foreach (var tv in volumes) { try { tv.Mount?.Dispose(); } catch { } }
            c.Dispose();
        }
        catch (ApfsException e)
        {
            // Okuma hatası geçici olabilir (uyanan ya da yeni takılan disk): taramalar yeniden dener (1.9.9). Bozuk ya da desteklenmeyen
            // kapsayıcı yeniden denenmez
            if (e.Code == ApfsErrorCode.IoError) ScheduleReopen(disk, p);
            else lock (_gate) disk.OpenRetries.Remove(p);
            string text = WinText.U("Notice.ContainerOpenFailed", disk.Description, e.Message);
            if (notifyFailure) AddNotice("hata", text);
            else ServiceLog.Write($"{disk.Key}: {text}");
            if (report) Problem(disk, p, text, () => Event("mount", "fail", disk, p, null).WithCode(e.Code.ToString()).WithDetail(e.DetailKey)
                .WithDuration(watch.Elapsed));
        }
        catch (ObjectDisposedException) { } // disk bu arada bırakıldı (çıkarıldı)
    }

    private void ScheduleReopen(TrackedDisk disk, int p)
    {
        OpenRetry? retry;
        lock (_gate) if (!disk.OpenRetries.TryGetValue(p, out retry)) disk.OpenRetries[p] = retry = new OpenRetry();
        long next = RetryAt(disk, ref retry.Failures);
        lock (_gate) retry.NextTry = next;
    }

    /// <summary>
    /// Okuma hatasıyla açılamamış APFS bölümlerini yeniden dener (1.9.9; kimliği doğrulanan diskte, tarama iş parçacığında, <see cref="TrackedDisk.IdentityLock"/>
    /// dışında). Önceden sağlam disk, bir kez açılamadıysa takılı kaldıkça arızalı görünüyordu ("Yeniden tara" da çözmüyordu). Hata bir kez
    /// bildirilmişti: sonrakiler yalnız günlüğe. Bu diskten kurtarma sürerken denenmez (arızalı diski onunla paylaşmasın).
    /// </summary>
    private void ReopenContainers(TrackedDisk disk)
    {
        for (int p = 0; p < disk.ApfsCount; p++)
        {
            lock (_gate)
            {
                if (!IsAttached(disk) || IsRecovering(disk.Key)) return;
                if (!disk.OpenRetries.TryGetValue(p, out var retry) || Environment.TickCount64 < retry.NextTry) continue;
                if (disk.Containers.ContainsKey(p) || disk.Writes.ContainsKey(p) || !disk.Switching.Add(p)) continue; // süren geçiş kendisi bağlar
                disk.Reopening.Add(p);
            }
            try { MountContainer(disk, p, notifyFailure: false); }
            catch (Exception e)
            {
                // Beklenmeyen istisna (ör. WinFsp bağlaması) öbür disklerin denetimini kesmesin; bağlananlar MountContainer'da ayrıldı
                ServiceLog.Write(WinText.T("Svc.DiskCheckFailed", disk.Key, e.Message));
                ScheduleReopen(disk, p);
            }
            finally
            {
                lock (_gate)
                {
                    disk.Switching.Remove(p);
                    disk.Reopening.Remove(p);
                }
            }
        }
    }

    /// <summary><paramref name="p"/>. bölümün salt okunur birimlerini ayırır ve kapsayıcısını bırakır (yazma durumu değişirken).</summary>
    private void UnmountContainer(TrackedDisk disk, int p)
    {
        List<TrackedVolume> volumes;
        ApfsContainer? c;
        lock (_gate)
        {
            volumes = disk.Volumes.Where(v => v.ContainerIndex == p).ToList();
            disk.Volumes.RemoveAll(v => v.ContainerIndex == p);
            disk.Containers.Remove(p, out c);
            disk.NoteActivity(); // kaldırılan sürücülerin geçmişi gider; yeniden bağlama kullanım sayılır
        }
        foreach (var tv in volumes)
        {
            try { tv.Mount?.Dispose(); } catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", disk.Key, e.Message)); }
        }
        c?.Dispose();
    }

    private List<VolumeKey> KeysOf(TrackedDisk disk)
    {
        lock (_gate) return [.. disk.Keys.Values];
    }

    private void MarkNeedsPassword(TrackedDisk disk, TrackedVolume tv)
    {
        MarkLocked(tv);
        if (tv.State == VolumeStatus.HardwareEncrypted)
        {
            // Bildirim yok, parola penceresi açılmaz: satır nedeni söyler
            ServiceLog.Write(WinText.T("Svc.HardwareEncrypted", disk.Key, tv.Name));
            return;
        }
        tv.Message = null;
        // Bildirim yok: tepsi parola penceresini kendiliğinden açar
        ServiceLog.Write(WinText.T("Svc.WaitingForPassword", disk.Key, tv.Name));
    }

    /// <summary>
    /// Birimi kilitli (parola bekliyor) işaretler: ad, ipucu ve UUID kilit bilgisinden (tek okuma). İki yol da bunu kullanır: takışta
    /// <see cref="MarkNeedsPassword"/> ve yazma oturumundaki kilitli komşu. Mac'in çipiyle şifrelenmiş birim (1.9.4) parola
    /// beklemez: <see cref="VolumeStatus.HardwareEncrypted"/> + kullanıcı metni (tepsi parola penceresini yalnız NeedsPassword'e açar).
    /// </summary>
    private static void MarkLocked(TrackedVolume tv)
    {
        var info = ProbeLockInfo(tv);
        tv.Name = info?.Name ?? tv.Name;
        tv.Hint = info?.Hint;
        tv.Uuid = info?.Uuid;
        Guid? uuid = info?.Uuid;
        if (uuid is null)
            try { uuid = tv.Container!.VolumeUuid(tv.Oid); } catch (ApfsException) { }
        if (uuid is { } u && VolumeKeys.IsHardwareEncrypted(tv.Container!, u))
        {
            tv.State = VolumeStatus.HardwareEncrypted;
            tv.Message = WinText.U("Volume.HardwareEncrypted");
            return;
        }
        tv.State = VolumeStatus.NeedsPassword;
    }

    /// <summary>Şifreli birimin adını ve ipucunu parola olmadan öğrenir (sağlayıcı null döndürür, bilgiyi yakalarız).</summary>
    private static VolumeLockInfo? ProbeLockInfo(TrackedVolume tv)
    {
        VolumeLockInfo? seen = null;
        try { ApfsVolume.Open(tv.Container!, tv.Oid, info => { seen = info; return null; }).Dispose(); }
        catch (ApfsException) { }
        return seen;
    }

    /// <summary>
    /// Birimi salt okunur bağlar. "Bağlandı" bildirimi burada YOK: takınca disk başına tek özet (<see cref="AttachDisk"/>);
    /// yazma durumu değişirken yeniden bağlamanın ve kilit açmanın sonucu isteğin yanıtıyla döner.
    /// </summary>
    /// <param name="notifyFailure">Bağlama hatası bildirilsin mi (kilit açmada hayır: hata parola penceresinde gösterilir).</param>
    private void TryMount(TrackedDisk disk, TrackedVolume tv, IFileVolume v, bool notifyFailure = true)
    {
        bool mounted = false;
        try { mounted = TryMountCore(disk, tv, v, notifyFailure); }
        finally { if (!mounted) v.Dispose(); } // birim bağlanmadıysa (gizli, hata) burada atılır; bağlandıysa sürücünün (1.9.1)
    }

    private bool TryMountCore(TrackedDisk disk, TrackedVolume tv, IFileVolume v, bool notifyFailure)
    {
        tv.Name = v.Name;
        if (v is ApfsVolume { IsUserVisible: false } inner)
        {
            tv.State = VolumeStatus.Hidden;
            tv.Message = WinText.U("Volume.InternalRole", inner.RoleName);
            return false;
        }
        // Yalnız geliştirme modu (testler): n. bağlama ApfsException dışı istisna verir (bağlama döngülerinin hata yolu, bir kez; eksi değer: her bağlama)
        if (_imageSources is not null && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_MOUNT_THROW_AT"), out int throwAt)
            && (Interlocked.Increment(ref _devMountCalls) == throwAt || throwAt < 0))
        {
            ServiceLog.Write("APFS_DEV_MOUNT_THROW_AT");
            throw new InvalidOperationException("APFS_DEV_MOUNT_THROW_AT");
        }
        try
        {
            string volumeKey = $"{disk.Key}#{tv.ContainerIndex}#{tv.Index}";
            var m = ApfsMount.Mount(v, null, msg => OnFileError(disk, v.Name, volumeKey, msg),
                onLog: msg => ServiceLog.Write($"{disk.Description} \"{v.Name}\": {msg}"));
            tv.Mount = m;
            tv.State = VolumeStatus.Mounted;
            tv.Message = null;
            ServiceLog.Write(WinText.T("Svc.Mounted", disk.Key, v.Name, m.MountPoint));
            return true;
        }
        catch (ApfsException e)
        {
            tv.State = VolumeStatus.Failed;
            tv.Message = e.Message;
            tv.FailureCode = e.Code.ToString();
            tv.FailureDetail = e.DetailKey;
            if (notifyFailure) AddNotice("hata", WinText.U("Notice.MountFailed", v.Name, e.Message));
            else ServiceLog.Write($"{disk.Key}: {WinText.U("Notice.MountFailed", v.Name, e.Message)}");
            return false;
        }
    }
}
