using System.Buffers.Binary;
using Apfs.IO;
using Apfs.Util;

namespace Apfs.Hfs;

/// <summary>
/// HFS+ günlüğü (Apple TN1150 "Journal"; davranış Apple'ın kendi uygulamasınınki). Mac'ten güvenle çıkarılmadan çekilen diskte son üstveri
/// değişiklikleri yalnız günlüktedir. Onları diske değil BELLEKTE uygularız: <see cref="Apply"/> aygıtın önüne "bu bayt aralığını günlükten
/// oku" haritası koyar; diske hiçbir şey yazılmaz. Harita yalnız konum tutar, içerik gerekince günlükten okunur.
/// </summary>
internal static class HfsJournal
{
    private const uint HeaderMagic = 0x4A4E4C78, EndianMagic = 0x12345678; // 'JNLx'
    private const uint InfoInFileSystem = 1, InfoNeedsInit = 4;
    private const int HeaderChecksumSize = 44, ListHeaderSize = 32, BlockInfoSize = 16;
    private const uint ListCheckBlocks = 1, ListFirst = 2;
    /// <summary>En çok bu kadar blok kaydı uygulanır (sıradan günlükte binlerce; bozuk günlük belleği şişirmesin).</summary>
    private const int MaxBlocks = 1_000_000;
    /// <summary>En büyük günlük (macOS'un açtığı 8 MB – 512 MB): bozuk boy, sağlama için diskin tamamını okutmasın.</summary>
    internal const long MaxJournalBytes = 1L << 30;
    /// <summary>Günlükteki tek bloğun üst sınırı (B-ağacı düğümü en çok 32 KiB).</summary>
    private const int MaxBlockSize = 16 << 20;

    /// <summary>
    /// Günlük uygulanması gerekiyorsa aygıtın üstüne bindirme koyar; gerekmiyorsa aynı aygıtı döndürür. Okunamayan günlük birimi kapatmaz:
    /// <paramref name="warning"/> dolar, birim olduğu gibi okunur. <paramref name="status"/>: kısa durum (none, clean, stale, applied, …).
    /// </summary>
    /// <param name="partition">Günlükteki konumların göreli olduğu aygıt (bölüm).</param>
    /// <param name="volumeOffset">Birimin bölümdeki yeri (sarmalayıcı yoksa 0).</param>
    public static IBlockDevice Apply(IBlockDevice partition, long volumeOffset, HfsVolumeHeader header, out string status, out string? warning) =>
        Apply(partition, volumeOffset, header, trustMounter: true, out status, out warning, out _);

    /// <param name="trustMounter">false: birimi en son kimin bağladığına bakılmaz (kurtarma: başlık yedekten, o alan eski olabilir).</param>
    /// <param name="cutShort">Günlük, başlıkta yazan bitişinden önce koptu: son değişikliklerin bir kısmı uygulanamadı.</param>
    internal static IBlockDevice Apply(IBlockDevice partition, long volumeOffset, HfsVolumeHeader header, bool trustMounter, out string status, out string? warning, out bool cutShort)
    {
        cutShort = false;
        warning = null;
        status = "none";
        if (!header.IsJournaled) return partition;
        // Birimi en son günlük tutmayan bir uygulama bağladıysa (ör. Linux) günlük BAYATTIR: uygulamak yeni yapının üstüne eskisini bindirirdi
        status = "stale";
        if (trustMounter && header.LastMountedVersion != HfsVolumeHeader.JournaledMountVersion) return partition;
        try
        {
            var info = new byte[52];
            partition.Read(checked(volumeOffset + (long)header.JournalInfoBlock * header.BlockSize), info);
            uint flags = Be.U32(info, 0);
            status = "clean";
            if ((flags & InfoNeedsInit) != 0) return partition;
            if ((flags & InfoInFileSystem) == 0)
            {
                status = "external";
                warning = CoreText.T("Hfs.JournalExternal");
                return partition;
            }
            long offset = checked(volumeOffset + (long)Be.U64(info, 36)), size = checked((long)Be.U64(info, 44));
            var overlay = new Reader(partition, offset, size).Replay(out cutShort);
            if (overlay is null) return partition;
            status = "applied";
            return overlay;
        }
        catch (Exception e) when (e is ApfsException or OverflowException)
        {
            status = "unreadable";
            warning = CoreText.T("Hfs.JournalUnreadable", e.Message);
            return partition;
        }
    }

    /// <summary>Apple'ın sağlaması (calc_checksum).</summary>
    internal static uint Checksum(ReadOnlySpan<byte> s)
    {
        uint c = 0;
        foreach (byte b in s) c = (c << 8) ^ (c + b);
        return ~c;
    }

    private sealed class Reader
    {
        private readonly IBlockDevice _device;
        private readonly long _base, _size, _headerSize, _end;
        private readonly int _listSize;
        private readonly bool _big;
        private long _start;

