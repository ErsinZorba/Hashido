using System.Security.Cryptography;
using Apfs.Container;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Partitions;

namespace Apfs.Images;

/// <summary>
/// Açıkken değişebilen görüntü (1.9.8): Mac aynı paketi (ör. ağ diskindeki Time Machine yedeğini) o sırada yazıyor olabilir. İçeriğin kimliği
/// açılışta alınır; okumalar sürerken en çok <see cref="CheckInterval"/>'da bir, okunan veri GERİ VERİLMEDEN ÖNCE yeniden bakılır. Değiştiyse o
/// okuma ve sonrakiler hata alır (eski kayıtla yeni blok karışmasın), <see cref="Changed"/> bir kez gelir; görüntüyü yeniden açmak çağıranındır.
/// </summary>
/// <remarks>
/// Kimlik: dosyanın kendi izi (<see cref="ImageSource.Refresh"/>), her bölümün ilk 4 KiB'ı ve APFS'te sıradaki checkpoint'in yazılacağı blok. Bütün halkayı
/// okumak gerekmez: APFS bir sonraki kaydı hep oraya yazar, o blok değişmeden xid artamaz.
/// </remarks>
public sealed class WatchedImage(ImageSource source) : IBlockDevice
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    private const int HeadSize = 4096, HalfWrittenRetries = 3;

    private readonly Lock _lock = new();
    private readonly List<(long Offset, int Length)> _regions = [];
    private byte[]? _identity;
    private long _lastCheck;
    private volatile bool _changed;

    public long Length => source.Device.Length;
    public int SectorSize => source.Device.SectorSize;

    /// <inheritdoc cref="ImageSource.MayChange"/>
    public bool MayChange => source.MayChange;

    /// <summary>İçerik açıldığından beri değişti; bundan sonra hiçbir okuma veri vermez.</summary>
    public bool IsChanged => _changed;

    /// <summary>İçeriğin değiştiği anlaşıldı (bir kez, okuyan iş parçacığında: sürücü burada ayrılmaz).</summary>
    public event Action? Changed;

    /// <summary>
    /// Bölümleri açılmış görüntüyü izlemeye başlar. <paramref name="newest"/> açılan kapsayıcılardır; kimlik alındıktan sonra her biri yeniden
    /// aranır: açılışla kimlik arasında yazılmış bir kayıt varsa false (görüntü baştan açılmalı).
    /// </summary>
    public bool Watch(DiskSurvey survey, IEnumerable<(ApfsPartition Partition, ApfsContainer Container)> newest)
    {
        var containers = newest.ToList();
        lock (_lock)
        {
            _regions.Clear();
            foreach (var (offset, length) in survey.Apfs.Select(p => (p.Offset, p.Length)).Concat(survey.Hfs.Select(p => (p.Offset, p.Length))))
                _regions.Add((offset, (int)Math.Min(HeadSize, length)));
            foreach (var (p, c) in containers)
                if ((c.Superblock.XpDescBlocks & ApfsConstants.XpDescBlocksNonContiguous) == 0 && c.Superblock.XpDescBlocks > 0)
                    _regions.Add((p.Offset + (long)Checkpoint.DescBlock(c.Superblock, c.Superblock.XpDescNext) * c.BlockSize, (int)c.BlockSize));
            _regions.RemoveAll(r => r.Offset < 0 || r.Offset > Length - r.Length);
            _identity = Identity();
            _lastCheck = Environment.TickCount64;
        }
        foreach (var (p, c) in containers)
        {
            var again = ApfsContainer.Open(new OffsetDevice(source.Device, p.Offset, p.Length, ownsInner: false));
            if (again.Xid != c.Xid) return false;
        }
        return true;
    }

    private byte[] Identity()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        source.Refresh(hash);
        foreach (var (offset, length) in _regions)
        {
            var data = new byte[length];
            source.Device.Read(offset, data);
            hash.AppendData(data);
        }
        return hash.GetHashAndReset();
    }

    /// <summary>İçeriğe hemen yeniden bakar. Bakılamıyorsa (ağ koptu) okuma hatası yukarı gider; "değişti" sayılmaz.</summary>
    /// <returns>İçerik değişmiş.</returns>
    public bool Check() => Check(force: true);

    private bool Check(bool force)
    {
        lock (_lock)
        {
            if (_changed || _identity is null) return _changed;
            if (!force && Environment.TickCount64 - _lastCheck < CheckInterval.TotalMilliseconds) return false;
            bool same;
            try { same = Identity().AsSpan().SequenceEqual(_identity); }
            catch (ApfsException e) when (e.Code is ApfsErrorCode.Corrupt) { same = false; } // kimliğin durduğu yer yarım yazılmış
            _lastCheck = Environment.TickCount64;
            if (same) return false;
            _changed = true;
        }
        Changed?.Invoke();
        return true;
    }

    public void Read(long offset, Span<byte> buffer)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (_changed) throw ChangedError();
            try { source.Device.Read(offset, buffer); break; }
            // Mac şifreli bandı o sırada yazıyor: son blok yarım. Birazdan tamamlanır ya da içerik değişmiş çıkar
            catch (ApfsException e) when (e.Code == ApfsErrorCode.Corrupt && MayChange && attempt < HalfWrittenRetries && offset >= 0 && offset <= Length - buffer.Length)
            {
                if (Check(force: true)) throw ChangedError();
                Thread.Sleep(100 << attempt);
            }
            // Ağ bağlantısı kopup gelmiş olabilir: bakış dosyaları yeniden açar, okuma bir kez daha denenir
            catch (ApfsException e) when (e.Code == ApfsErrorCode.IoError && MayChange && attempt == 0)
            {
                if (Check(force: true)) throw ChangedError();
            }
        }
        if (Check(force: false) || _changed) throw ChangedError();
    }

    /// <summary>
    /// Yolda şimdi duran görüntü açık olanla aynı ve okunuyor. Dosya yerinde ama açık tutamak ölüyse (disk çekilip takıldı) false: yeniden açılınca okunur.
    /// </summary>
    /// <exception cref="ApfsException">Yoldaki dosya açılamadı; açık tutamağın okuyup okumadığını <see cref="Check()"/> söyler.</exception>
    public bool IsCurrent()
    {
        if (source.IsFileAtPath is not { } isFileAtPath) return !Check(); // paket: bakış dosyaları yoldan yeniden açar
        if (!isFileAtPath()) return false;
        try { return !Check(); }
        catch (ApfsException) { return false; }
    }

    private static ApfsException ChangedError() => new(ApfsErrorCode.IoError, CoreText.T("Image.Changed"));

    public void Dispose() => source.Device.Dispose();
}
