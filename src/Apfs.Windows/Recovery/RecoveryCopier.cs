using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Apfs.Recovery;
using Apfs.Windows.Localization;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows.Recovery;

/// <summary>Kopyalamanın ilerlemesi.</summary>
public readonly record struct CopyProgress(RecoveryPhase Phase, long Files, long TotalFiles, long Bytes, long TotalBytes);

/// <summary>Kurtarmanın sonucu. Bir dosya üç durumdan birindedir: tamamı okundu, eksik, eski kayıttan (eksik de olabilir).</summary>
/// <param name="Folder">Hedefte açılan klasör.</param>
/// <param name="Unread">Hiçbir baytı okunamadığı ya da kaydı bulunamadığı için yazılmayan dosyalar.</param>
/// <param name="NotWritten">Hedefe yazılamayanlar.</param>
/// <param name="Stopped">Yarıda kaldıysa nedeni (kullanıcı vazgeçtiyse boş metin); tamamlandıysa null.</param>
public sealed record RecoveryResult(string Folder, string Report, int Complete, int Incomplete, int Old, int OldIncomplete, int Unread, int NotWritten,
    int IncompleteFolders, long Bytes, string? Stopped, bool RecordsLost = false)
{
    public bool Everything => Incomplete + Old + Unread + NotWritten + IncompleteFolders == 0 && Stopped is null && !RecordsLost;
}