        public Reader(IBlockDevice device, long offset, long size)
        {
            _device = device;
            _base = offset;
            if (offset < 0 || size is < 1024 or > MaxJournalBytes || offset > device.Length - size) throw Bad("location");
            var h = new byte[HeaderChecksumSize];
            device.Read(offset, h);
            _big = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4)) == EndianMagic;
            if (U32(h, 0) != HeaderMagic || U32(h, 4) != EndianMagic) throw Bad("header");
            uint checksum = U32(h, 36);
            h.AsSpan(36, 4).Clear();
            if (Checksum(h) != checksum) throw Bad("header checksum");
            _start = (long)U64(h, 8);
            _end = (long)U64(h, 16);
            _size = (long)U64(h, 24);
            _listSize = (int)U32(h, 32);
            _headerSize = U32(h, 40);
            if (_size > size || _headerSize is < 512 or > 65536 || _headerSize >= _size || _headerSize % 512 != 0
                || _listSize is < 512 or > 1 << 20 || _listSize > _size - _headerSize) throw Bad("header");
            if (_start == _size) _start = _headerSize;
            if (_end == _size) _end = _headerSize;
            if (_start < _headerSize || _start >= _size || _end < _headerSize || _end >= _size) throw Bad("header");
        }

        private static ApfsException Bad(string what) => ApfsException.Corrupt(CoreText.T("Hfs.Journal", what));
        private uint U32(ReadOnlySpan<byte> s, int o) => _big ? Be.U32(s, o) : Bin.U32(s, o);
        private ulong U64(ReadOnlySpan<byte> s, int o) => _big ? Be.U64(s, o) : Bin.U64(s, o);
        private ushort U16(ReadOnlySpan<byte> s, int o) => _big ? Be.U16(s, o) : Bin.U16(s, o);

        /// <summary>Halkada okur: sondan taşan kısım günlük başlığının ardından sürer.</summary>
        private void ReadRing(long at, Span<byte> buffer)
        {
            foreach (var (pos, length) in Pieces(at, buffer.Length))
            {
                _device.Read(_base + pos, buffer[..(int)length]);
                buffer = buffer[(int)length..];
            }
        }

        private IEnumerable<(long Position, long Length)> Pieces(long at, long length)
        {
            long first = Math.Min(length, _size - at);
            yield return (at, first);
            if (length > first) yield return (_headerSize, length - first);
        }

        private long Advance(long at, long by) => at + by >= _size ? _headerSize + (at + by - _size) : at + by;

        /// <summary>
        /// Başlangıçtan bitişe (ve sıra numarası ile sağlama tuttuğu sürece bitişten sonrasına: çekilen diskte son işlemler orada kalabilir)
        /// blok listelerini toplar. Bozuk listede durulur; önceki İŞLEMLER geçerli. İşlem birkaç liste olabilir (ilki <see cref="ListFirst"/> işaretli):
        /// sonrakinin içeriği yarımsa işlemin baştaki listeleri de atılır (Apple gibi), yoksa katalogun yarısı yeni yarısı eski olurdu.
        /// ⚠️ Listenin BAŞLIĞI bozuksa öncekiler kalır: hangi işleme ait olduğu bilinemez. Uygulanacak bir şey yoksa null.
        /// </summary>
        /// <param name="cutShort">Başlıktaki bitişe varılamadı.</param>
        public HfsOverlayDevice? Replay(out bool cutShort)
        {
            cutShort = false;
            if (_start == _end) return null;
            var writes = new List<HfsOverlayDevice.Write>();
            var list = new byte[_listSize];
            long at = _start, consumed = 0;
            uint lastSequence = 0;
            int transaction = 0; // sürmekte olan işlemin ilk yazması
            bool firstSeen = false;
            bool past = false; // başlıktaki bitişin ötesi
            while (true)
            {
                if (at == _end) past = true;
                ReadRing(at, list);
                uint checksum = U32(list, 8);
                list.AsSpan(8, 4).Clear();
                if (Checksum(list.AsSpan(0, ListHeaderSize)) != checksum) break;
                int max = U16(list, 0), count = U16(list, 2);
                long used = U32(list, 4);
                uint flags = U32(list, 12), sequence = U32(list, ListHeaderSize - 4);
                if (lastSequence != 0 && sequence != 0 && sequence != lastSequence && sequence != lastSequence + 1) break;
                if (past && sequence == 0) break; // sıra numarası tutmayan eski günlükte bitişin ötesine güvenilmez
                lastSequence = sequence;
                if (count == 0 || count > max || ListHeaderSize - BlockInfoSize + (long)count * BlockInfoSize > _listSize
                    || used < _listSize || used > _size - _headerSize) break;
                consumed += used;
                if (consumed > _size - _headerSize) break; // halka bir turdan çok dolanamaz
                if ((flags & ListFirst) != 0 || !firstSeen) transaction = writes.Count; // işareti hiç görülmediyse her liste kendi başına
                firstSeen |= (flags & ListFirst) != 0;
                if (!ReadList(list, count, flags, at, used, writes))
                {
                    writes.RemoveRange(transaction, writes.Count - transaction);
                    break;
                }
                at = Advance(at, used);
            }
            cutShort = !past;
            return writes.Count == 0 ? null : new HfsOverlayDevice(_device, writes);
        }

        /// <summary>Bir blok listesinin bloklarını ekler. İlk kayıt (0) yer tutucudur; Apple'ın kodu gibi blok sayısı onu da sayar.</summary>
        private bool ReadList(byte[] list, int count, uint flags, long at, long used, List<HfsOverlayDevice.Write> writes)
        {
            long data = Advance(at, _listSize), total = _listSize;
            byte[]? block = null;
            for (int i = 1; i < count; i++)
            {
                int o = ListHeaderSize - BlockInfoSize + i * BlockInfoSize;
                long number = (long)U64(list, o);
                long size = U32(list, o + 8);
                uint checksum = U32(list, o + 12);
                total += size;
                if (size % 512 != 0 || size > MaxBlockSize || total > used) return false;
                if (number != -1 && size > 0) // -1: sonradan iptal edilmiş blok
                {
                    if (number < 0 || number > (_device.Length - size) / _headerSize) return false;
                    if ((flags & ListCheckBlocks) != 0 && checksum != 0)
                    {
                        if (block is null || block.Length < size) block = new byte[size];
                        ReadRing(data, block.AsSpan(0, (int)size));
                        if (Checksum(block.AsSpan(0, (int)size)) != checksum) return false;
                    }
                    long target = number * _headerSize; // birim bloğu değil, günlüğün sektör boyu
                    foreach (var (pos, length) in Pieces(data, size))
                    {
                        writes.Add(new(target, length, _base + pos));
                        target += length;
                    }
                    if (writes.Count > MaxBlocks) throw Bad("too many blocks");
                }
                data = Advance(data, size);
            }
            return true;
        }
    }
}

