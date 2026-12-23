using System.Collections.Concurrent;
using Apfs.Crypto;
using Apfs.IO;
using Apfs.Mount;
using Apfs.Recovery;
using Apfs.Volume;
using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

/// <summary>
/// Bozuk bir diskten süren kurtarma (1.9.8): diski kendi salt okunur tutamağıyla, kendi iş parçacığında okur, bulduğu her birimi geçici bir salt
/// okunur sürücü yapar; kopyalamayı tepsi kullanıcının hesabıyla yapar. Disk taramasının ve bağlı disklerin kilitlerini hiç almaz. Tepsi bir süre
/// sormazsa, disk giderse, bilgisayar uyursa ya da <see cref="Stop"/> ile biter: sürücüler kalkar, tutamak kapanır.
/// <see cref="RecoverySession"/> yalnız bu iş parçacığında kullanılır; istekler sıraya girer.
/// </summary>
internal sealed class RecoveryJob
{
    public enum EndReason { None, Stopped, NotAsked, Sleep, DiskGone, Changed, ServiceStopped, Failed }

    /// <summary>Taramanın süresini kestirmek için en çok bu kadar okunur.</summary>
    private const long SpeedSampleBytes = 64 << 20;
    private const int SpeedSampleMs = 2000;

    private readonly Func<IBlockDevice> _open;
    private readonly Func<IReadOnlyList<RecoverySource>, RecoverySource?>? _only;
    private readonly Func<Guid, VolumeKey?> _keyOf;
    private readonly TimeSpan _askLimit;
    private readonly CancellationTokenSource _cancel = new();
    private readonly BlockingCollection<(Action Run, Action Abandon)> _work = [];
    private readonly ManualResetEventSlim _finished = new();
    private readonly List<Part> _parts = [];
    private readonly List<ApfsMount> _mounts = [];
    private readonly Timer _watchdog;
    private IDisposable? _busy;

    // Kilit altında: durum yanıtı başka iş parçacıklarından okunur
    private readonly Lock _lock = new();
    private IBlockDevice? _raw;
    private string _phase = RecoveryStatus.Searching;
    private long _done, _total, _asked = Environment.TickCount64;
    private long? _scanSeconds;
    private bool _canScan;
    private List<RecoveryVolumeStatus> _rows = [];
    private Dictionary<(int, int), IReadOnlyList<string>> _folders = [];
    private Dictionary<(int, int), RecoveredVolume> _live = []; // sürücüsü olan birimler
    private EndReason _reason;
    private string? _error;

    // Yalnız kendi iş parçacığı
    private TolerantDevice _device = null!;
    private bool _deep, _wholeDiskSearched;
    private int _scans;

    private sealed class Part(RecoverySession session, RecoverySource source)
    {
        public RecoverySession Session { get; } = session;
        public RecoverySource Source { get; } = source;
        /// <summary>Okunmayacak birimler (kullanıcı parolasını vermedi, desteklenmiyor) ve nedeni.</summary>
        public Dictionary<int, string?> Refused { get; } = [];
        public Dictionary<int, (string Drive, RecoveredVolume Volume)> Mounted { get; } = [];
    }

