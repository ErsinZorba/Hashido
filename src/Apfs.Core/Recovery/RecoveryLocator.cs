using Apfs.Container;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Partitions;
using Apfs.Util;

namespace Apfs.Recovery;

public enum RecoveryFormat { Apfs, Hfs }

/// <summary>Kurtarılabilecek bir bölüm: yeri, boyu ve biçimi.</summary>
/// <param name="FromTable">Bölüm tablosundan; false: diskte aranarak bulundu.</param>
public sealed record RecoverySource(RecoveryFormat Format, long Offset, long Length, string Description, bool FromTable);

/// <summary>
/// Hasarlı diskteki Mac bölümleri (1.9.8): önce bölüm tablosu; okunamıyor ya da içinde Mac bölümü yoksa diskin başı (istenirse tamamı) geçerli bir
/// kapsayıcı süper bloğu ya da HFS+ birim başlığı için taranır.
/// </summary>
public static class RecoveryLocator
{
    /// <summary>Tablosuz diskte ilk aranan bölüm (macOS'un ilk Mac bölümü diskin 20–200 MB'ında başlar).</summary>
    public const long QuickSearchBytes = 2L << 30;

    /// <param name="wholeDisk">Tabloda Mac bölümü yoksa diskin tamamı aranır; yoksa yalnız başı ve bulunan her bölümün ardı.</param>
    public static IReadOnlyList<RecoverySource> Find(IBlockDevice device, bool wholeDisk, IProgress<RecoveryProgress>? progress = null)
    {
        var sources = new List<RecoverySource>();
        try
        {
            var survey = PartitionLocator.Survey(device);
            sources.AddRange(survey.Apfs.Select(p => new RecoverySource(RecoveryFormat.Apfs, p.Offset, p.Length, p.Description, true)));
            sources.AddRange(survey.Hfs.Select(p => new RecoverySource(RecoveryFormat.Hfs, p.Offset, p.Length, p.Description, true)));
        }
        catch (ApfsException) { } // tablo okunamıyor ya da bozuk
        if (sources.Count > 0) return sources;
        for (long from = 0, to = 0; from < device.Length;)
        {
            to = wholeDisk ? device.Length : Math.Min(device.Length, from + QuickSearchBytes);
            int before = sources.Count;
            Search(device, from, to, sources, progress);
            if (sources.Count == before || wholeDisk) break;
            from = Math.Max(to, sources.Max(s => s.Offset + s.Length)); // ikinci bölüm genellikle birincinin hemen ardındadır
        }
        return sources;
    }

    /// <summary>Bölümün başındaki ilk geçerli süper blok (blok 0 silikken halkanın yeri buradan öğrenilir); yoksa null.</summary>
    internal static NxSuperblock? FirstSuperblock(IBlockDevice partition)
    {
        NxSuperblock? found = null;
        Scan(partition, 0, Math.Min(partition.Length, QuickSearchBytes), null, (at, head) =>
        {
            if (SuperblockAt(partition, at, head) is not { } sb || ContainerStart(partition, sb, at) != 0) return 0;
            found = sb;
            return long.MaxValue;
        });
        return found;
    }

    private static void Search(IBlockDevice device, long from, long to, List<RecoverySource> sources, IProgress<RecoveryProgress>? progress) =>
        Scan(device, from, to, progress, (at, head) =>
        {
            RecoverySource? source = null;
            if (SuperblockAt(device, at, head) is { } sb)
            {
                long start = ContainerStart(device, sb, at);
                source = new RecoverySource(RecoveryFormat.Apfs, start, Fit(start, (long)Math.Min(sb.BlockCount, (ulong)long.MaxValue / sb.BlockSize) * sb.BlockSize), "", false);
            }
            else if (HfsVolumeHeader.IsSignature(head) && HfsStart(device, at, head) is { } volume)
                source = new RecoverySource(RecoveryFormat.Hfs, volume.Start, Fit(volume.Start, volume.Length), "", false);
            if (source is null || sources.Exists(s => s.Offset == source.Offset)) return 0;
            sources.Add(source with { Description = CoreText.U("Partition.Numbered", sources.Count + 1) });
            // Bulunan bölümün içi atlanır: içindeki disk görüntülerinin süper blokları ayrı bölüm sanılmasın
            return source.Offset + source.Length;

            long Fit(long start, long length) => length <= 0 || length > device.Length - start ? device.Length - start : length;
        });

