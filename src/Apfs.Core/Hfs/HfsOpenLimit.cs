using Apfs.IO;

namespace Apfs.Hfs;

/// <summary>
/// Birim AÇILIRKEN okunabilecek toplam bayt ve süre. Hizmet birimi disk taramasının içinde açar: düşmanca bir günlük ya da kök klasör diskin
/// tamamını okutup taramayı (ve öbür disklerin içerik denetimini) saatlerce tutmasın. Açılış bitince <see cref="Lift"/> sınırı kaldırır.
/// </summary>
internal sealed class HfsOpenLimit(IBlockDevice inner, long maxBytes, TimeSpan maxTime) : IBlockDevice
{
    /// <summary>Sıradan açılış birkaç MB okur; en büyük günlük (<see cref="HfsJournal.MaxJournalBytes"/>) bir kez okunabilsin.</summary>
    public const long DefaultBytes = 2L << 30;
    /// <summary>Uyuyan diskin dönmeye başlaması ve yavaş USB için pay.</summary>
    public static readonly TimeSpan DefaultTime = TimeSpan.FromSeconds(60);

    private readonly long _until = Environment.TickCount64 + (long)maxTime.TotalMilliseconds;
    private long _left = maxBytes;
    private volatile bool _lifted;

    public long Length => inner.Length;
    public int SectorSize => inner.SectorSize;
    public void Lift() => _lifted = true;

    public void Read(long offset, Span<byte> buffer)
    {
        if (!_lifted)
        {
            if ((_left -= buffer.Length) < 0) throw ApfsException.Corrupt(CoreText.T("Hfs.OpenLimit"));
            // Yavaş disk bozuk değildir: okuma hatası sayılır, hizmet aralıklarla yeniden dener
            if (Environment.TickCount64 > _until) throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Hfs.OpenTimeout"));
        }
        inner.Read(offset, buffer);
    }

    public void Dispose() => inner.Dispose();
}
