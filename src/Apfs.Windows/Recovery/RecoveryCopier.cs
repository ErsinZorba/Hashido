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
/// <param name="MacOnly">İçeriği yalnız Mac'e özgü parçada (kaynak çatalı) olup kopyalanmayanlar.</param>
/// <param name="Stopped">Yarıda kaldıysa nedeni (kullanıcı vazgeçtiyse boş metin); tamamlandıysa null.</param>
public sealed record RecoveryResult(string Folder, string Report, int Complete, int Incomplete, int Old, int OldIncomplete, int Unread, int NotWritten,
    int IncompleteFolders, long Bytes, string? Stopped, bool RecordsLost = false, int MacOnly = 0)
{
    public bool Everything => Incomplete + Old + Unread + NotWritten + IncompleteFolders + MacOnly == 0 && Stopped is null && !RecordsLost;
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
    private sealed record Pending(IRecoveryItems Items, RecoveryItem Item, string Path, string FinalPath, bool Old, List<(long Start, long End)> Known, List<(long Start, long End)> Read, bool HasPart);

    /// <summary>Kopyalanmış, başka adları da olabilecek dosya.</summary>
    /// <param name="HasPart">İçeriği yanındaki "._ad"da (<see cref="PartOf"/>).</param>
    /// <param name="Extra">Kopyalanmayan ek Mac verisi var.</param>
    private sealed record Copied(string Path, bool HasPart, bool Extra);

    private readonly List<string> _incomplete = [], _old = [], _unread = [], _notWritten = [], _sameFolder = [], _macOnly = [], _macPart = [], _extraMac = [];
    private readonly Dictionary<(int, ulong), string> _walked = []; // gezilen klasör → raporda görünen yolu
    private readonly HashSet<(int, ulong)> _counted = [];
    private readonly List<Pending> _pending = [];
    private readonly Dictionary<(int, ulong), Copied> _shared = [];
    private int _complete, _oldIncomplete, _oldCount;
    private long _files, _bytes, _totalFiles, _totalBytes, _totalSparse, _totalEveryName, _largest;
    private string _root = "";
    private StreamWriter? _completeList;
    private long _lastReport;
    private long _position; // kopyalanan dosyada varılan yer
    private long _grid; // kopyalanan içeriğin önündeki, diskte olmayan başlığın boyu ("._ad"da); okuma parçaları ondan sonra hizalanır
    private bool _inTotal; // kopyalanan içerik ilerlemenin toplamında var

    /// <summary>Sayımın sonucu (testler): gereken yer, delikler çıkınca, sert bağın her adı ayrı sayılınca; en büyük dosya.</summary>
    internal (long Bytes, long WithoutHoles, long EveryName, long Largest) Totals => (_totalBytes, _totalSparse, _totalEveryName, _largest);

    private sealed class TargetGoneException(string message) : Exception(message);

    /// <summary>Kopyalar ve raporu yazar. Hedefte yer yetmeyecekse ya da biçimi büyük dosyayı almıyorsa hiçbir şey yazmadan <see cref="ApfsException"/>.</summary>
    public RecoveryResult Run()
    {
        for (int i = 0; i < volumes.Count; i++) Walk(i, null, "", false, 0, Count);
        if (RecoveryTarget.RequireSpace(destination, _totalBytes, _totalSparse, _largest > Fat32Limit, _totalEveryName)) _totalBytes = _totalEveryName;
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
        var result = new RecoveryResult(RecoveryPath.Shown(_root), RecoveryPath.Shown(report), _complete, _incomplete.Count, _oldCount, _oldIncomplete, _unread.Count, _notWritten.Count, folders.Count, _bytes, stopped, volumes.Any(v => v.Items.RecordsLost), _macOnly.Count);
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
            if (copying) SetTimes(() => Directory.SetCreationTimeUtc(sub, item.Created), () => Directory.SetLastWriteTimeUtc(sub, item.Modified));
        }
    }

    /// <summary>Hasarlı kayıttan gelen ad yol gibi davranmasın: ayraç taşıyan ya da "." / ".." olan ad hedef klasörün dışına çıkaramaz.</summary>
    private static string SafeName(string name) => name is "." or ".." or "" ? "_" + name : name.IndexOfAny(['/', '\\', '\0']) >= 0 ? name.Replace('/', '_').Replace('\\', '_').Replace('\0', '_') : name;

    private string Shown(int volume, string path) => volumes.Count > 1 ? volumes[volume].Name + path : path;

    private void Count(int volume, RecoveryItem item, string target, string shown, bool old)
    {
        _totalFiles++;
        if (item.Stored > 0) _largest = Math.Max(_largest, item.Size); // boyu inanılmaz dosyanın kapladığı yer 0'dır (GetStoredSize)
        _totalEveryName = Add(_totalEveryName, item.Stored);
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
        var items = volumes[volume].Items;
        try
        {
            if (item.Shared && _shared.TryGetValue((volume, item.Id), out var first) && Link(first, item, target, shown, old)) return;
            using var file = items.Open(item);
            bool shared = item.Shared && file.Shared, extra = file.ForkSize != 0 && file.Length > 0;
            IRecoveryFile? part = null;
            if (file is { ForkSize: not 0, Length: 0 } && !IsFolderIcon(item.Name))
            {
                // İçeriği Mac'e özgü parçada: boş kopyası dosya sanılmasın
                if (file.ForkSize == RecoveredVolume.UnknownFork) throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Recovery.ForkLost"));
                part = items.OpenFork(item);
                if (part is null)
                {
                    _files++;
                    _macOnly.Add(shown);
                    return;
                }
            }
            using var _ = part;
            string final = FreeName(target, item.Name, incomplete: false, part is not null), partial = FreeName(target, item.Name, incomplete: true, part is not null);
            var pending = new Pending(items, item, partial, final, old, [], [], part is not null);
            try
            {
                if (part is null) Fill(file, item, partial, pending, counted: true);
                else
                {
                    // Ana dosya parçası bitene dek "(eksik)" adını taşır; ikisi tek dosya sayılır
                    using (var main = File.OpenHandle(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read)) SetTimes(main, item);
                    try { Fill(part, item, PartOf(partial), pending, counted: item.Stored > 0); } // pencerede listenin boyu parçayı bilmez: ilerleme toplamı aşmasın
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        TryDelete(partial);
                        throw;
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or RecoveryStoppedException)
            {
                _pending.Add(pending); // yarıda kalan dosya raporda eksik görünür
                throw;
            }
            if (item.Hidden) SetTimes(() => File.SetAttributes(partial, File.GetAttributes(partial) | FileAttributes.Hidden));
            if (extra) _extraMac.Add(shown);
            if (pending.Known.Count > 0 || pending.Read.Count > 0)
            {
                _pending.Add(pending);
                Report(RecoveryPhase.Copying);
                _files++;
                return;
            }
            Rename(pending);
            if (part is not null) _macPart.Add(shown);
            if (shared) _shared[(volume, item.Id)] = new Copied(final, part is not null, extra); // en yenisi: eskisinin ad hakkı (NTFS'te 1 024) dolmuş olabilir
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

    /// <summary>Kopyalanmış dosyanın öbür adı: içeriği yeniden yazılmaz. Mac parçası varsa yeni adın yanına da konur.</summary>
    /// <returns>false: hedef bağ tutmuyor; dosya yeniden kopyalanmalı.</returns>
    private bool Link(Copied first, RecoveryItem item, string target, string shown, bool old)
    {
        string final = FreeName(target, item.Name, incomplete: false, first.HasPart);
        if (!CreateHardLinkW(final, first.Path, IntPtr.Zero))
        {
            _names.Remove(Path.GetFileName(final));
            if (first.HasPart) _names.Remove(Path.GetFileName(PartOf(final)));
            return false;
        }
        if (first.HasPart)
        {
            try { if (!CreateHardLinkW(PartOf(final), PartOf(first.Path), IntPtr.Zero)) File.Copy(PartOf(first.Path), PartOf(final)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Parçası konamayan ad boş bir dosyadır: "tamamı okundu" sayılmaz, bırakılmaz
                TryDelete(PartOf(final));
                TryDelete(final);
                RequireTarget(e);
                _files++;
                _macOnly.Add(shown);
                return true;
            }
            _macPart.Add(shown);
        }
        if (first.Extra) _extraMac.Add(shown);
        Finished(shown, old, 0); // içeriği yazılmadı, toplamda da yok
        return true;
    }

    /// <summary>İçeriği <paramref name="path"/>'e yazar; bilinen ve bulunan eksikler <paramref name="pending"/>'e. Yarıda kesilirse kalanı da eksiktir.</summary>
    /// <param name="counted">İçerik ilerlemenin toplamında var.</param>
    private void Fill(IRecoveryFile file, RecoveryItem item, string path, Pending pending, bool counted)
    {
        var (known, read) = (pending.Known, pending.Read);
        _position = 0;
        _inTotal = counted;
        _grid = pending.HasPart ? RecoveredVolume.AppleDoubleHeader : 0;
        foreach (var (start, end) in file.Missing) TolerantDevice.AddHole(known, (long)start, (long)end);
        using var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            var holes = file.Holes;
            if (known.Count + holes.Count > 0) DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero); // tutmazsa eksik yer diskte yer kaplar
            SetLength(handle, file.Length, counted: item.Stored > 0 || item.Size == 0);
            long at = 0;
            // Eksik yer ve gerçek delik yazılmaz (hedefte sıfır okunur); yalnız ilki dosyayı eksik yapar
            foreach (var (start, end) in known.Concat(holes.Select(h => ((long)h.Start, (long)h.End))).OrderBy(x => x.Item1).ToList())
            {
                Transfer(file, handle, at, start, read);
                at = Math.Max(at, end);
            }
            Transfer(file, handle, at, file.Length, read);
            SetTimes(handle, item);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            handle.Dispose();
            TryDelete(path);
            throw;
        }
        catch (Exception e) when (e is OperationCanceledException or RecoveryStoppedException)
        {
            known.RemoveAll(k => k.Start >= _position);
            TolerantDevice.AddHole(read, _position, file.Length);
            throw;
        }
    }

    private static void SetTimes(SafeFileHandle file, RecoveryItem item) =>
        SetTimes(() => File.SetCreationTimeUtc(file, item.Created), () => File.SetLastWriteTimeUtc(file, item.Modified), () => File.SetLastAccessTimeUtc(file, item.Accessed));

    /// <summary>Dosyanın yanındaki Mac parçasının yolu: "._" + ana dosyanın adı (Mac eşini böyle bulur).</summary>
    private static string PartOf(string path) => Path.Combine(Path.GetDirectoryName(path)!, PartPrefix + Path.GetFileName(path));
    private const string PartPrefix = "._";

    /// <summary>Tamamlanan dosya son adını alır: önce parçası, sonra kendisi.</summary>
    private static void Rename(Pending p)
    {
        if (p.HasPart) File.Move(PartOf(p.Path), PartOf(p.FinalPath));
        File.Move(p.Path, p.FinalPath);
    }

    /// <summary>Klasörün simgesi (adı "Icon" + satır başı): veri çatalı hep boştur, kullanıcının dosyası değildir.</summary>
    private static bool IsFolderIcon(string name) => name == Util.WindowsNames.ToWindows("Icon\r");

    /// <summary>
    /// Hedefin tutamadığı boy (NTFS'te 16 TB; .NET <see cref="ArgumentException"/> verir) yalnız o dosyayı düşürür. Sayımda yeri olmayan
    /// (<paramref name="counted"/> değil) inanılmaz boylu dosyada "disk dolu" da öyledir: hedef dolmadı.
    /// </summary>
    private static void SetLength(SafeFileHandle target, long length, bool counted)
    {
        try { RandomAccess.SetLength(target, length); }
        catch (Exception e) when (e is ArgumentException || !counted && e is IOException && (e.HResult & 0xFFFF) == 112)
        {
            throw new IOException(new System.ComponentModel.Win32Exception(223).Message, unchecked((int)0x800700DF)); // ERROR_FILE_TOO_LARGE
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
                long grid = at < _grid ? 0 : _grid;
                int n = (int)Math.Min(at < _grid ? _grid - at : TolerantDevice.Chunk - (at - grid) % TolerantDevice.Chunk, to - at);
                found.Clear();
                TolerantDevice.ReadAround(file.Read, at, buffer.AsSpan(0, n), found, grid: grid);
                WriteAround(target, buffer.AsSpan(0, n), at, found);
                foreach (var hole in found) TolerantDevice.AddHole(holes, hole.Start, hole.End);
                at += n;
                if (_inTotal) _bytes += n;
                Report(RecoveryPhase.Copying);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    /// <summary>Okunan parçayı yazar; <paramref name="holes"/> (sıralı) atlanır.</summary>
    private static void WriteAround(SafeFileHandle target, ReadOnlySpan<byte> data, long at, List<(long Start, long End)> holes)
    {
        long start = at;
        foreach (var hole in holes)
        {
            if (hole.Start > start) RandomAccess.Write(target, data[(int)(start - at)..(int)(hole.Start - at)], start);
            start = hole.End;
        }
        if (at + data.Length > start) RandomAccess.Write(target, data[(int)(start - at)..], start);
    }

    /// <summary>
    /// Kopyanın sonunda, ölmekte olan diskte denenmeden atlanmış yerlere bir tur daha. Dosyalar, aralıkları ve parçaları SONDAN başa: baştan okunsaydı
    /// aynı atlamalar yinelenir, ölü bölgenin arkasındaki sağlam yer yine denenmezdi. Yarıda kesilirse dokunulmamış aralıklar eksik kalır.
    /// </summary>
    private void Retry()
    {
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var p = _pending[i];
            if (p.Read.Count == 0) continue;
            var left = new List<(long Start, long End)>();
            int waiting = p.Read.Count;
            _grid = p.HasPart ? RecoveredVolume.AppleDoubleHeader : 0;
            try
            {
                using var file = !p.HasPart ? p.Items.Open(p.Item) : p.Items.OpenFork(p.Item) ?? throw new ApfsException(ApfsErrorCode.Corrupt, CoreText.T("Recovery.ForkLost"));
                using var handle = File.OpenHandle(p.HasPart ? PartOf(p.Path) : p.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                for (; waiting > 0; waiting--) left.InsertRange(0, TransferFromEnd(file, handle, p.Read[waiting - 1].Start, p.Read[waiting - 1].End));
                SetTimes(() => File.SetLastWriteTimeUtc(handle, p.Item.Modified));
            }
            catch (Exception e) when (e is ApfsException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { RequireTarget(e); }
            finally { _pending[i] = p with { Read = [.. p.Read.Take(waiting), .. left] }; }
        }
    }

    /// <summary>[<paramref name="from"/>, <paramref name="to"/>) aralığını sondan başa kopyalar.</summary>
    /// <returns>Yine okunamayan yerler, sıralı.</returns>
    private List<(long Start, long End)> TransferFromEnd(IRecoveryFile file, SafeFileHandle target, long from, long to)
    {
        var chunks = new List<List<(long Start, long End)>>();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(TolerantDevice.Chunk);
        try
        {
            for (long end = to; end > from;)
            {
                cancel.ThrowIfCancellationRequested();
                long grid = end <= _grid ? 0 : _grid;
                int n = (int)Math.Min((end - 1 - grid) % TolerantDevice.Chunk + 1, end - from);
                end -= n;
                var found = new List<(long Start, long End)>();
                TolerantDevice.ReadAroundFromEnd(file.Read, end, buffer.AsSpan(0, n), found, grid: grid);
                WriteAround(target, buffer.AsSpan(0, n), end, found);
                chunks.Add(found);
                Report(RecoveryPhase.Retrying);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        var holes = new List<(long Start, long End)>();
        for (int i = chunks.Count - 1; i >= 0; i--)
            foreach (var (start, end) in chunks[i]) TolerantDevice.AddHole(holes, start, end);
        return holes;
    }

    /// <summary>Eksik kalan dosyanın son adı ve durumu.</summary>
    private void Close(Pending p)
    {
        // Mac parçasının başlığı içerik değildir: yalnız o yazılabildiyse hiçbir şey okunamamıştır
        long missing = 0, missingContent = 0, size = p.Item.Size, header = p.HasPart ? RecoveredVolume.AppleDoubleHeader : 0;
        foreach (var (start, end) in p.Known.Concat(p.Read))
        {
            missing += end - start;
            missingContent += Math.Max(0, end - Math.Max(start, header));
        }
        string shown = "/" + Path.GetRelativePath(_root, p.FinalPath).Replace('\\', '/');
        try
        {
            if (missing == 0)
            {
                Rename(p);
                if (p.HasPart) _macPart.Add(shown);
                if (p.Old) { _oldCount++; _old.Add(shown); } else { _complete++; _completeList!.WriteLine(shown); }
                return;
            }
            long length = new FileInfo(p.HasPart ? PartOf(p.Path) : p.Path).Length;
            if (p.HasPart) size = length;
            if (missingContent >= length - header)
            {
                if (p.HasPart) File.Delete(PartOf(p.Path));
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

    /// <param name="withPart">Yanına "._ad" da gelecek: ikisine birlikte boş ad seçilir, ayrı ayrı seçilse yanlış dosyayla eşlenirdi.</param>
    /// <summary>Hedefte boş ad: aynı ad alınmışsa (yalnız harf büyüklüğüyle ayrılan adlar) " (2)"; eksik dosyada " (eksik)" uzantıdan önce.</summary>
    private string FreeName(string folder, string name, bool incomplete, bool withPart = false)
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
            string free = Util.TextClamp.Prefix(body, 255 - ext.Length - suffix.Length - (withPart ? PartPrefix.Length : 0)) + suffix + ext;
            if (withPart && _names.Contains(PartPrefix + free) || !_names.Add(free)) continue;
            if (withPart) _names.Add(PartPrefix + free);
            return Path.Combine(folder, free);
        }
    }

    /// <summary>Her biri ayrı: hedefin tutamadığı oluşturma tarihi değiştirme tarihini düşürmesin.</summary>
    private static void SetTimes(params ReadOnlySpan<Action> all)
    {
        // Windows'un gösteremediği tarih (1601 öncesi) ya da hedefin izin vermediği nitelik kopyayı düşürmez
        foreach (var set in all)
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
            if (r.MacOnly > 0) w.WriteLine(WinText.U("Recovery.ReportMacOnly", r.MacOnly));
            if (r.NotWritten > 0) w.WriteLine(WinText.U("Recovery.ReportNotWritten", r.NotWritten));
            if (r.RecordsLost) w.WriteLine(WinText.U("Recovery.ReportRecordsLost"));
            w.WriteLine();
            w.WriteLine(WinText.U("Recovery.ReportWarning"));
            Section(WinText.U("Recovery.ListIncomplete"), _incomplete);
            Section(WinText.U("Recovery.ListUnread"), _unread);
            Section(WinText.U("Recovery.ListMacOnly"), _macOnly);
            Section(WinText.U("Recovery.ListNotWritten"), _notWritten);
            Section(WinText.U("Recovery.ListMacPart"), _macPart);
            Section(WinText.U("Recovery.ListExtraMac"), _extraMac);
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
