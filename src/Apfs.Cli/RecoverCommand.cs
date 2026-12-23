using Apfs.Recovery;
using Apfs.Volume;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Recovery;

namespace Apfs.Cli;

/// <summary>
/// <c>apfs recover</c> (1.9.8): bozuk diskten okunabilen dosyaları başka bir yere kopyalar; kaynağa hiç yazmaz. Bağlı bir sürücüden değil
/// doğrudan diskten okur. Bölüm ya da birim seçilmezse hepsi kopyalanır (macOS'un iç birimleri <c>--all</c> ile).
/// </summary>
internal static class RecoverCommand
{
    public static int Run(CliOptions o)
    {
        string source = o.Require(0, WinText.T("Cli.ArgSource")), target = o.Require(1, WinText.T("Cli.ArgTarget"));
        int? disk = SourceOpener.ParsePhysicalDrive(source);
        RecoveryTarget.Check(disk, disk is null ? source : null, target, DiskOfDrive);

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        using var busy = BusyMarker.Hold(); // sessiz güncelleme süren kurtarmayı kesmesin
        using var line = new ProgressLine();
        using var device = new TolerantDevice(SourceOpener.OpenDevice(source, Passwords.ForImage(o)), ownsInner: true, stop.Token);
        var sessions = new List<RecoverySession>();
        var volumes = new List<RecoveredVolume>();
        try
        {
            var found = RecoveryLocator.Find(device, o.Has("--deep"), line);
            line.Clear();
            if (found.Count == 0) throw new ApfsException(ApfsErrorCode.NotFound, o.Has("--deep") ? WinText.T("Cli.RecoverNothing") : WinText.T("Cli.RecoverNothingQuick"));
            if (o.Has("--partition-set"))
            {
                if (o.Partition >= found.Count) throw new ApfsException(ApfsErrorCode.InvalidArgument, WinText.T("Source.PartitionIndex", o.Partition, found.Count));
                found = [found[o.Partition]];
            }
            bool suggestDeep = false, skipped = false;
            var passwords = Passwords.FromOptions(o);
            foreach (var partition in found)
            {
                Console.WriteLine(WinText.T("Cli.RecoverPartition", partition.Description, partition.Format == RecoveryFormat.Apfs ? "APFS" : "HFS+", SizeText.Format(partition.Length)));
                RecoverySession session;
                try { session = new RecoverySession(device, partition, line); }
                catch (ApfsException e) { Warn(e.Message); skipped = true; continue; }
                sessions.Add(session);
                var refused = new HashSet<int>(); // kilidi açılamayan, desteklenmeyen
                Prepare(session, refused);
                for (int pass = 1; pass < RecoverySession.MaxPasses && session.NeedsDeepScan; pass++)
                {
                    if (!o.Has("--deep")) { suggestDeep = true; break; }
                    session.DeepScan();
                    line.Clear();
                    Prepare(session, refused);
                }
                skipped |= refused.Count > 0;
                foreach (var v in session.Volumes.Where(v => v.Read && !refused.Contains(v.Index)))
                {
                    RecoveredVolume volume;
                    try { volume = session.Open(v.Index); }
                    catch (ApfsException e)
                    {
                        Warn(WinText.T("Cli.RecoverVolumeSkipped", v.Name, e.Message));
                        skipped = true;
                        continue;
                    }
                    volumes.Add(volume);
                    if (volume.AllOld) Warn(WinText.T("Cli.RecoverAllOld", volume.Name));
                }
                foreach (var v in session.Volumes)
                    if (!v.Found && Wanted(v)) { Warn(WinText.T("Cli.RecoverVolumeLost", v.Index)); skipped = true; }
            }
            if (suggestDeep) Warn(WinText.T("Cli.RecoverSuggestDeep"));
            if (volumes.Count == 0) throw new ApfsException(ApfsErrorCode.NotFound, WinText.T("Cli.RecoverNothing"));

            var jobs = volumes.ConvertAll(v => (v.Name, (IRecoveryItems)new VolumeItems(v)));
            var result = new RecoveryCopier(jobs, target, device.RetrySkipped, line, stop.Token).Run();
            line.Clear();
            Print(result);
            return result.Everything && !skipped && !suggestDeep ? 0 : 1;

            bool Wanted(RecoveryVolume v) => o.Has("--volume-set") ? v.Index == o.Volume : !v.Found || o.Has("--all") || ApfsVolume.IsUserVisibleRole(v.Role);

            // Bulunan ve istenen birimlerin kilidini açıp klasörlerini okur
            void Prepare(RecoverySession session, HashSet<int> refused)
            {
                foreach (var v in session.Volumes)
                {
                    if (!v.Found || v.Read || !Wanted(v) || refused.Contains(v.Index)) continue;
                    try
                    {
                        if (v.Locked)
                        {
                            string? password = passwords?.Invoke(new VolumeLockInfo(0, v.Name, v.Uuid, v.Role, v.Hint));
                            if (password is null) throw new ApfsException(ApfsErrorCode.Encrypted);
                            session.Unlock(v.Index, password);
                        }
                        session.ReadFolders(v.Index);
                        line.Clear();
                    }
                    catch (ApfsException e)
                    {
                        Warn(WinText.T("Cli.RecoverVolumeSkipped", v.Name, e.Message));
                        refused.Add(v.Index);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            line.Clear();
            Console.Error.WriteLine(WinText.U("Recovery.ReportStopped"));
            return 1;
        }
        catch (RecoveryStoppedException e)
        {
            line.Clear();
            Console.Error.WriteLine(WinText.T("Cli.Error", e.Message));
            return 1;
        }
        finally
        {
            volumes.ForEach(v => v.Dispose());
            sessions.ForEach(s => s.Dispose());
        }

        void Warn(string text)
        {
            line.Clear();
            Console.Error.WriteLine(WinText.T("Cli.Warning", text));
        }
    }

    private static void Print(RecoveryResult r)
    {
        if (r.Stopped is { } reason) Console.WriteLine(reason.Length > 0 ? WinText.U("Recovery.ReportStoppedBy", reason) : WinText.U("Recovery.ReportStopped"));
        Console.WriteLine(WinText.U("Recovery.ReportComplete", r.Complete));
        Console.WriteLine(WinText.U("Recovery.ReportIncomplete", r.Incomplete));
        Console.WriteLine(WinText.U("Recovery.ReportOld", r.Old, r.OldIncomplete));
        Console.WriteLine(WinText.U("Recovery.ReportUnread", r.Unread));
        if (r.MacOnly > 0) Console.WriteLine(WinText.U("Recovery.ReportMacOnly", r.MacOnly));
        if (r.NotWritten > 0) Console.WriteLine(WinText.U("Recovery.ReportNotWritten", r.NotWritten));
        if (r.RecordsLost) Console.WriteLine(WinText.U("Recovery.ReportRecordsLost"));
        Console.WriteLine(WinText.U("Recovery.ReportWarning"));
        Console.WriteLine(r.Folder);
    }

    /// <summary>Hashido'nun bağladığı sürücünün fiziksel diski (hizmete sorulur); öğrenilemezse null.</summary>
    private static int? DiskOfDrive(char letter)
    {
        try
        {
            var status = PipeProtocol.SendAsync<StatusResponse>(new Request("status"), TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            var owner = status?.Disks.Find(d => d.Volumes.Exists(v => v.MountPoint is { Length: > 0 } m && char.ToUpperInvariant(m[0]) == char.ToUpperInvariant(letter)));
            return owner is null ? null : SourceOpener.ParsePhysicalDrive(owner.Device);
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or UntrustedServerException) { return null; }
    }

    /// <summary>Hata akışında yerinde yenilenen tek satır; çıktı bir dosyaya gidiyorsa sessiz.</summary>
    private sealed class ProgressLine : IProgress<RecoveryProgress>, IProgress<CopyProgress>, IDisposable
    {
        private readonly bool _shown = !Console.IsErrorRedirected;
        private long _last;
        private int _width;

        public void Report(RecoveryProgress p)
        {
            string done = SizeText.Format(p.Done), total = SizeText.Format(p.Total);
            Show(p.Phase switch
            {
                RecoveryPhase.ReadingFolders => WinText.T("Cli.RecoverReading", p.Done),
                RecoveryPhase.Scanning => WinText.T("Cli.RecoverScanning", done, total),
                _ => WinText.T("Cli.RecoverSearching", done, total),
            });
        }

        public void Report(CopyProgress p) =>
            Show(p.Phase == RecoveryPhase.Retrying ? WinText.T("Cli.RecoverRetrying", p.Files, p.TotalFiles)
                : WinText.T("Cli.RecoverCopying", p.Files, p.TotalFiles, SizeText.Format(p.Bytes), SizeText.Format(p.TotalBytes)));

        private void Show(string text)
        {
            if (!_shown || Environment.TickCount64 - _last < 200) return;
            _last = Environment.TickCount64;
            Console.Error.Write("\r" + text.PadRight(_width));
            _width = text.Length;
        }

        public void Clear()
        {
            if (_width > 0) Console.Error.Write("\r" + new string(' ', _width) + "\r");
            _width = 0;
        }

        public void Dispose() => Clear();
    }
}