    /// <param name="open">Diskin kendi salt okunur tutamağı; kapatması işin.</param>
    /// <param name="only">Yalnız bu bölüm; null: hepsi.</param>
    /// <param name="keyOf">Diskin kilidi açılmış biriminin anahtarı (kopyası); yoksa null.</param>
    public RecoveryJob(string disk, Func<IBlockDevice> open, Func<IReadOnlyList<RecoverySource>, RecoverySource?>? only, Func<Guid, VolumeKey?> keyOf, TimeSpan askLimit)
    {
        (Disk, _open, _only, _keyOf, _askLimit) = (disk, open, only, keyOf, askLimit);
        _watchdog = new Timer(_ => { if (Environment.TickCount64 - Interlocked.Read(ref _asked) > (long)_askLimit.TotalMilliseconds) Stop(EndReason.NotAsked); });
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Disk { get; }
    /// <summary>Sürüyor: tutamak açık ya da sürücüleri bağlı.</summary>
    public bool Running => !_finished.IsSet;

    /// <summary>
    /// Başlatır. 🔴 İsteğin dili ve biçimi BİLEREK taşınır (arka plan işlerinin tersine): "Eski kayıtlar" gibi klasör adları kullanıcının hedefine
    /// onun dilinde gider.
    /// </summary>
    public void Start()
    {
        _busy = BusyMarker.Hold(); // başka oturumun tepsisi de görsün: güncelleme süren kurtarmayı kesmesin (1.9.9)
        var period = TimeSpan.FromMilliseconds(Math.Max(100, _askLimit.TotalMilliseconds / 12));
        _watchdog.Change(period, period);
        new Thread(Run) { IsBackground = true, Name = "Recovery" }.Start();
    }

    // ---------------- Kanaldan ----------------

    public RecoveryStatus Status()
    {
        Interlocked.Exchange(ref _asked, Environment.TickCount64);
        // Klasör kaydı kopya sürerken de okunamaz olabilir: birimin kendisine sorulur
        RecoveryVolumeStatus Now(RecoveryVolumeStatus r) => !r.RecordsLost && _live.GetValueOrDefault((r.Container, r.Index)) is { RecordsLost: true } ? r with { RecordsLost = true } : r;
        lock (_lock)
            return new RecoveryStatus(Id, _phase, _done, _total, _rows.ConvertAll(Now), _canScan, _scanSeconds, _phase == RecoveryStatus.Ended ? ReasonText() : null);
    }

    /// <summary>Bitme nedeni soranın dilinde (uyku ya da aygıt olayı onu başka bir dilde bitirmiş olabilir).</summary>
    private string? ReasonText() => _reason switch
    {
        EndReason.NotAsked or EndReason.ServiceStopped => WinText.U("Recovery.EndedService"),
        EndReason.Sleep => WinText.U("Recovery.EndedSleep"),
        EndReason.DiskGone => WinText.U("Recovery.EndedDiskGone"),
        EndReason.Changed => WinText.U("Recovery.EndedChanged"),
        EndReason.Failed => _error,
        _ => null,
    };

    /// <summary>Diskin tamamını tarar (sürücüler o sırada kalkar).</summary>
    public void Scan()
    {
        Set(RecoveryStatus.Scanning); // sıraya girmeden: soran, hâlâ "hazır" sanmasın
        Enqueue(() =>
        {
            _deep = true;
            Unmount();
            if (_parts.Count == 0) Search();
            Advance();
        }, () => { });
    }

    /// <summary>Birimin kilidini açar; parola null ise birim atlanır.</summary>
    public Task<UnlockResponse> Unlock(int part, int volume, string? password)
    {
        var answer = new TaskCompletionSource<UnlockResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            if (part < 0 || part >= _parts.Count || _parts[part] is not { } p || p.Session.Volumes.FirstOrDefault(v => v.Index == volume) is not { Locked: true })
            {
                answer.SetResult(new UnlockResponse(false, WinText.U("Unlock.NotWaiting")));
                return;
            }
            if (password is null) p.Refused[volume] = null;
            else
                try { p.Session.Unlock(volume, password); }
                catch (ApfsException e)
                {
                    answer.SetResult(new UnlockResponse(false, e.Message, Code: e.Code.ToString()));
                    return;
                }
            Set(RecoveryStatus.Reading); // yanıttan önce: soran aynı birimi hâlâ kilitli görmesin
            answer.SetResult(new UnlockResponse(true, ""));
            Advance();
        }, () => answer.TrySetResult(new UnlockResponse(false, WinText.U("Unlock.NotWaiting"))));
        return answer.Task;
    }

    /// <summary>Parola denemesinin sayacı: denenen kapsayıcının kimliği; böyle kilitli bir birim yoksa null.</summary>
    public Guid? LockedContainer(int part, int volume)
    {
        lock (_lock) return _rows.Exists(r => r.Container == part && r.Index == volume && r.State == RecoveryVolumeStatus.Locked) ? _containerIds.GetValueOrDefault(part) : null;
    }

    private readonly Dictionary<int, Guid> _containerIds = []; // _lock altında

    /// <summary>Denenmeden atlanmış yerler yeniden okunabilir olur; öyle bir yer yoksa false.</summary>
    public bool RetrySkipped() => Running && Volatile.Read(ref _device)?.RetrySkipped() == true;

    public RecoveryFoldersResponse Folders(int part, int volume, long since)
    {
        IReadOnlyList<string> all;
        lock (_lock) all = _folders.GetValueOrDefault((part, volume)) ?? [];
        var page = new List<string>();
        int bytes = 0;
        for (long i = Math.Max(0, since); i < all.Count; i++)
        {
            bytes += 6 * all[(int)i].Length + 3; // JSON kaçışıyla en kötü
            if (page.Count > 0 && bytes > PipeProtocol.MaxDiskListBytes) return new RecoveryFoldersResponse(page, true);
            page.Add(all[(int)i]);
        }
        return new RecoveryFoldersResponse(page);
    }

    /// <summary>Bitirir ve beklemeden döner; tutamak dönüşten önce kapanmıştır (Windows'un "çıkarılacak" sorusunun içinden de çağrılır).</summary>
    public void Stop(EndReason reason)
    {
        IBlockDevice? raw;
        lock (_lock)
        {
            if (_reason == EndReason.None) _reason = reason;
            raw = _raw;
        }
        try { _cancel.Cancel(); }
        catch (ObjectDisposedException) { return; } // iş zaten bitmiş
        raw?.Dispose();
    }

    public bool WaitForEnd(TimeSpan limit) => _finished.Wait(limit);

    /// <summary>Diskin aygıt olayı (yalnız geliştirme modunda elle de çağrılır).</summary>
    public void OnDevice(DeviceNotifications.NotifyAction action)
    {
        if (action is DeviceNotifications.NotifyAction.QueryRemove or DeviceNotifications.NotifyAction.RemovePending or DeviceNotifications.NotifyAction.RemoveComplete) Stop(EndReason.DiskGone);
    }

    // ---------------- Kendi iş parçacığı ----------------

    private void Enqueue(Action run, Action abandon)
    {
        try { _work.Add((run, abandon)); }
        catch (InvalidOperationException) { abandon(); } // iş bitti
    }

    private void Run()
    {
        DeviceNotifications.Registration? watch = null;
        try
        {
            var raw = _open();
            lock (_lock)
            {
                _raw = raw;
                if (_cancel.IsCancellationRequested) raw.Dispose(); // açılırken durduruldu
            }
            if (raw is RawDiskDevice disk && !_cancel.IsCancellationRequested) watch = DeviceNotifications.WatchHandle(disk.Handle, OnDevice);
            Volatile.Write(ref _device, new TolerantDevice(raw, cancel: _cancel.Token));
            Search();
            Advance();
            foreach (var (run, abandon) in _work.GetConsumingEnumerable(_cancel.Token))
                try { run(); }
                catch
                {
                    abandon(); // iş ortasında biten oturum isteği yanıtsız bırakmasın: parola denemesi "sürüyor" kalır, kilit bir daha açılamazdı
                    throw;
                }
        }
        catch (Exception e) when (_cancel.IsCancellationRequested && e is OperationCanceledException or ObjectDisposedException or ApfsException or RecoveryStoppedException) { }
        catch (RecoveryStoppedException) { End(EndReason.DiskGone, null); }
        catch (ApfsException e) { End(EndReason.Failed, e.Message); }
        catch (Exception e)
        {
            // Bozuk diskten gelen beklenmedik hata hizmeti düşürmesin
            ServiceLog.Write(WinText.T("Svc.RecoveryFailed", Disk, e.GetType().Name, e.Message));
            End(EndReason.Failed, WinText.U("Error.OperationFailed"));
        }
        finally
        {
            End(EndReason.Stopped, null);
            _watchdog.Dispose();
            watch?.Dispose();
            _work.CompleteAdding();
            while (_work.TryTake(out var left)) left.Abandon();
            Unmount();
            foreach (var p in _parts) p.Session.Dispose();
            _raw?.Dispose();
            lock (_lock)
            {
                _phase = RecoveryStatus.Ended;
                (_canScan, _rows, _folders, _live) = (false, [], [], []);
            }
            ServiceLog.Write(WinText.T("Svc.RecoveryEnded", Disk, _reason));
            _busy?.Dispose(); // önce: bittiğini gören hemen güncelleyebilir
            _finished.Set();
        }
    }

    private void End(EndReason reason, string? error)
    {
        lock (_lock)
        {
            if (_reason != EndReason.None) return;
            (_reason, _error) = (reason, error);
        }
    }

    private void Set(string phase)
    {
        lock (_lock) (_phase, _done, _total) = (phase, 0, 0);
    }

    private sealed class Progress(RecoveryJob job, long before, long all) : IProgress<RecoveryProgress>
    {
        public void Report(RecoveryProgress p)
        {
            lock (job._lock) (job._done, job._total) = (before + p.Done, all > 0 ? all : p.Total);
        }
    }

    /// <summary>Taramanın ilerlemesi birden çok bölümde birleşir; öbür evrelerde oturumunkidir.</summary>
    private sealed class Relay : IProgress<RecoveryProgress>
    {
        public IProgress<RecoveryProgress>? Target;
        public void Report(RecoveryProgress value) => Target?.Report(value);
    }

    private readonly Relay _relay = new();

    /// <summary>Diskteki Mac bölümlerini bulur; ilkinde tablodan ya da diskin başından, derin turda diskin tamamından.</summary>
    private void Search()
    {
        Set(RecoveryStatus.Searching);
        _wholeDiskSearched = _deep;
        var found = RecoveryLocator.Find(_device, _deep, new Progress(this, 0, 0));
        if (_only?.Invoke(found) is { } one) found = [one];
        ApfsException? first = null;
        foreach (var source in found)
        {
            try { _parts.Add(new Part(new RecoverySession(_device, source, _relay), source)); }
            catch (ApfsException e)
            {
                first ??= e;
                ServiceLog.Write(WinText.T("Svc.RecoveryPartSkipped", Disk, source.Description, e.Message));
            }
        }
        // Bölüm var ama hiçbiri açılamıyor (desteklenmeyen tür, bellek yetmiyor): neden söylenir
        if (_parts.Count == 0 && first is not null && first.Code is ApfsErrorCode.Unsupported) throw first;
        lock (_lock) for (int i = 0; i < _parts.Count; i++) _containerIds[i] = _parts[i].Session.ContainerId;
    }

    private static bool Wanted(RecoveryVolume v) => !v.Found || ApfsVolume.IsUserVisibleRole(v.Role);

    /// <summary>Okunabilen her birimi okur; parola bekleyen varsa orada durur. Sonunda (istendiyse derin taramalardan sonra) sürücüleri bağlar.</summary>
    private void Advance()
    {
        while (true)
        {
            Set(RecoveryStatus.Reading);
            _relay.Target = new Progress(this, 0, 0);
            bool locked = false;
            foreach (var part in _parts)
                foreach (var v in part.Session.Volumes)
                {
                    if (!v.Found || v.Read || !Wanted(v) || part.Refused.ContainsKey(v.Index)) continue;
                    try
                    {
                        if (v.Locked && !UseKnownKey(part.Session, v)) { locked = true; continue; }
                        part.Session.ReadFolders(v.Index);
                    }
                    catch (ApfsException e) { part.Refused[v.Index] = e.Message; }
                }
            Publish();
            if (locked) { Set(RecoveryStatus.Password); return; }
            var scan = _parts.Where(p => p.Session.NeedsDeepScan).ToList();
            if (!_deep || scan.Count == 0 || _scans >= RecoverySession.MaxPasses - 1) break;
            _scans++;
            Set(RecoveryStatus.Scanning);
            long before = 0, all = scan.Sum(p => p.Session.ScanBytes);
            foreach (var p in scan)
            {
                _relay.Target = new Progress(this, before, all);
                p.Session.DeepScan();
                before += p.Session.ScanBytes;
            }
        }
        Mount();
        MeasureScan();
        Publish();
        Set(RecoveryStatus.Ready);
    }

    /// <summary>Birimin kilidi bu diskte zaten açılmışsa anahtarı kullanılır; parola sorulmaz.</summary>
    private bool UseKnownKey(RecoverySession session, RecoveryVolume v)
    {
        using var key = _keyOf(v.Uuid);
        if (key is null) return false;
        session.Unlock(v.Index, key);
        return true;
    }

    private void Mount()
    {
        foreach (var part in _parts)
            foreach (var v in part.Session.Volumes.Where(v => v.Read && Wanted(v) && !part.Refused.ContainsKey(v.Index)))
            {
                RecoveredVolume? opened = null;
                try
                {
                    opened = part.Session.Open(v.Index);
                    var mount = ApfsMount.Mount(opened, null, onLog: m => ServiceLog.Write($"{Disk} \"{v.Name}\": {m}"));
                    mount.FileSystem.DeviceGone += () => { if (!_cancel.IsCancellationRequested) Stop(EndReason.DiskGone); };
                    _mounts.Add(mount);
                    part.Mounted[v.Index] = (mount.MountPoint, opened);
                    ServiceLog.Write(WinText.T("Svc.RecoveryMounted", Disk, v.Name, mount.MountPoint));
                }
                catch (ApfsException e)
                {
                    opened?.Dispose();
                    part.Refused[v.Index] = e.Message;
                }
            }
    }

    private void Unmount()
    {
        foreach (var m in _mounts)
            try { m.Dispose(); }
            catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", Disk, e.Message)); }
        _mounts.Clear();
        foreach (var p in _parts) p.Mounted.Clear();
    }

    /// <summary>Derin tarama işe yarar mı ve kabaca ne kadar sürer: diskin ortasından kısa bir okumayla ölçülür.</summary>
    private void MeasureScan()
    {
        long bytes = _parts.Count == 0 ? _wholeDiskSearched ? 0 : _device.Length : _parts.Where(p => p.Session.NeedsDeepScan).Sum(p => p.Session.ScanBytes);
        bool can = bytes > 0 && _scans == 0;
        long? seconds = null;
        if (can)
        {
            var buffer = new byte[TolerantDevice.Chunk];
            long at = _device.Length / 2 / buffer.Length * buffer.Length, read = 0, start = Environment.TickCount64;
            using (TolerantDevice.Bulk())
                for (; read < SpeedSampleBytes && at + buffer.Length <= _device.Length && Environment.TickCount64 - start < SpeedSampleMs; at += buffer.Length)
                    try { _device.Read(at, buffer); read += buffer.Length; }
                    catch (ApfsException) { }
            long ms = Math.Max(1, Environment.TickCount64 - start);
            if (read > 0) seconds = (long)Math.Ceiling((double)bytes / read * ms / 1000);
        }
        lock (_lock) (_canScan, _scanSeconds) = (can, seconds);
    }

    /// <summary>Birimlerin durumunu yanıtlar için yayımlar.</summary>
    private void Publish()
    {
        var rows = new List<RecoveryVolumeStatus>();
        var folders = new Dictionary<(int, int), IReadOnlyList<string>>();
        var live = new Dictionary<(int, int), RecoveredVolume>();
        for (int i = 0; i < _parts.Count; i++)
        {
            var part = _parts[i];
            foreach (var v in part.Session.Volumes.Where(Wanted))
            {
                string name = PipeProtocol.ClampVolumeName(v.Name);
                if (part.Mounted.TryGetValue(v.Index, out var m))
                {
                    folders[(i, v.Index)] = m.Volume.IncompleteFolders;
                    live[(i, v.Index)] = m.Volume;
                    rows.Add(new RecoveryVolumeStatus(i, v.Index, name, RecoveryVolumeStatus.Ready, m.Drive, AllOld: m.Volume.AllOld, RecordsLost: m.Volume.RecordsLost, IncompleteFolders: m.Volume.IncompleteFolders.Count));
                }
                else if (!v.Found) rows.Add(new RecoveryVolumeStatus(i, v.Index, name, RecoveryVolumeStatus.Lost));
                else if (part.Refused.TryGetValue(v.Index, out string? why)) rows.Add(new RecoveryVolumeStatus(i, v.Index, name, RecoveryVolumeStatus.Skipped, Message: PipeProtocol.ClampVolumeMessage(why)));
                else if (v.Locked) rows.Add(new RecoveryVolumeStatus(i, v.Index, name, RecoveryVolumeStatus.Locked, Hint: PipeProtocol.ClampHint(v.Hint)));
            }
        }
        lock (_lock) (_rows, _folders, _live) = (rows, folders, live);
    }
}
