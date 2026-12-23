using Apfs.Crypto;
using Apfs.IO;
using Apfs.Partitions;
using Apfs.Recovery;
using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Bozuk diskten kurtarma (1.9.8) ----------------

    /// <summary>Son kurtarma (<see cref="_gate"/> altında); bitince de durur: tepsi neden bittiğini sorabilsin.</summary>
    private RecoveryJob? _recovery;

    /// <summary>Tepsi bu kadar sormazsa kurtarma biter (tepsi kapandı, öldürüldü).</summary>
    private static readonly TimeSpan RecoveryAskLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RecoveryStopWait = TimeSpan.FromSeconds(10);

    private TimeSpan AskLimit => _imageSources is not null && int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_RECOVERY_IDLE_MS"), out int ms) && ms > 0
        ? TimeSpan.FromMilliseconds(ms) : RecoveryAskLimit;

    /// <summary>Bu diskten kurtarma sürüyor mu (<see cref="_gate"/> altında).</summary>
    private bool IsRecovering(string diskKey) => _recovery is { Running: true } r && string.Equals(r.Disk, diskKey, StringComparison.OrdinalIgnoreCase);

    private RecoveryJob? RecoveryOf(string? id)
    {
        lock (_gate) return _recovery is { } r && r.Id == id ? r : null;
    }

    /// <summary>
    /// Kurtarılabilecek diskler: listedekiler ve içinde Mac bölümü bulunamayan ÇIKARILABİLİR diskler (bölüm tablosu bozulmuş olabilir). 🔴 Tanınmayan iç disk
    /// hiç gösterilmez ve <see cref="RecoverStart"/>'ta da reddedilir.
    /// </summary>
    public RecoveryListResponse RecoverList()
    {
        List<RecoverableDisk> list;
        HashSet<string> known;
        lock (_gate)
        {
            list = [.. _disks.Values.Select(d => new RecoverableDisk(d.Key, d.Key, PipeProtocol.ClampDiskDescription(d.Description), true, d.Writes.Count > 0 || d.Switching.Count > 0))];
            known = new HashSet<string>(_disks.Keys.Concat(_released), StringComparer.OrdinalIgnoreCase);
        }
        foreach (var (key, open) in EnumerateSources())
        {
            if (known.Contains(key)) continue;
            try
            {
                using var device = open();
                if (device is not { Length: > 0 } || !IsRemovable(key)) continue;
                list.Add(new RecoverableDisk(key, key, PipeProtocol.ClampDiskDescription(DescribeDisk(key, device.Length, ModelOf(device))), false, false));
            }
            catch (ApfsException) { } // yok, erişilemiyor ya da yanıt vermiyor: kurtarma da okuyamazdı
        }
        return new RecoveryListResponse(list);
    }

    private bool IsRemovable(string key) => _imageSources is not null
        ? _imageSources.Contains(key, StringComparer.OrdinalIgnoreCase) && Environment.GetEnvironmentVariable("APFS_DEV_INTERNAL_DISKS") != "1"
        : SourceOpener.ParsePhysicalDrive(key) is { } n && _ejector.Find(n) is { Removable: true };

    /// <param name="container">Yalnız bu bölüm (<see cref="VolumeStatus.Container"/>); -1: diskin hepsi.</param>
    /// <param name="deep">Diskin tamamı da okunsun; süren oturumda (<paramref name="id"/>) sonradan istenebilir.</param>
    public RecoveryStatus RecoverStart(string? diskKey, int container, bool deep, string? id)
    {
        if (id is not null)
        {
            if (RecoveryOf(id) is not { Running: true } running) return Refused(WinText.U("Recovery.EndedService"));
            if (deep) running.Scan();
            return running.Status();
        }
        if (diskKey is null) return Refused(WinText.U("Disk.Gone"));
        bool tracked;
        lock (_gate) tracked = _disks.ContainsKey(diskKey);
        if (!tracked && !IsRemovable(diskKey)) return Refused(WinText.U("Disk.Gone"));
        RecoveryJob job;
        lock (_gate)
        {
            if (_disposed) return Refused(WinText.U("Recovery.EndedService"));
            if (_recovery is { Running: true }) return Refused(WinText.U("Recovery.AlreadyRunning"));
            var disk = _disks.GetValueOrDefault(diskKey);
            if (disk is not null && (disk.Writes.Count > 0 || disk.Switching.Count > 0)) return Refused(WinText.U("Recovery.ReadOnlyFirst"));
            _recovery = job = new RecoveryJob(diskKey, () => OpenForRecovery(diskKey), container < 0 || disk is null ? null : PartitionPicker(disk, container),
                uuid => KeyCopy(diskKey, uuid), AskLimit);
        }
        ServiceLog.Write(WinText.T("Svc.RecoveryStarted", diskKey));
        job.Start();
        if (deep) job.Scan();
        return job.Status();

        static RecoveryStatus Refused(string why) => new(null, RecoveryStatus.Ended, Message: why);
    }

    /// <summary>Listedeki bölümün kurtarma kaynağı: APFS bölümleri tablodaki sırayla, HFS+ bölümü yeriyle.</summary>
    private static Func<IReadOnlyList<RecoverySource>, RecoverySource?> PartitionPicker(TrackedDisk disk, int container)
    {
        if (disk.Hfs.Find(h => h.Container == container) is { } hfs) return found => found.FirstOrDefault(s => s.Offset == hfs.Partition.Offset);
        return found => found.Where(s => s is { Format: RecoveryFormat.Apfs, FromTable: true }).ElementAtOrDefault(container);
    }

    /// <summary>Diskin kendi salt okunur tutamağı. Yalnız geliştirme modu: <c>APFS_DEV_RECOVERY_BAD</c> = "konum:boy,…" yerleri okuma hatası verir.</summary>
    private IBlockDevice OpenForRecovery(string key)
    {
        if (_imageSources is null) return new RawDiskDevice(RawDiskDevice.DevicePathOf(key));
        var image = new FileImageDevice(key);
        return Environment.GetEnvironmentVariable("APFS_DEV_RECOVERY_BAD") is { Length: > 0 } bad
            ? new DevBadSectorDevice(image, [.. bad.Split(',').Select(b => b.Split(':')).Select(b => (long.Parse(b[0]), long.Parse(b[1])))]) : image;
    }

    private VolumeKey? KeyCopy(string diskKey, Guid uuid)
    {
        lock (_gate) return _disks.GetValueOrDefault(diskKey)?.Keys.GetValueOrDefault(uuid)?.Clone();
    }

    public RecoveryStatus RecoverStatus(string? id) => RecoveryOf(id)?.Status() ?? new RecoveryStatus(null, RecoveryStatus.Ended, Message: WinText.U("Recovery.EndedService"));

    /// <param name="password">null: kullanıcı parolayı vermedi, birim atlanır.</param>
    /// <param name="caller">İsteyen hesabın SID'i: deneme sınırı "Kilidi aç" ile aynı sayaçtan.</param>
    public async Task<UnlockResponse> RecoverUnlockAsync(string? id, int part, int volume, string? password, string caller)
    {
        if (caller == AnonymousCaller) return new UnlockResponse(false, WinText.U("Unlock.Failed"));
        if (RecoveryOf(id) is not { } job) return new UnlockResponse(false, WinText.U("Unlock.NotWaiting"));
        if (password is null) return await job.Unlock(part, volume, null);
        return await LimitAttemptsAsync(job.LockedContainer(part, volume) is { } container ? $"{container:D}|{caller}" : null, job.Disk, () => job.Unlock(part, volume, password));
    }

    public RecoveryFoldersResponse RecoverFolders(string? id, int part, int volume, long since) => RecoveryOf(id)?.Folders(part, volume, since) ?? new RecoveryFoldersResponse([]);

    public UnlockResponse RecoverRetry(string? id) => new(RecoveryOf(id)?.RetrySkipped() == true, "");

    /// <summary>Kurtarmayı bitirir; sürücüleri kalkınca döner.</summary>
    public UnlockResponse RecoverStop(string? id)
    {
        if (RecoveryOf(id) is { } job) EndRecovery(job, RecoveryJob.EndReason.Stopped, wait: true);
        return new UnlockResponse(true, "");
    }

    private static void EndRecovery(RecoveryJob job, RecoveryJob.EndReason reason, bool wait)
    {
        job.Stop(reason);
        if (wait) job.WaitForEnd(RecoveryStopWait);
    }

    /// <summary>Verilen diskten (null: herhangi birinden) süren kurtarmayı bitirir.</summary>
    private void EndRecoveryOf(string? diskKey, RecoveryJob.EndReason reason, bool wait = false)
    {
        RecoveryJob? job;
        lock (_gate) job = _recovery is { Running: true } r && (diskKey is null || IsRecovering(diskKey)) ? r : null;
        if (job is not null) EndRecovery(job, reason, wait);
    }

    /// <summary>Yalnız geliştirme modu ("dev-recovery-pull"): kurtarılan diskin çekilmesi, gerçek aygıt olayının yoluyla.</summary>
    public void DevRecoveryPull()
    {
        if (_imageSources is null) return;
        RecoveryJob? job;
        lock (_gate) job = _recovery;
        job?.OnDevice(DeviceNotifications.NotifyAction.RemoveComplete);
    }
}