/// <summary>
/// Aygıtın belli bayt aralıklarını yine aynı aygıtın başka bir yerinden (günlükten) okuyan salt okunur görünüm. Aralıklar çakışırsa sonra
/// yazılan geçerli.
/// </summary>
internal sealed class HfsOverlayDevice : IBlockDevice
{
    /// <summary><paramref name="Target"/>'taki <paramref name="Length"/> bayt <paramref name="Source"/>'tan okunur.</summary>
    internal readonly record struct Write(long Target, long Length, long Source);

    private readonly IBlockDevice _inner;
    private readonly Write[] _map; // sıralı, çakışmasız

    /// <summary>Günlükten okunan aralıklar (testler: aynı yer diskte bozulunca da doğru okunuyor mu).</summary>
    internal IReadOnlyList<Write> Map => _map;

    public HfsOverlayDevice(IBlockDevice inner, List<Write> writes)
    {
        _inner = inner;
        _map = Flatten(writes);
    }

    /// <summary>Süpürme: her aralık için onu örten EN SON yazma. Örten yazmalar öncelik kuyruğunda, en yenisi önde.</summary>
    internal static Write[] Flatten(List<Write> writes)
    {
        var order = Enumerable.Range(0, writes.Count).OrderBy(i => writes[i].Target).ToArray();
        var result = new List<Write>();
        var active = new PriorityQueue<int, int>();
        long at = 0;
        int next = 0;
        while (next < order.Length || active.Count > 0)
        {
            while (active.Count > 0 && writes[active.Peek()].Target + writes[active.Peek()].Length <= at) active.Dequeue();
            if (active.Count == 0)
            {
                if (next >= order.Length) break;
                at = Math.Max(at, writes[order[next]].Target);
            }
            while (next < order.Length && writes[order[next]].Target <= at) { active.Enqueue(order[next], -order[next]); next++; }
            if (active.Count == 0) continue;
            var top = writes[active.Peek()];
            long end = top.Target + top.Length;
            if (end <= at) continue;
            if (next < order.Length) end = Math.Min(end, writes[order[next]].Target);
            long source = top.Source + (at - top.Target);
            if (result.Count > 0 && result[^1] is var last && last.Target + last.Length == at && last.Source + last.Length == source)
                result[^1] = last with { Length = last.Length + (end - at) };
            else
                result.Add(new Write(at, end - at, source));
            at = end;
        }
        return result.ToArray();
    }

    public long Length => _inner.Length;
    public int SectorSize => _inner.SectorSize;

    public void Read(long offset, Span<byte> buffer)
    {
        int lo = 0, hi = _map.Length; // offset'ten sonra biten ilk aralık
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_map[mid].Target + _map[mid].Length > offset) hi = mid; else lo = mid + 1;
        }
        while (!buffer.IsEmpty)
        {
            long gap = lo < _map.Length ? Math.Max(0, _map[lo].Target - offset) : long.MaxValue;
            int n;
            if (gap > 0)
            {
                n = (int)Math.Min(buffer.Length, gap);
                _inner.Read(offset, buffer[..n]);
            }
            else
            {
                var w = _map[lo++];
                n = (int)Math.Min(buffer.Length, w.Target + w.Length - offset);
                _inner.Read(w.Source + (offset - w.Target), buffer[..n]);
            }
            offset += n;
            buffer = buffer[n..];
        }
    }

    public void Dispose() => _inner.Dispose();
}
