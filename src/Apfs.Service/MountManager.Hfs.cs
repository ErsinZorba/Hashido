using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- HFS+ bölümleri (1.9.7; yalnız okunur) ----------------

    /// <summary>Bölümün kimliği (<see cref="PartitionLocator.HfsFingerprint"/>); başı okunamazsa istisna.</summary>
    private string HfsFingerprintOf(IBlockDevice device, HfsPartition p)
    {
        // Yalnız geliştirme modu (testler): adı verilen dosya durdukça HFS+ bölümlerinin başı okunamaz
        if (_imageSources is not null && Environment.GetEnvironmentVariable("APFS_DEV_HFS_FAIL_FILE") is { Length: > 0 } flag && File.Exists(flag))
            throw new ApfsException(ApfsErrorCode.IoError, "APFS_DEV_HFS_FAIL_FILE");
        return PartitionLocator.HfsFingerprint(device, p);
    }

    /// <summary>
    /// APFS'siz disk takılırken: hiçbir HFS+ bölümünün başı okunamıyorsa hatayı yukarı verir (yeni takılan disk henüz hazır değil:
    /// <see cref="OnDiskUnreadable"/> sessizce yeniden dener). Biri okunuyorsa disk bağlanır, okunamayan bölüm kendi satırında hata verir.
    /// </summary>
    private void RequireReadableHfs(IBlockDevice device, IReadOnlyList<HfsPartition> partitions)
    {
        Exception? first = null;
        foreach (var p in partitions)
        {
            try
            {
                HfsFingerprintOf(device, p);
                return;
            }
            catch (Exception e) when (e is ApfsException or IOException) { first ??= e; }
        }
        if (first is not null) ExceptionDispatchInfo.Throw(first);
    }

    private HfsPart AddHfsPart(TrackedDisk disk, HfsPartition partition)
    {
        lock (_gate)
        {
            var part = new HfsPart(partition, disk.NextHfsContainer++);
            disk.Hfs.Add(part);
            return part;
        }
    }

    /// <summary>
    /// HFS+ bölümünü açıp salt okunur bağlar ve satırını listeye koyar (varsa eskisinin yerine). Hiçbir hata yukarı çıkmaz: bölüm açılamazsa
    /// satırı "hata" olur ve kullanıcıya BİR kez bildirilir; diskin öbür bölümleri (APFS ve süren yazma oturumu) etkilenmez. Yalnız tarama
    /// çağırır (<see cref="_scanLock"/>).
    /// </summary>
    /// <param name="published">Disk listede: bu arada bırakıldıysa (çıkarma) bağlanan sürücü burada ayrılır.</param>
    /// <param name="attaching">Disk yeni takıldı: rapora "mount" olayı (yeniden denemede yok).</param>
    private void MountHfs(TrackedDisk disk, HfsPart part, bool published, bool attaching = false)
    {
        var watch = Stopwatch.StartNew();
        int number = part.Partition.Index;
        var tv = new TrackedVolume(null, part.Container, 0, 0, part.Partition.Description) { Format = VolumeStatus.HfsPlus };
        HfsVolume? opened = null;
        part.Fingerprint = null;
        part.Strikes.Reset();
        DevPause("APFS_DEV_HFS_DELAY_MS"); // yalnız geliştirme modu: yavaş HFS+ bölümü
        try
        {
            part.Fingerprint = HfsFingerprintOf(disk.Device, part.Partition);
            var v = opened = SourceOpener.OpenHfs(disk.Device, part.Partition, ownsDevice: false);
            foreach (var w in v.Warnings) ServiceLog.Write(WinText.T("Svc.HfsWarning", disk.Key, number, w));
            opened = null; // birim TryMount'un (bağlarsa sürücünün, bağlamazsa atar)
            TryMount(disk, tv, v, notifyFailure: !part.Notified);
            if (tv.State == VolumeStatus.Failed) part.Notified = true;
        }
        catch (Exception) when (published && !Attached(disk)) { return; } // disk bu arada çıkarıldı: kapanan aygıtın hatası bölümün sorunu değil
        catch (Exception e)
        {
            if (e is IOException or ApfsException { Code: ApfsErrorCode.IoError })
            {
                part.Fingerprint = null; // geçici olabilir (uyanan disk): yeniden denenir
                Postpone(part);
            }
            // Beklenmeyen istisna da burada kalır: güvenilmeyen bir HFS+ birimi, aynı diskteki APFS'i bağlatmadan bırakmasın
            tv.State = VolumeStatus.Failed;
            tv.Message = e.Message;
            (tv.FailureCode, tv.FailureDetail) = ReportEvents.Failure(e);
            string text = WinText.U("Notice.VolumeOpenFailed", disk.Description, number, e.Message);
            if (part.Notified) ServiceLog.Write($"{disk.Key}: {text}");
            else AddNotice("hata", text);
            part.Notified = true;
        }
        finally { opened?.Dispose(); }
        bool kept;
        lock (_gate)
        {
            kept = !published || IsAttached(disk);
            if (kept)
            {
                disk.Volumes.RemoveAll(v => v.ContainerIndex == part.Container);
                disk.Volumes.Add(tv);
            }
        }
        if (!kept)
        {
            Unmount(disk, tv);
            return;
        }
        bool ok = tv.State == VolumeStatus.Mounted;
        if (ok) part.Failures = 0;
        if (ok) ProblemSolved(disk, part.Container, "mount");
        // Kapsayıcı alanları yok; hata ayrıntısı "Hfs.*" anahtarı
        if (attaching && !HfsChangedRecently(disk))
        {
            Func<System.Text.Json.Nodes.JsonObject> build = () => Event("mount", ok ? "ok" : "fail", disk, null).WithVolumeCounts(ok ? 1 : 0, 0, 0, ok ? 0 : 1)
                .WithCode(tv.FailureCode).WithDetail(tv.FailureDetail).WithDuration(watch.Elapsed);
            if (ok) _reports?.Record(build);
            else Problem(disk, part.Container, WinText.U("Notice.MountFailed", tv.Name, tv.Message ?? ""), build);
        }
    }

    /// <summary>Sıradaki denemeyi erteler: ilk hatadan sonra sonraki tarama, sonra 1, 2, 4 … en çok 16 dakika.</summary>
    private static void Postpone(HfsPart part)
    {
        part.Failures++;
        part.NextTry = part.Failures < 2 ? 0 : Environment.TickCount64 + 60_000L * (1 << Math.Min(part.Failures - 2, 4));
    }

    /// <summary>Yalnız HFS+ taşıyan disk → içeriğinin değiştiği son an (<see cref="_gate"/> altında).</summary>
    private readonly Dictionary<string, long> _hfsChanged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Yalnız HFS+ taşıyan diskin içeriği son 10 dakikada değişmiş miydi. Aynı birime yazan başka bir HFS+ sürücüsü başlığı sürekli değiştirebilir:
    /// disk her seferinde yenilenir (bayat okunmasın) ama bildirimi ve rapor olayı yinelenmez.
    /// </summary>
    private bool HfsChangedRecently(TrackedDisk disk, bool mark = false)
    {
        if (disk.ApfsCount > 0) return false;
        lock (_gate)
        {
            long now = Environment.TickCount64;
            bool recent = _hfsChanged.TryGetValue(disk.Key, out long at) && now - at < (long)FileErrorNoticeWindow.TotalMilliseconds;
            if (mark) _hfsChanged[disk.Key] = now;
            return recent;
        }
    }

    private bool Attached(TrackedDisk disk)
    {
        lock (_gate) return IsAttached(disk);
    }

    private void Unmount(TrackedDisk disk, TrackedVolume tv)
    {
        Apfs.Mount.ApfsMount? mount;
        lock (_gate) (mount, tv.Mount) = (tv.Mount, null);
        try { mount?.Dispose(); } catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", disk.Key, e.Message)); }
    }

    /// <summary>Doubtful: bağlı bölümün başı ilk kez okunamadı (<see cref="ReadStrikes"/>); sürücüsü kalır, sonraki denetim karar verir.</summary>
    private enum HfsState { Intact, Waiting, Doubtful, Unreadable, Changed, Gone }

    /// <summary>
    /// Takılı diskin HFS+ bölümlerini diskten bağımsız denetler (1.9.7; <see cref="CheckForRemovedDisks"/>'in parçası). Yalnız HFS+ taşıyan
    /// diskte hepsi gittiyse kural APFS diskininkiyle aynı: okunamıyorsa "çıkarıldı", değiştiyse "içeriği değişti". Öbür durumda yalnız sorunlu
    /// bölümün sürücüsü kalkar ve sonraki taramada (başı okunabiliyorsa) yeniden denenir: APFS bölümünün yazma oturumu hiç etkilenmez.
    /// </summary>
    private void CheckHfsParts(TrackedDisk disk)
    {
        List<HfsPart> parts;
        lock (_gate)
        {
            if (!IsAttached(disk) || disk.NextHfsContainer == disk.ApfsCount) return; // bu diskte HFS+ bölümü hiç olmadı
            parts = [.. disk.Hfs];
        }
        try
        {
            var states = new Dictionary<HfsPart, HfsState>();
            foreach (var part in parts)
            {
                if (part.Fingerprint is null && Environment.TickCount64 < part.NextTry)
                {
                    states[part] = HfsState.Waiting; // ertelendi: okumayı bile denemez (diskin gittiğini göstermez)
                    continue;
                }
                try
                {
                    string now = HfsFingerprintOf(disk.Device, part.Partition);
                    part.Strikes.Reset();
                    states[part] = part.Fingerprint is null || part.Fingerprint == now ? HfsState.Intact : HfsState.Changed;
                }
                catch (Exception e) when (e is ApfsException or IOException)
                {
                    bool timedOut = TimedOut(e);
                    if (part.Fingerprint is not null && !part.Strikes.Add(timedOut))
                    {
                        states[part] = HfsState.Doubtful;
                        if (!timedOut) ScanRequested?.Invoke();
                        continue;
                    }
                    states[part] = HfsState.Unreadable;
                    if (part.Fingerprint is null) Postpone(part);
                }
            }
            // Bölüm tablosu: silinen ya da taşınan bölüm başı değişmeden de gider; yenisi eklenir. Tablo okunamıyorsa bu turda bakılmaz
            IReadOnlyList<HfsPartition>? table = null;
            try { table = PartitionLocator.Survey(disk.Device).Hfs; }
            catch (ApfsException e) when (e.Code is not (ApfsErrorCode.IoError or ApfsErrorCode.NotFound)) { table = []; } // tablo bozulmuş
            catch (Exception e) when (e is ApfsException or IOException) { }
            if (table is not null)
                foreach (var part in parts.Where(p => states[p] is HfsState.Intact or HfsState.Changed))
                {
                    bool missing = !table.Any(t => Same(t, part.Partition));
                    if (missing && part.MissingOnce) states[part] = HfsState.Gone;
                    part.MissingOnce = missing;
                }
            if (!Attached(disk)) return; // okurken bırakıldı: okuma hatası bölüm hakkında bir şey söylemez

            if (disk.ApfsCount == 0 && states.Values.All(s => s is not (HfsState.Intact or HfsState.Waiting or HfsState.Doubtful)))
            {
                bool changed = states.Values.Any(s => s != HfsState.Unreadable);
                ReleaseDisk(disk.Key, changed ? ChangedReason : WinText.U("Release.Removed"), rememberReleased: false, expected: disk, contentChanged: changed);
                return;
            }
            foreach (var (part, state) in states)
            {
                if (state is HfsState.Changed or HfsState.Gone) DropHfs(disk, part, forget: state == HfsState.Gone);
                else if (state == HfsState.Unreadable && part.Fingerprint is not null)
                {
                    ServiceLog.Write(WinText.T("Svc.HfsPartitionUnreadable", disk.Key, part.Partition.Index));
                    TakeRows(disk, part);
                    MountHfs(disk, part, published: true); // satır "hata" olur; okunabilince aşağıdaki dal yeniden bağlar
                }
                else if (state == HfsState.Intact && part.Fingerprint is null) MountHfs(disk, part, published: true);
            }
            foreach (var p in table ?? [])
                if (!parts.Exists(x => Same(p, x.Partition))) MountHfs(disk, AddHfsPart(disk, p), published: true);
        }
        catch (Exception e)
        {
            // Bu arada kapatılan aygıt ya da beklenmeyen hata: öbür disklerin denetimi sürsün
            ServiceLog.Write(WinText.T("Svc.DiskCheckFailed", disk.Key, e.Message));
        }

        static bool Same(HfsPartition a, HfsPartition b) => a.Offset == b.Offset && a.Length == b.Length;
    }

    /// <summary>İçeriği değişen (ya da tablodan silinen) HFS+ bölümünün sürücüsünü kaldırır; bölüm başına bir bildirim.</summary>
    /// <param name="forget">Bölüm artık tabloda yok: listeden de çıkar.</param>
    private void DropHfs(TrackedDisk disk, HfsPart part, bool forget)
    {
        ServiceLog.Write(WinText.T("Svc.HfsPartitionChanged", disk.Key, part.Partition.Index));
        if (forget) lock (_gate) disk.Hfs.Remove(part);
        part.Fingerprint = null;
        Postpone(part);
        bool first = !part.Notified;
        foreach (var tv in TakeRows(disk, part))
        {
            if (tv.State != VolumeStatus.Mounted) continue;
            if (first) AddNotice("bilgi", RemovalSentence(disk, [tv.Name], ChangedReason));
            part.Notified = true;
        }
        if (first && part.Notified) _reports?.Record(() => Event("disk-changed", "ok", disk, null));
    }

    /// <summary>Bölümün satırlarını listeden çıkarır ve sürücülerini ayırır.</summary>
    private List<TrackedVolume> TakeRows(TrackedDisk disk, HfsPart part)
    {
        List<TrackedVolume> rows;
        lock (_gate)
        {
            rows = [.. disk.Volumes.Where(v => v.ContainerIndex == part.Container)];
            disk.Volumes.RemoveAll(v => v.ContainerIndex == part.Container);
        }
        foreach (var tv in rows) Unmount(disk, tv);
        return rows;
    }
}