    /// <summary>
    /// Aralıktaki her 512 baytlık sektörün başını <paramref name="examine"/>'e verir (konum, en az 512 bayt); dönen konum ileriyse oraya
    /// atlanır. Okunamayan yerler sıfır görünür.
    /// </summary>
    private static void Scan(IBlockDevice device, long from, long to, IProgress<RecoveryProgress>? progress, ScanStep examine)
    {
        var buffer = new byte[TolerantDevice.Chunk];
        var holes = new List<(long, long)>();
        for (long at = from; at < to;)
        {
            int n = (int)Math.Min(buffer.Length, to - at);
            holes.Clear();
            using (TolerantDevice.Bulk()) TolerantDevice.ReadAround(device.Read, at, buffer.AsSpan(0, n), holes);
            long next = at + n;
            for (int i = 0; i + 512 <= n; i += 512)
            {
                // Ucuz ön eleme: NXSB imzası ya da "H+"/"HX"
                var sector = buffer.AsSpan(i, 512);
                if (Bin.U32(sector, 32) != ApfsConstants.NxMagic && sector[0] != (byte)'H') continue;
                long jump = examine(at + i, sector);
                if (jump == long.MaxValue) return;
                if (jump <= at + i) continue;
                next = Math.Max(at + i + 512, jump);
                break;
            }
            at = next;
            progress?.Report(new(RecoveryPhase.Searching, Math.Min(at, to) - from, to - from));
        }
    }

    private delegate long ScanStep(long at, ReadOnlySpan<byte> head);

    private static NxSuperblock? SuperblockAt(IBlockDevice device, long at, ReadOnlySpan<byte> head)
    {
        if (Bin.U32(head, 32) != ApfsConstants.NxMagic || !ApfsSalvage.IsBlockSize(Bin.U32(head, 36))) return null;
        return Read(device, at, (int)Bin.U32(head, 36)) is { } block ? ApfsSalvage.ValidSuperblock(block, 0) : null;
    }

    private static byte[]? Read(IBlockDevice device, long at, int size)
    {
        if (at < 0 || at > device.Length - size) return null;
        var b = new byte[size];
        try { device.Read(at, b); return b; }
        catch (ApfsException) { return null; }
    }

    /// <summary>
    /// Süper bloğun kapsayıcısı nerede başlar: blok 0 kopyası başın kendisindedir, halkadaki kopya kendi sırası kadar ileride. Hangisi olduğunu
    /// kapsayıcının başka nesneleri söyler (eşleme bloğu ve nesne haritası: fiziksel nesnenin kimliği kendi adresidir).
    /// </summary>
    private static long ContainerStart(IBlockDevice device, NxSuperblock sb, long at)
    {
        uint ring = sb.XpDescBlocks;
        if (ring is 0 or > 1 << 20 || sb.XpDescLen == 0) return at;
        long inRing = at - (long)Checkpoint.DescBlock(sb, sb.XpDescIndex + sb.XpDescLen - 1) * sb.BlockSize;
        return inRing >= 0 && Anchors(inRing) > Anchors(at) ? inRing : at;

        int Anchors(long start)
        {
            int n = 0;
            if (Valid(start, Checkpoint.DescBlock(sb, sb.XpDescIndex), ApfsConstants.TypeCheckpointMap)) n++;
            if (Valid(start, sb.OmapOid, ApfsConstants.TypeOmap)) n++;
            return n;
        }

        bool Valid(long start, ulong block, uint type) =>
            block < (ulong)device.Length / sb.BlockSize && Read(device, start + (long)block * sb.BlockSize, (int)sb.BlockSize) is { } b
            && Fletcher64.Verify(b) && (Bin.U32(b, 24) & ApfsConstants.ObjectTypeMask) == type && Bin.U64(b, 8) == block;
    }

    /// <summary>
    /// HFS+ birim başlığının birimi: başlık birimin 1024. baytında, yedeği sondan 1024 bayt önce. Başlıkta sağlama yoktur ve günlükte de kopyaları
    /// durur → gösterdiği yerde gerçekten bir B-ağacı başlığı varsa kabul edilir.
    /// </summary>
    private static (long Start, long Length)? HfsStart(IBlockDevice device, long at, ReadOnlySpan<byte> raw)
    {
        HfsVolumeHeader header;
        try { header = HfsVolumeHeader.Parse(raw, long.MaxValue); }
        catch (ApfsException) { return null; }
        long length = (long)header.TotalBlocks * header.BlockSize;
        if (Holds(at - HfsVolumeHeader.Offset)) return (at - HfsVolumeHeader.Offset, length);
        // Yedek başlık bölümün sonuna göredir; bölüm son bloktan biraz taşabilir
        for (long extra = 0; extra < header.BlockSize; extra += 512)
            if (Holds(at + HfsVolumeHeader.Offset - length - extra)) return (at + HfsVolumeHeader.Offset - length - extra, length + extra);
        return null;

        bool Holds(long start) => start >= 0 && new[] { header.CatalogFile, header.ExtentsFile, header.AttributesFile }.Any(f =>
            f.Extents.Length > 0 && Read(device, start + (long)f.Extents[0].StartBlock * header.BlockSize, 512) is { } node && HfsNodes.IsHeaderNode(node));
    }
}
