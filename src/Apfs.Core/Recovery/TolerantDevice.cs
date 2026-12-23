using Apfs.IO;

namespace Apfs.Recovery;

/// <summary>Kurtarma sürdürülemiyor (disk çekildi): kurtarma motorunun "bozuk blok" yakalayıcılarına düşmesin diye <see cref="ApfsException"/> değil.</summary>
public sealed class RecoveryStoppedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Kurtarmanın evresi ve ilerlemesi (bayt).</summary>
public enum RecoveryPhase { Searching, ReadingFolders, Scanning, Copying, Retrying }

public readonly record struct RecoveryProgress(RecoveryPhase Phase, long Done, long Total);

/// <summary>
/// Hasarlı diskin üstündeki salt okunur görünüm (1.9.8). Okunamayan yer bir kez denenip hatırlanır: ölmekte olan diskte aynı kötü sektör
/// her soruluşta saniyeler sürerdi. Toplu okumada (<see cref="Bulk"/>: dosya verisi, tarama) art arda hata sürdükçe büyüyen aralıklar
/// denenmeden atlanır; <see cref="RetrySkipped"/> sonda onlara bir tur daha şans verir. O tur SONDAN BAŞA okunur
/// (<see cref="ReadAroundFromEnd"/>): ilk tur ölü bölgenin önüne, sonuncusu arkasına dek her yeri okur. Üstveri okumaları hiç atlanmaz. İş
/// parçacığı güvenli.
/// </summary>
public sealed class TolerantDevice(IBlockDevice inner, bool ownsInner = false, CancellationToken cancel = default) : IBlockDevice
{
    /// <summary>Hata aranan en küçük parça; toplu okumanın boyu.</summary>
    public const int Step = 4096, Chunk = 1 << 20;

    /// <summary>Son kötü parçaya bu kadar yakın okuma aynı bölge sayılır (parçalı dosya bölgeyi aralıklı okur).</summary>
    private const long NearBytes = 64 << 10;

    /// <summary>Art arda bu kadar kötü parçadan sonra atlama başlar; her yeni hatada ikiye katlanır.</summary>
    private const int FailuresBeforeSkip = 8;
    private const long FirstSkip = 64 << 10, LargestSkip = 16 << 20;

    // Bu hatalarda diskin kendisi yok: her okuma aynı hatayı verir (55, 433: aygıt yok, 1167: bağlı değil)
    private static bool IsGone(ApfsException e) => e.NativeError is 55 or 433 or 1167 || e.InnerException is ObjectDisposedException;

    [ThreadStatic] private static int t_bulk;

    private readonly Lock _lock = new();
    private readonly Intervals _bad = new(), _skipped = new();
    private int _run;            // art arda kötü parça
    private long _runStart, _runEnd; // bölgenin, iki yönde de atlanan yer dahil, başı ve sonu (yalnız _run > 0 iken)
    private long _bytesRead;

    public long Length => inner.Length;
    public int SectorSize => inner.SectorSize;

    /// <summary>Denenip okunamayan bayt.</summary>
    public long BadBytes { get { lock (_lock) return _bad.Total; } }
    /// <summary>Denenmeden atlanan bayt (<see cref="RetrySkipped"/> sıfırlar).</summary>
    public long SkippedBytes { get { lock (_lock) return _skipped.Total; } }
    public long BytesRead => Interlocked.Read(ref _bytesRead);

    /// <summary>Bu iş parçacığında, bırakılana dek, okumalar topludur (kötü bölge atlanabilir).</summary>
    public static IDisposable Bulk()
    {
        t_bulk++;
        return new BulkScope();
    }

    private sealed class BulkScope : IDisposable
    {
        public void Dispose() => t_bulk--;
    }

    /// <summary>Atlanan yerler yeniden okunabilir olur (denenip okunamayanlar değil). Atlanan yer yoksa false.</summary>
    public bool RetrySkipped()
    {
        lock (_lock)
        {
            if (_skipped.Total == 0) return false;
            _skipped.Clear();
            _run = 0;
            return true;
        }
    }

    public void Read(long offset, Span<byte> buffer)
    {
        cancel.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return;
        long end = offset + buffer.Length;
        lock (_lock)
            if (_bad.Intersects(offset, end) || t_bulk > 0 && _skipped.Intersects(offset, end)) throw Unreadable(offset);
        try
        {
            inner.Read(offset, buffer);
            Interlocked.Add(ref _bytesRead, buffer.Length);
            if (t_bulk > 0) lock (_lock) if (IsAfterRun(offset) || IsBeforeRun(end)) _run = 0;
        }
        catch (ApfsException e) when (e.Code is ApfsErrorCode.IoError)
        {
            if (IsGone(e)) throw new RecoveryStoppedException(e.Message, e);
            // Yalnız en çok bir parçalık okuma nerenin kötü olduğunu söyler; büyüğünde çağıran parçalara iner. Bölüm 4 KB'a hizalı başlamayabilir
            if (buffer.Length <= Step) Remember(offset / SectorSize * SectorSize, Math.Min(Length, (end + SectorSize - 1) / SectorSize * SectorSize));
            throw;
        }
    }

