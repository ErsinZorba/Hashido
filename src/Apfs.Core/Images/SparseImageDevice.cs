using Apfs.IO;
using Apfs.Util;

namespace Apfs.Images;

/// <summary>
/// Büyüyen tek dosyalı Mac görüntüsü (.sparseimage): 4 KiB'lık başlık + bantlar; dizindeki i. sayı dosyadaki i. bandın diskte kaçıncı bant
/// olduğunu söyler (1'den; 0 = boş yer). İlk dizin 1008 bandı anlatır; dolunca bantların ardına ikinci bir dizin bloğu, onun ardına yeni bantlar gelir.
/// Dosyada olmayan bant hiç yazılmamıştır: sıfır.
/// </summary>
/// <remarks>
/// Belgelerde yalnız ilk başlık var; devam eden dizin macOS 27.3'ün 1208 bantlı görüntüsünden çözüldü: imza (4), sıfır (4), dizin sırası (4), …, 56. bayttan
/// sonra numaralar. O örnekte ikinci dizin dolu değil: kaç bant tuttuğu (1008 mi, blok sonuna dek 1010 mu) üçüncü dizinin imzasının durduğu yerden anlaşılır.
/// </remarks>
internal sealed class SparseImageDevice : IBlockDevice
{
    private const int HeaderSize = 4096, FirstArray = 64, NextArray = 56, FirstCount = 1008;
    private const uint MinBandSectors = 8, MaxBandSectors = 1 << 24;

    private readonly IBlockDevice _file;
    private readonly long _bandSize;
    /// <summary>Diskteki bant → dosyadaki yeri.</summary>
    private readonly Dictionary<uint, long> _bands = [];
    /// <summary>Dizin bloklarının dosyadaki yerleri (ilki başlık).</summary>
    private readonly List<long> _indexes = [0];

    public long Length { get; }
    public int SectorSize => 512;

    public static bool IsHeader(ReadOnlySpan<byte> head) => head.StartsWith("sprs"u8);

    /// <summary>Başarılıysa dosya bu aygıtındır.</summary>
    public SparseImageDevice(IBlockDevice file)
    {
        _file = file;
        var header = new byte[HeaderSize];
        file.Read(0, header);
        uint bandSectors = Be.U32(header, 8);
        // Boy iki yerde: 32 bit (16) ve 64 bit (28); 2 TB'tan büyüğü yalnız ikincisine sığar
        ulong sectors = Be.U64(header, 28);
        if (sectors == 0) sectors = Be.U32(header, 16);
        if (bandSectors is < MinBandSectors or > MaxBandSectors || sectors == 0 || sectors > long.MaxValue / 512) throw Corrupt("header");
        _bandSize = bandSectors * 512L;
        Length = (long)sectors * 512;
        ulong bandCount = (sectors + bandSectors - 1) / bandSectors;

        long next = (long)Math.Min(Be.U64(header, 20), long.MaxValue);
        long at = AddBands(header, FirstArray, FirstCount, 0, bandCount);
        if (next != 0 && next != at) throw Corrupt("next index");
        // Başlık başka dizin yok diyor ama bantların ardında veri var: sıfır diye okumaktansa ret
        if (next == 0 && file.Length > at) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Image.SparseIndex"));
        // Sonraki dizin, öncekinin bantları dolunca hemen ardına yazılır
        for (uint number = 1; next != 0; number++)
        {
            if (!TryReadIndex(at, number, header)) throw Corrupt("next index");
            _indexes.Add(at);
            int count = (HeaderSize - NextArray) / 4;
            long shorter = at + HeaderSize + FirstCount * _bandSize;
            next = 0;
            if (TryReadIndex(at + HeaderSize + count * _bandSize, number + 1, null)) next = at + HeaderSize + count * _bandSize;
            else if (!header.AsSpan(NextArray + FirstCount * 4).ContainsAnyExcept((byte)0) && TryReadIndex(shorter, number + 1, null)) (count, next) = (FirstCount, shorter);
            AddBands(header, NextArray, count, at, bandCount);
            // Dizinin anlattığından öte veri varsa devamını tanımıyoruz: eksik okumaktansa ret
            if (next == 0 && file.Length > at + HeaderSize + count * _bandSize) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Image.SparseIndex"));
            at = next;
        }
    }

    /// <summary>Bir dizinin bantlarını ekler; dizinin bantlarından sonraki ilk konumu döndürür.</summary>
    private long AddBands(byte[] index, int array, int count, long start, ulong bandCount)
    {
        for (int i = 0; i < count; i++)
        {
            uint band = Be.U32(index, array + i * 4);
            if (band == 0) continue;
            long at = start + HeaderSize + i * _bandSize;
            if (band > bandCount || !_bands.TryAdd(band - 1, at)) throw Corrupt("band");
            if (at + Math.Min(_bandSize, Length - (band - 1) * _bandSize) > _file.Length) throw Corrupt("file is shorter than its index");
        }
        return start + HeaderSize + count * _bandSize;
    }

    private bool TryReadIndex(long at, uint number, byte[]? index)
    {
        if (at > _file.Length - HeaderSize) return false;
        index ??= new byte[HeaderSize];
        _file.Read(at, index);
        return IsHeader(index) && Be.U32(index, 8) == number;
    }

    /// <summary>Dizinlerin o anki hâli: Mac yeni bant eklediyse değişmiştir (bellekteki dizin eski kalır, görüntü yeniden açılmalı).</summary>
    public void AppendIndexes(System.Security.Cryptography.IncrementalHash hash)
    {
        var index = new byte[HeaderSize];
        foreach (long at in _indexes)
        {
            _file.Read(at, index);
            hash.AppendData(index);
        }
    }

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > Length - buffer.Length)
            throw ApfsException.Corrupt(CoreText.T("Io.ReadOutsideDevice", offset, buffer.Length));
        while (!buffer.IsEmpty)
        {
            long inside = offset % _bandSize;
            var part = buffer[..(int)Math.Min(buffer.Length, _bandSize - inside)];
            if (_bands.TryGetValue((uint)(offset / _bandSize), out long at)) _file.Read(at + inside, part);
            else part.Clear();
            offset += part.Length;
            buffer = buffer[part.Length..];
        }
    }

    private static ApfsException Corrupt(string what) => ApfsException.Corrupt(CoreText.T("Image.SparseInvalid", what));

    public void Dispose() => _file.Dispose();
}