/// <summary>
/// Kurtarılan dosyaları kullanıcının seçtiği yere, HER SEFERİNDE yeni bir klasöre kopyalar (1.9.8); var olan dosyaya dokunmaz. Okunamayan yer
/// sıfır olur ve dosyanın adı "(eksik)" taşır; bu ad dosya bitmeden konur, süreç ölse de yarım dosya sağlam görünmez. "Sağlam" denmez: Mac'in
/// biçimi dosya içeriğini doğrulayan bir işaret tutmaz.
/// </summary>
/// <param name="retrySkipped">Atlanan bölgelere bir tur daha dönülmesini sağlar; denenmemiş yer yoksa false (<see cref="TolerantDevice.RetrySkipped"/>).</param>
public sealed class RecoveryCopier(IReadOnlyList<(string Name, IRecoveryItems Items)> volumes, string destination, Func<bool>? retrySkipped = null,
    IProgress<CopyProgress>? progress = null, CancellationToken cancel = default)
{
    private const int MaxDepth = 1000;
    private const long Fat32Limit = uint.MaxValue; // 4 GB − 1

    private readonly record struct Hole(long Start, long End);
    private sealed record Pending(IRecoveryItems Items, RecoveryItem Item, string Path, string FinalPath, bool Old, List<(long Start, long End)> Known, List<(long Start, long End)> Read);

    private readonly List<string> _incomplete = [], _old = [], _unread = [], _notWritten = [], _sameFolder = [];
    private readonly Dictionary<(int, ulong), string> _walked = []; // gezilen klasör → raporda görünen yolu
    private readonly HashSet<(int, ulong)> _counted = [];
    private readonly List<Pending> _pending = [];
    private readonly Dictionary<(int, ulong), string> _shared = [];
    private int _complete, _oldIncomplete, _oldCount;
    private long _files, _bytes, _totalFiles, _totalBytes, _totalSparse, _largest;
    private string _root = "";
    private StreamWriter? _completeList;
    private long _lastReport;
    private long _position; // kopyalanan dosyada varılan yer
    private bool _retrying;

    private sealed class TargetGoneException(string message) : Exception(message);

    /// <summary>Kopyalar ve raporu yazar. Hedefte yer yetmeyecekse ya da biçimi büyük dosyayı almıyorsa hiçbir şey yazmadan <see cref="ApfsException"/>.</summary>
    public RecoveryResult Run()
    {
        for (int i = 0; i < volumes.Count; i++) Walk(i, null, "", false, 0, Count);
        RecoveryTarget.RequireSpace(destination, _totalBytes, _totalSparse, _largest > Fat32Limit);
        _walked.Clear();

        _root = NewFolder(Path.Combine(RecoveryPath.Long(destination), WinText.U("Recovery.Folder", DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture))));
        string report = Path.Combine(_root, WinText.U("Recovery.ReportFile")), list = report + ".tmp";
        string? stopped = null;
        try
        {
            using (_completeList = new StreamWriter(list, false, new UTF8Encoding(false)))
            {
                try
                {
                    for (int i = 0; i < volumes.Count; i++)
                    {
                        string folder = NewFolder(Path.Combine(_root, FolderName(volumes[i].Name)));
                        Walk(i, null, folder, false, 0, Copy);
                    }
                    if (_pending.Count > 0 && retrySkipped?.Invoke() == true) Retry();
                }
                catch (OperationCanceledException) { stopped = ""; }
                catch (Exception e) when (e is RecoveryStoppedException or TargetGoneException) { stopped = e.Message; }
                foreach (var p in _pending) Close(p);
            }
            _completeList = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { stopped ??= e.Message; }
        var folders = volumes.SelectMany(v => v.Items.IncompleteFolders.Select(f => volumes.Count > 1 ? v.Name + f : f)).ToList();
        var result = new RecoveryResult(RecoveryPath.Shown(_root), RecoveryPath.Shown(report), _complete, _incomplete.Count, _oldCount, _oldIncomplete, _unread.Count, _notWritten.Count, folders.Count, _bytes, stopped, volumes.Any(v => v.Items.RecordsLost));
        try { WriteReport(report, list, result, folders); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result = result with { Stopped = stopped ?? e.Message, Report = "" }; }
        return result;
    }

    // ---- Gezinti ----

    private delegate void OnItem(int volume, RecoveryItem item, string targetFolder, string shown, bool old);

    private void Walk(int volume, RecoveryItem? folder, string target, bool old, int depth, OnItem onFile, string shown = "")
    {
        bool copying = target.Length > 0;
        var items = volumes[volume].Items;
        void Unreadable(string name, string reason) { if (copying) _unread.Add($"{Shown(volume, shown + "/" + name)}: {reason}"); }
        // Önce klasörün dosyaları, sonra alt klasörleri: hedef klasör bir kez açılıp bitirilir
        foreach (var listed in items.List(folder, Unreadable).OrderBy(i => i.IsFolder))
        {
            cancel.ThrowIfCancellationRequested();
            var item = listed with { Name = SafeName(listed.Name) };
            string path = shown + "/" + item.Name;
            if (!item.IsFolder)
            {
                onFile(volume, item, target, path, old);
                continue;
            }
            // Aynı klasörün ikinci yeri (HFS+ Time Machine'in klasör sert bağı, bozuk döngü): bir kez kopyalanır, yeri raporda yazar. Yoksa her
            // yedek diskin tamamı kadar yer isterdi
            if (item.Id != 0 && !_walked.TryAdd((volume, item.Id), Shown(volume, path)))
            {
                if (copying) _sameFolder.Add($"{Shown(volume, path)} = {_walked[(volume, item.Id)]}");
                continue;
            }
            if (depth >= MaxDepth)
            {
                Unreadable(item.Name, WinText.T("Recovery.TooDeep"));
                continue;
            }
            string sub = "";
            if (copying)
            {
                try { sub = NewFolder(Path.Combine(target, item.Name)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    RequireTarget(e);
                    _notWritten.Add($"{Shown(volume, path)}: {e.Message}");
                    continue;
                }
            }
            Walk(volume, item, sub, old || item.IsOldFolder, depth + 1, onFile, path);
            if (copying) SetTimes(() => { Directory.SetCreationTimeUtc(sub, item.Created); Directory.SetLastWriteTimeUtc(sub, item.Modified); });
        }
    }

    /// <summary>Hasarlı kayıttan gelen ad yol gibi davranmasın: ayraç taşıyan ya da "." / ".." olan ad hedef klasörün dışına çıkaramaz.</summary>
    private static string SafeName(string name) => name is "." or ".." or "" ? "_" + name : name.IndexOfAny(['/', '\\', '\0']) >= 0 ? name.Replace('/', '_').Replace('\\', '_').Replace('\0', '_') : name;

    private string Shown(int volume, string path) => volumes.Count > 1 ? volumes[volume].Name + path : path;

    private void Count(int volume, RecoveryItem item, string target, string shown, bool old)
    {
        _totalFiles++;
        _largest = Math.Max(_largest, item.Size);
        if (item.Shared && !_counted.Add((volume, item.Id))) return; // sert bağın öbür adı
        _totalBytes = Add(_totalBytes, item.Stored);
        _totalSparse = Add(_totalSparse, item.StoredSparse);
        static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    /// <summary>Birimin klasörü: Windows'ta geçerli adı ("/" da olabilir), yoksa genel bir ad.</summary>
    private static string FolderName(string volume)
    {
        string name = Util.TextClamp.Prefix(Util.WindowsNames.Unreserve(Util.WindowsNames.ToWindows(volume.Replace('/', ':'))), 200);
        return name.Length > 0 && name is not ("." or "..") ? name : WinText.U("Recovery.UnnamedVolume");
    }

    /// <summary>Olmayan yeni bir klasör: ad alınmışsa " (2)".</summary>
    private static string NewFolder(string path)
    {
        string p = path;
        for (int k = 2; Directory.Exists(p) || File.Exists(p); k++) p = $"{path} ({k})";
        Directory.CreateDirectory(p);
        return p;
    }

    // ---- Dosya ----

    private void Copy(int volume, RecoveryItem item, string target, string shown, bool old)
    {
        shown = Shown(volume, shown);
        try
        {
            string final = FreeName(target, item.Name, incomplete: false), partial = FreeName(target, item.Name, incomplete: true);
            if (item.Shared && _shared.TryGetValue((volume, item.Id), out var first) && CreateHardLinkW(final, first, IntPtr.Zero))
            {
                Finished(shown, old, item.Size);
                return;
            }
            List<(long, long)> known = [], read = [];
            bool shared;
            using (var file = volumes[volume].Items.Open(item))
            {
                shared = item.Shared && file.Shared;
                foreach (var (start, end) in file.Missing) TolerantDevice.AddHole(known, (long)start, (long)end);
                using var handle = File.OpenHandle(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                try
                {
                    var holes = file.Holes;
                    if (known.Count + holes.Count > 0) DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero); // tutmazsa eksik yer diskte yer kaplar
                    RandomAccess.SetLength(handle, file.Length);
                    long at = _position = 0;
                    // Eksik yer ve gerçek delik yazılmaz (hedefte sıfır okunur); yalnız ilki dosyayı eksik yapar
                    foreach (var (start, end) in known.Concat(holes.Select(h => ((long)h.Start, (long)h.End))).OrderBy(x => x.Item1).ToList())
                    {
                        Transfer(file, handle, at, start, read);
                        at = Math.Max(at, end);
                    }
                    Transfer(file, handle, at, file.Length, read);
                    SetTimes(() => { File.SetCreationTimeUtc(handle, item.Created); File.SetLastWriteTimeUtc(handle, item.Modified); File.SetLastAccessTimeUtc(handle, item.Accessed); });
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    handle.Dispose();
                    TryDelete(partial);
                    throw;
                }
                catch (Exception e) when (e is OperationCanceledException or RecoveryStoppedException)
                {
                    // Yarıda kalan dosya raporda eksik görünür
                    known.RemoveAll(k => k.Item1 >= _position);
                    TolerantDevice.AddHole(read, _position, file.Length);
                    _pending.Add(new Pending(volumes[volume].Items, item, partial, final, old, known, read));
                    throw;
                }
            }
            if (item.Hidden) SetTimes(() => File.SetAttributes(partial, File.GetAttributes(partial) | FileAttributes.Hidden));
            var pending = new Pending(volumes[volume].Items, item, partial, final, old, known, read);
            if (known.Count > 0 || read.Count > 0)
            {
                _pending.Add(pending);
                Report(RecoveryPhase.Copying);
                _files++;
                return;
            }
            File.Move(partial, final);
            if (shared) _shared.TryAdd((volume, item.Id), final);
            Finished(shown, old, 0);
        }
        catch (ApfsException e)
        {
            _files++;
            _unread.Add($"{shown}: {e.Message}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            RequireTarget(e);
            _files++;
            _notWritten.Add($"{shown}: {e.Message}");
        }
    }

    private void Finished(string shown, bool old, long bytes)
    {
        _files++;
        _bytes += bytes;
        if (old) { _oldCount++; _old.Add(shown); }
        else { _complete++; _completeList!.WriteLine(shown); }
        Report(RecoveryPhase.Copying);
    }

    /// <summary>[<paramref name="from"/>, <paramref name="to"/>) aralığını kopyalar; okunamayan yer <paramref name="holes"/>'a, hedefte sıfır.</summary>
    private void Transfer(IRecoveryFile file, SafeFileHandle target, long from, long to, List<(long Start, long End)> holes)
    {
        if (from >= to) return;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(TolerantDevice.Chunk);
        try
        {
            var found = new List<(long Start, long End)>();
            for (long at = from; at < to;)
            {
                _position = at;
                cancel.ThrowIfCancellationRequested();
                int n = (int)Math.Min(TolerantDevice.Chunk - at % TolerantDevice.Chunk, to - at);
                found.Clear();
                TolerantDevice.ReadAround(file.Read, at, buffer.AsSpan(0, n), found);
                long start = at;
                foreach (var hole in found)
                {
                    Write(start, hole.Start);
                    start = hole.End;
                    TolerantDevice.AddHole(holes, hole.Start, hole.End);
                }
                Write(start, at + n);
                void Write(long a, long b) { if (b > a) RandomAccess.Write(target, buffer.AsSpan((int)(a - at), (int)(b - a)), a); }
                at += n;
                if (!_retrying) _bytes += n;
                Report(_retrying ? RecoveryPhase.Retrying : RecoveryPhase.Copying);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    /// <summary>Kopyanın sonunda, ölmekte olan diskte denenmeden atlanmış yerlere bir tur daha.</summary>
    private void Retry()
    {
        _retrying = true;
        for (int i = 0; i < _pending.Count; i++)
        {
            var p = _pending[i];
            if (p.Read.Count == 0) continue;
            var left = new List<(long, long)>();
            int done = 0;
            try
            {
                using var file = p.Items.Open(p.Item);
                using var handle = File.OpenHandle(p.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                foreach (var (start, end) in p.Read)
                {
                    Transfer(file, handle, start, end, left);
                    done++;
                }
                SetTimes(() => File.SetLastWriteTimeUtc(handle, p.Item.Modified));
                _pending[i] = p with { Read = left };
            }
            catch (Exception e) when (e is ApfsException or IOException or UnauthorizedAccessException)
            {
                if (e is not ApfsException) RequireTarget(e);
                _pending[i] = p with { Read = [.. left, .. p.Read.Skip(done)] };
            }
        }
    }

    /// <summary>Eksik kalan dosyanın son adı ve durumu.</summary>
    private void Close(Pending p)
    {
        long missing = 0, size = p.Item.Size;
        foreach (var (start, end) in p.Known.Concat(p.Read)) missing += end - start;
        string shown = "/" + Path.GetRelativePath(_root, p.FinalPath).Replace('\\', '/');
        try
        {
            if (missing == 0)
            {
                File.Move(p.Path, p.FinalPath);
                if (p.Old) { _oldCount++; _old.Add(shown); } else { _complete++; _completeList!.WriteLine(shown); }
                return;
            }
            if (missing >= new FileInfo(p.Path).Length)
            {
                File.SetAttributes(p.Path, FileAttributes.Normal);
                File.Delete(p.Path);
                _unread.Add($"{shown}: {WinText.U("Recovery.NothingRead")}");
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // hedef gitti: dosya "(eksik)" adıyla kalır
        string line = WinText.U("Recovery.MissingPart", shown, SizeText.Format(missing), SizeText.Format(size));
        if (p.Old) { _oldCount++; _oldIncomplete++; _old.Add(line); } else _incomplete.Add(line);
    }

    // Hedef klasörleri yalnız biz doldururuz: sıradaki klasörde kullanılan adlar bilinirse dosya başına diske sorulmaz
    private string _namesFolder = "";
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hedefte boş ad: aynı ad alınmışsa (yalnız harf büyüklüğüyle ayrılan adlar) " (2)"; eksik dosyada " (eksik)" uzantıdan önce.</summary>
    private string FreeName(string folder, string name, bool incomplete)
    {
        if (_namesFolder != folder)
        {
            _names.Clear();
            foreach (string used in Directory.EnumerateFileSystemEntries(folder)) _names.Add(Path.GetFileName(used));
            _namesFolder = folder;
        }
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name, extension = dot > 0 ? name[dot..] : "";
        string mark = incomplete ? WinText.U("Recovery.IncompleteMark") : "";
        for (int k = 1; ; k++)
        {
            string suffix = mark + (k > 1 ? $" ({k})" : "");
            string ext = extension.Length + suffix.Length < 200 ? extension : "", body = ext.Length > 0 || extension.Length == 0 ? stem : name;
            string free = Util.TextClamp.Prefix(body, 255 - ext.Length - suffix.Length) + suffix + ext;
            if (_names.Add(free)) return Path.Combine(folder, free);
        }
    }

    private static void SetTimes(Action set)
    {
        // Windows'un gösteremediği tarih (1601 öncesi) ya da hedefin izin vermediği nitelik kopyayı düşürmez
        try { set(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Hedefin kendisi gittiyse (dolu, çekilmiş) her dosyada aynı hatayı toplamak yerine durur.</summary>
    private void RequireTarget(Exception e)
    {
        if ((e.HResult & 0xFFFF) is 112 or 39 || !Directory.Exists(_root)) throw new TargetGoneException(e.Message); // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
    }

    private void Report(RecoveryPhase phase)
    {
        if (progress is null || Environment.TickCount64 - _lastReport < 100) return;
        _lastReport = Environment.TickCount64;
        progress.Report(new CopyProgress(phase, _files, _totalFiles, _bytes, _totalBytes));
    }

    // ---- Rapor ----

    private void WriteReport(string path, string completeList, RecoveryResult r, List<string> folders)
    {
        using (var w = new StreamWriter(path, false, new UTF8Encoding(true)))
        {
            w.WriteLine(WinText.U("Recovery.ReportTitle", DateTime.Now.ToString("g", CultureInfo.CurrentCulture)));
            w.WriteLine();
            if (r.Stopped is { } reason) w.WriteLine(reason.Length > 0 ? WinText.U("Recovery.ReportStoppedBy", reason) : WinText.U("Recovery.ReportStopped"));
            w.WriteLine(WinText.U("Recovery.ReportComplete", r.Complete));
            w.WriteLine(WinText.U("Recovery.ReportIncomplete", r.Incomplete));
            w.WriteLine(WinText.U("Recovery.ReportOld", r.Old, r.OldIncomplete));
            w.WriteLine(WinText.U("Recovery.ReportUnread", r.Unread));
            if (r.NotWritten > 0) w.WriteLine(WinText.U("Recovery.ReportNotWritten", r.NotWritten));
            if (r.RecordsLost) w.WriteLine(WinText.U("Recovery.ReportRecordsLost"));
            w.WriteLine();
            w.WriteLine(WinText.U("Recovery.ReportWarning"));
            Section(WinText.U("Recovery.ListIncomplete"), _incomplete);
            Section(WinText.U("Recovery.ListUnread"), _unread);
            Section(WinText.U("Recovery.ListNotWritten"), _notWritten);
            Section(WinText.U("Recovery.ListFolders"), folders);
            Section(WinText.U("Recovery.ListSameFolder"), _sameFolder);
            Section(WinText.U("Recovery.ListOld"), _old);
            if (r.Complete > 0)
            {
                Head(WinText.U("Recovery.ListComplete"));
                foreach (string line in File.ReadLines(completeList)) w.WriteLine(line);
            }
            void Head(string title)
            {
                w.WriteLine();
                w.WriteLine(title);
            }
            void Section(string title, List<string> lines)
            {
                if (lines.Count == 0) return;
                Head(title);
                foreach (string line in lines) w.WriteLine(line);
            }
        }
        TryDelete(completeList);
    }

    private const uint FsctlSetSparse = 0x900C4;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);
}