    private void Remember(long start, long end)
    {
        lock (_lock)
        {
            _bad.Add(start, end);
            if (t_bulk == 0) return;
            // Okuma sondan başa ilerliyorsa bölge öne doğru büyür, atlama da öne doğrudur
            bool backwards = IsBeforeRun(end);
            if (backwards) (_run, _runStart) = (_run + 1, start);
            else if (IsAfterRun(start)) (_run, _runEnd) = (_run + 1, end);
            else (_run, _runStart, _runEnd) = (1, start, end);
            if (_run < FailuresBeforeSkip) return;
            long skip = Math.Min(LargestSkip, FirstSkip << Math.Min(_run - FailuresBeforeSkip, 10));
            if (backwards)
            {
                _runStart = Math.Max(0, start - skip);
                if (_runStart < start) _skipped.Add(_runStart, start);
                return;
            }
            _runEnd = Math.Min(Length, end + skip);
            if (_runEnd > end) _skipped.Add(end, _runEnd);
        }
    }

    private bool IsAfterRun(long start) => _run > 0 && start >= _runEnd && start - _runEnd <= NearBytes;
    private bool IsBeforeRun(long end) => _run > 0 && end <= _runStart && _runStart - end <= NearBytes;

    private static ApfsException Unreadable(long offset) => new(ApfsErrorCode.IoError, CoreText.T("Recovery.Unreadable", offset));

    public void Dispose()
    {
        if (ownsInner) inner.Dispose();
    }

    /// <summary>Bir kaynağın <paramref name="offset"/>'inden tam <paramref name="buffer"/> kadar okuyan işlev.</summary>
    public delegate void ReadAt(long offset, Span<byte> buffer);

    /// <summary>
    /// Okunabilen her yeri okur: önce bütünü, olmazsa <paramref name="step"/>'e hizalı parçalar. Okunamayan yer sıfırlanır ve
    /// <paramref name="holes"/>'a eklenir (bitişikler birleşir).
    /// </summary>
    /// <param name="grid">Parçaların hizalandığı yer: kaynağın önünde diskte olmayan bir başlık varsa boyu (yoksa bir kötü blok iki parçayı düşürürdü).</param>
    public static void ReadAround(ReadAt read, long offset, Span<byte> buffer, List<(long Start, long End)> holes, int step = Step, long grid = 0)
    {
        try
        {
            read(offset, buffer);
            return;
        }
        catch (ApfsException) { }
        for (int done = 0; done < buffer.Length;)
        {
            int n = (int)Math.Min(buffer.Length - done, step - (offset - grid + done) % step);
            var part = buffer.Slice(done, n);
            // Bütünü zaten tek parçaysa yeniden denenmez
            bool ok = false;
            if (n < buffer.Length)
                try { read(offset + done, part); ok = true; }
                catch (ApfsException) { }
            if (!ok)
            {
                part.Clear();
                AddHole(holes, offset + done, offset + done + n);
            }
            done += n;
        }
    }

    /// <summary>
    /// <see cref="ReadAround"/> gibi, parçalar SONDAN başa: ölü bölgenin arkasındaki sağlam yer, bölgeye varmadan okunur. Eksikler yine artan sırada eklenir.
    /// </summary>
    public static void ReadAroundFromEnd(ReadAt read, long offset, Span<byte> buffer, List<(long Start, long End)> holes, int step = Step, long grid = 0)
    {
        try
        {
            read(offset, buffer);
            return;
        }
        catch (ApfsException) { }
        var bad = new List<(long Start, long End)>();
        for (int end = buffer.Length; end > 0;)
        {
            int n = (int)Math.Min(end, (offset - grid + end - 1) % step + 1);
            var part = buffer.Slice(end - n, n);
            bool ok = false;
            if (n < buffer.Length)
                try { read(offset + end - n, part); ok = true; }
                catch (ApfsException) { }
            if (!ok)
            {
                part.Clear();
                bad.Add((offset + end - n, offset + end));
            }
            end -= n;
        }
        for (int i = bad.Count - 1; i >= 0; i--) AddHole(holes, bad[i].Start, bad[i].End);
    }

    public static void AddHole(List<(long Start, long End)> holes, long start, long end)
    {
        if (holes.Count > 0 && holes[^1].End == start) holes[^1] = (holes[^1].Start, end);
        else holes.Add((start, end));
    }

    /// <summary>Çakışmasız, sıralı aralıklar.</summary>
    private sealed class Intervals
    {
        private readonly List<(long Start, long End)> _list = [];
        public long Total { get; private set; }

        /// <summary>Sonu <paramref name="offset"/>'ten büyük ilk aralık.</summary>
        private int IndexAfter(long offset)
        {
            int lo = 0, hi = _list.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (_list[mid].End > offset) hi = mid; else lo = mid + 1;
            }
            return lo;
        }

        public bool Intersects(long start, long end) => IndexAfter(start) is var i && i < _list.Count && _list[i].Start < end;

        public void Add(long start, long end)
        {
            int i = IndexAfter(start - 1), n = 0;
            while (i + n < _list.Count && _list[i + n].Start <= end)
            {
                start = Math.Min(start, _list[i + n].Start);
                end = Math.Max(end, _list[i + n].End);
                Total -= _list[i + n].End - _list[i + n].Start;
                n++;
            }
            _list.RemoveRange(i, n);
            _list.Insert(i, (start, end));
            Total += end - start;
        }

        public void Clear()
        {
            _list.Clear();
            Total = 0;
        }
    }
}
