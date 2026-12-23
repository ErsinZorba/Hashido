using Apfs.IO;
using Apfs.Volume;

namespace Apfs.Hfs;

/// <summary>
/// Bir çatalın (dosya verisi, kaynak çatalı, B-ağacı dosyası, öznitelik) içeriği: birim içindeki parçalar sırayla. İş parçacığı güvenli
/// (durum tutmaz). HFS+'ta seyrek dosya yoktur: parçaların kapladığından uzun boy bozuktur ve kurulurken reddedilir. Kurtarmada yeri
/// bilinmeyen parça <see cref="MissingBlock"/>'tan başlar; orayı okumak hata verir.
/// </summary>
internal sealed class HfsFork : IDataReader
{
    /// <summary>Kaydı kayıp parçanın başlangıç bloğu (yalnız kurtarma).</summary>
    internal const uint MissingBlock = uint.MaxValue;

    private readonly IBlockDevice _volume;
    private readonly HfsExtent[] _extents;
    private readonly long[] _starts; // parçanın çatal içindeki bayt konumu
    private readonly uint _blockSize;

    /// <param name="extents">Çatalın bütün parçaları (taşanlar dahil), sıralı. Dizi paylaşılabilir; değiştirilmez.</param>
    public HfsFork(IBlockDevice volume, HfsVolumeHeader header, HfsExtent[] extents, ulong logicalSize)
    {
        _volume = volume;
        _extents = extents;
        _blockSize = header.BlockSize;
        _starts = new long[extents.Length];
        long at = 0;
        for (int i = 0; i < extents.Length; i++)
        {
            var e = extents[i];
            if (e.StartBlock != MissingBlock && (ulong)e.StartBlock + e.BlockCount > header.TotalBlocks)
                throw ApfsException.Corrupt(CoreText.T("Hfs.ExtentOutsideVolume", e.StartBlock, e.BlockCount));
            _starts[i] = at;
            long length = (long)e.BlockCount * _blockSize; // birimin boyu long'a sığar (başlık denetler)
            at = at <= long.MaxValue - length ? at + length : long.MaxValue;
            if (at / _blockSize > uint.MaxValue) throw ApfsException.Corrupt(CoreText.T("Hfs.ForkSize", logicalSize, at));
        }
        if (logicalSize > (ulong)at) throw ApfsException.Corrupt(CoreText.T("Hfs.ForkSize", logicalSize, at));
        Length = logicalSize;
    }

    public ulong Length { get; }

    public int Read(ulong offset, Span<byte> buffer)
    {
        if (offset >= Length) return 0;
        int toRead = (int)Math.Min((ulong)buffer.Length, Length - offset);
        int i = Array.BinarySearch(_starts, (long)offset);
        if (i < 0) i = ~i - 1;
        int done = 0;
        while (done < toRead)
        {
            long within = (long)offset + done - _starts[i];
            var e = _extents[i];
            int n = (int)Math.Min(toRead - done, (long)e.BlockCount * _blockSize - within);
            long at = (long)e.StartBlock * _blockSize + within;
            if (e.StartBlock == MissingBlock || at > _volume.Length - n) throw ApfsException.Corrupt(CoreText.T("Hfs.ExtentOutsideVolume", e.StartBlock, e.BlockCount));
            _volume.Read(at, buffer.Slice(done, n));
            done += n;
            i++;
        }
        return toRead;
    }

    /// <summary>Yeri bilinmeyen parçaların çatal içindeki yerleri (kurtarma).</summary>
    public List<(ulong Start, ulong End)> Missing()
    {
        var list = new List<(ulong, ulong)>();
        for (int i = 0; i < _extents.Length; i++)
            if (_extents[i].StartBlock == MissingBlock && (ulong)_starts[i] < Length)
                list.Add(((ulong)_starts[i], Math.Min(Length, (ulong)_starts[i] + (ulong)_extents[i].BlockCount * _blockSize)));
        return list;
    }

    /// <summary><paramref name="offset"/>'ten tam <paramref name="buffer"/> kadar okur; çatalın dışıysa bozuk.</summary>
    public void ReadExactly(ulong offset, Span<byte> buffer)
    {
        if (Read(offset, buffer) != buffer.Length) throw ApfsException.Corrupt(CoreText.T("Hfs.ForkSize", offset + (ulong)buffer.Length, Length));
    }
}
