using System.Runtime.ExceptionServices;
using Apfs.Container;
using Apfs.IO;
using Apfs.Util;

namespace Apfs.Partitions;

/// <summary>Bir aygıtta bulunan APFS kapsayıcısının konumu.</summary>
/// <param name="OverlapsOther">GPT'de APFS DIŞI bir girdiyle örtüşüyor (1.9.1): bozuk tablo. Bölüm gizlenmez (kullanıcı
/// verisinden ayrılmasın), salt okunur açılır; yazmaya açılmaz (yazıcı öbür bölümün verisine yazabilirdi).</param>
public sealed record ApfsPartition(long Offset, long Length, int Index, string Description, bool OverlapsOther = false);

/// <summary>Bir aygıtta bulunan HFS+ bölümü (1.9.7). Birimin kendisi HFS sarmalayıcısının içinde olabilir
/// (<see cref="Hfs.HfsVolume.Open"/> çözer).</summary>
public sealed record HfsPartition(long Offset, long Length, int Index, string Description);

/// <summary>Bir diskin sınıflaması (1.9.6; HFS+ bölümleri 1.9.7). <paramref name="Scheme"/>: bölüm tablosunun türü ("gpt", "mbr", "apm");
/// tablo yoksa ya da tanınan bölüm bulunmadıysa null.</summary>
public sealed record DiskSurvey(IReadOnlyList<ApfsPartition> Apfs, IReadOnlyList<HfsPartition> Hfs, string? Scheme);

/// <summary>Bölüm tablosunu okuyup APFS (GPT) ve HFS+ (GPT, MBR, Apple Partition Map) bölümlerini bulur. Bölüm tablosu yoksa aygıtın
/// tamamını kapsayıcı ya da birim kabul eder.</summary>
public static class PartitionLocator
{
    public static readonly Guid ApfsPartitionType = Guid.Parse("7C3457EF-0000-11AA-AA11-00306543ECAC");

    private static readonly byte[] GptSignature = "EFI PART"u8.ToArray();
    /// <summary>
    /// Girdi tablosunun en büyük boyu: önceki sınırın (1024 girdi × 4096 bayt) en büyük tablosu. 1024'ten çok girdili geçerli
    /// GPT artık okunur (APFS olmayan böyle bir diske "okunamadı" denmesin); bunu aşan tablo bozuk sayılır.
    /// </summary>
    private const long MaxTableBytes = 4L << 20;
    private const int MaxApfsPartitions = 1024;
    /// <summary>Bir diskte en çok bu kadar HFS+ bölümü alınır (bozuk tablo hizmetin bölüm başına işini büyütmesin).</summary>
    private const int MaxHfsPartitions = 32;
    /// <summary>Apple Partition Map'in en çok okunan girdisi.</summary>
    private const int MaxAppleMapEntries = 256;

    /// <summary>Apple'ın HFS+ bölüm türü (GPT).</summary>
    public static readonly Guid HfsPlusPartitionType = Guid.Parse("48465300-0000-11AA-AA11-00306543ECAC");
    /// <summary>MBR'de Apple HFS/HFS+ bölüm türü baytı.</summary>
    private const byte MbrHfsType = 0xAF;

    public static IReadOnlyList<ApfsPartition> FindApfsPartitions(IBlockDevice device) => Survey(device).Apfs;

    /// <summary>
    /// Diskin APFS ve HFS+ (Mac'in eski biçimi) bölümleri. HFS+: GPT'de Apple HFS+ bölüm türü; gerçek (koruyucu olmayan) MBR'de 0xAF
    /// türü VE imza; Apple Partition Map'te Apple_HFS/Apple_HFSX türü VE imza; bölüm tablosu yoksa diskin başında imza (GPT dışında imza
    /// şart: yanlış eşleşme olmasın; imza HFS sarmalayıcısının içindeki HFS+ da olabilir). GPT'siz yolda okunamayan imza sessizce
    /// "HFS+ değil" (sessiz disk "okunamadı" uyarısı üretmesin). GPT'de HFS+ bölümünün başı BİLEREK okunmaz: bu yol APFS yazma
    /// oturumundan da geçer, okunamayan bir HFS+ bölümü APFS'i düşürmesin; imzayı birimi açan denetler.
    /// </summary>
    public static DiskSurvey Survey(IBlockDevice device)
    {
        // Doğrudan bir APFS kapsayıcısı mı (bölüm tablosu olmayan görüntü)? Yalnız süper bloğun başı okunur: LBA 1 okunamayan
        // diskte yedek GPT'ye düşme bozulmasın (HFS+ imzası sonda, ayrı ve sessiz okunur)
        if (LooksLikeContainer(device, 0))
            return new([new ApfsPartition(0, device.Length, 0, CoreText.U("Partition.Unpartitioned"))], [], null);

        // GPT başlığı 1. LBA'dadır; sektör boyutu 512 veya 4096 olabilir.
        bool? protectiveMbr = null;
        Exception? readError = null;
        string? problem = null;
        foreach (int sector in new[] { device.SectorSize, 512, 4096 }.Distinct())
        {
            if (device.Length < sector * 2L) continue;
            var primary = new byte[sector];
            bool hasPrimary = TryRead(device, sector, primary, ref readError) && HasGptSignature(primary);
            // Birincil imza kayıpsa, MBR'ye çevrilmiş disklerde kalmış eski bir GPT yedeğini kullanma.
            if (!hasPrimary && !(protectiveMbr ??= HasProtectiveMbr(device, ref readError))) continue;

            var partitions = ParseGpt(device, hasPrimary ? primary : null, sector, ref readError, out string? candidateProblem, out var hfs);
            if (partitions is not null) return new(partitions, hfs, "gpt");
            problem ??= candidateProblem;
        }
        if (readError is not null) ExceptionDispatchInfo.Throw(readError);
        if (problem is not null) throw ApfsException.Corrupt(problem);
        if (protectiveMbr == true || device.Length < ApfsConstants.MinBlockSize) return new([], [], null);
        return FindHfsWithoutGpt(device);
    }

    /// <summary>
    /// GPT'siz diskin HFS+ bölümleri: Apple Partition Map ("ER"); değilse geçerli MBR'de bölüm girdisi varsa yalnız 0xAF türlü bölümler;
    /// MBR boşsa (imza yok ya da bütün girdiler boş) diskin tamamı (bölümsüz birim). Hepsinde imza şart; okunamayan her şey sessizce
    /// "HFS+ değil".
    /// </summary>
    private static DiskSurvey FindHfsWithoutGpt(IBlockDevice device)
    {
        Exception? ignored = null;
        var result = new List<HfsPartition>();
        var head = new byte[512];
        if (!TryRead(device, 0, head, ref ignored)) return new([], [], null);
        if (head[0] == (byte)'E' && head[1] == (byte)'R')
        {
            foreach (int block in new[] { (head[2] << 8) | head[3], 512 }.Distinct())
                if (block is 512 or 1024 or 2048 or 4096 && ParseAppleMap(device, block, result)) return new([], result, result.Count > 0 ? "apm" : null);
        }
        bool mbr = Bin.U16(head, 510) == 0xAA55;
        bool anyEntry = false;
        for (int o = 446, index = 1; mbr && o < 510; o += 16, index++)
        {
            byte type = head[o + 4];
            if (type == 0) continue;
            anyEntry = true;
            if (type != MbrHfsType) continue;
            long start = Bin.U32(head, o + 8), count = Bin.U32(head, o + 12);
            if (start != 0) AddIfHfs(device, start * device.SectorSize, count * device.SectorSize, index, "", result);
        }
        if (anyEntry) return new([], result, result.Count > 0 ? "mbr" : null);
        if (HasHfsHeader(device, 0, device.Length)) result.Add(new HfsPartition(0, device.Length, 0, CoreText.U("Partition.Unpartitioned")));
        return new([], result, null);
    }

    /// <summary>
    /// Apple Partition Map (PowerPC dönemi diskler): 1. bloktan başlayan 512 baytlık "PM" girdileri, alanlar büyük sonlu. İlk girdi "PM"
    /// değilse false (başka blok boyu denensin).
    /// </summary>
    private static bool ParseAppleMap(IBlockDevice device, int block, List<HfsPartition> result)
    {
        Exception? ignored = null;
        long entries = 1;
        for (int i = 1; i <= entries && i <= MaxAppleMapEntries; i++)
        {
            var e = new byte[512];
            if (!TryReadInside(device, (long)i * block, e, ref ignored) || e[0] != (byte)'P' || e[1] != (byte)'M') return i > 1;
            entries = Be.U32(e, 4);
            string type = Ascii(e.AsSpan(48, 32));
            if (type is not ("Apple_HFS" or "Apple_HFSX")) continue;
            AddIfHfs(device, (long)Be.U32(e, 8) * block, (long)Be.U32(e, 12) * block, i, Ascii(e.AsSpan(16, 32)), result);
        }
        return true;

        static string Ascii(ReadOnlySpan<byte> s)
        {
            int nul = s.IndexOf((byte)0);
            return System.Text.Encoding.Latin1.GetString(nul >= 0 ? s[..nul] : s);
        }
    }

    /// <summary>Aynı yeri gösteren ikinci girdi atlanır (bozuk tablo): kopya girdiler bütün sürücü harflerini tüketmesin.</summary>
    private static bool Overlaps(List<HfsPartition> taken, long offset, long length) =>
        taken.Exists(t => offset < t.Offset + t.Length && t.Offset < offset + length);

    /// <summary>GPT'siz diskteki HFS+ türlü girdi: aralığı diskin içinde başlıyor ve başında imza varsa listeye (diski taşan boy kırpılır).</summary>
    private static void AddIfHfs(IBlockDevice device, long offset, long length, int index, string name, List<HfsPartition> result)
    {
        if (result.Count >= MaxHfsPartitions || length <= 0 || offset >= device.Length) return;
        length = Math.Min(length, device.Length - offset);
        if (Overlaps(result, offset, length)) return;
        if (!HasHfsHeader(device, offset, length)) return;
        result.Add(new HfsPartition(offset, length, index, name.Length == 0 ? CoreText.U("Partition.Numbered", index) : name));
    }

    /// <summary>Verilen yerde HFS+ birimi var mı: birim başlığının imzası ya da HFS+ taşıyan HFS sarmalayıcısı. Okunamazsa false.</summary>
    private static bool HasHfsHeader(IBlockDevice device, long offset, long length)
    {
        Exception? ignored = null;
        var header = new byte[Hfs.HfsVolumeHeader.Size];
        if (length < Hfs.HfsVolumeHeader.Offset + header.Length
            || !TryReadInside(device, offset + Hfs.HfsVolumeHeader.Offset, header, ref ignored)) return false;
        return Hfs.HfsVolumeHeader.IsSignature(header) || Hfs.HfsVolumeHeader.IsWrapper(header);
    }

    private static bool TryReadInside(IBlockDevice device, long offset, Span<byte> buffer, ref Exception? readError) =>
        offset >= 0 && offset <= device.Length - buffer.Length && TryRead(device, offset, buffer, ref readError);

    /// <summary>
    /// HFS+ bölümünün kimliği (1.9.7): konumu, boyu ve ilk 4 KiB'ının (birim başlığı içinde) SHA-256'sı. <see cref="Fingerprint"/>'e BİLEREK
    /// girmez: HFS+ bölümündeki bir sorun APFS yazma oturumunu düşürmesin. Okuma hatasını YUKARI verir ("içerik değişti" sanılmasın).
    /// </summary>
    public static string HfsFingerprint(IBlockDevice device, HfsPartition p)
    {
        var head = new byte[Math.Min(4096, p.Length)];
        device.Read(p.Offset, head);
        return $"{p.Offset}+{p.Length}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(head))}";
    }

    /// <summary>
    /// Diskteki APFS kapsayıcılarının kimliği: bölüm konumu/boyu + bölüm başındaki ilk 4 KiB'ın (blok 0) SHA-256'sı.
    /// Takılıyken blok 0'ı yalnızca yazma oturumunun Close'u yazar (macOS bağlı değildir); hizmet onu diski bıraktıktan sonra
    /// çağırır ve yeniden bağlarken kimliği tazeler. Başka bir program diski biçimlendirir ya da üzerine bir görüntü yazarsa
    /// (aynı UUID'li bir yedek bile) değişir. APFS yoksa boş metin. Kapsayıcının UUID'si ve blok 0'ın xid'i de içindedir
    /// (<see cref="IsLaterState"/>).
    /// </summary>
    public static string Fingerprint(IBlockDevice device)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var p in FindApfsPartitions(device))
        {
            var head = new byte[Math.Min(ApfsConstants.MinBlockSize, p.Length)];
            device.Read(p.Offset, head);
            string uuid = head.Length >= 88 && Bin.U32(head, 32) == ApfsConstants.NxMagic ? Convert.ToHexString(head.AsSpan(72, 16)) : UnknownContainer;
            sb.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"{p.Offset}+{p.Length}+{uuid}@{Bin.U64(head, 16)}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(head))};");
        }
        return sb.ToString();
    }

    /// <summary>Kimlikte UUID yerine: bölümün başında kapsayıcı süper bloğu yok.</summary>
    private const string UnknownContainer = "-";

    /// <summary>
    /// <paramref name="now"/>, <paramref name="before"/> kimliğindeki diskin sonraki hâli mi (1.9.9): bölümler aynı yerde ve boyda, kapsayıcılar
    /// aynı UUID'li, hiçbirinin xid'i küçülmemiş. Disk başka bir sistemde kullanılmaya devam etmiştir (ör. aynı bilgisayardaki macOS);
    /// biçimlendirme, disk değişimi ya da eski bir yedeğin geri yazılması değildir.
    /// </summary>
    public static bool IsLaterState(string before, string now)
    {
        var (a, b) = (Containers(before), Containers(now));
        return a.Count > 0 && a.Count == b.Count
            && a.Zip(b).All(x => x.First.Place == x.Second.Place && !x.First.Place.EndsWith(UnknownContainer, StringComparison.Ordinal) && x.Second.Xid >= x.First.Xid);

        static List<(string Place, ulong Xid)> Containers(string fingerprint) =>
            [.. fingerprint.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('@', ':'))
                .Select(f => (f[0], ulong.Parse(f[1], System.Globalization.CultureInfo.InvariantCulture)))];
    }

    /// <summary>Verilen konumda NXSB süper bloğu var mı?</summary>
    public static bool LooksLikeContainer(IBlockDevice device, long offset)
    {
        if (device.Length < offset + ApfsConstants.MinBlockSize) return false;
        Span<byte> head = stackalloc byte[40];
        device.Read(offset, head);
        return Bin.U32(head, 32) == ApfsConstants.NxMagic;
    }

    private static bool HasGptSignature(ReadOnlySpan<byte> header) => header[..8].SequenceEqual(GptSignature);

    private static bool HasProtectiveMbr(IBlockDevice device, ref Exception? readError)
    {
        Span<byte> mbr = stackalloc byte[512];
        if (!TryRead(device, 0, mbr, ref readError) || Bin.U16(mbr, 510) != 0xAA55) return false;
        for (int offset = 446; offset < 510; offset += 16)
            if (mbr[offset + 4] == 0xEE && Bin.U32(mbr, offset + 8) == 1) return true;
        return false;
    }

    private static bool TryRead(IBlockDevice device, long offset, Span<byte> buffer, ref Exception? readError)
    {
        try
        {
            device.Read(offset, buffer);
            return true;
        }
        catch (Exception e) when (e is IOException or ApfsException { Code: ApfsErrorCode.IoError })
        {
            readError ??= e;
            return false;
        }
    }

    /// <summary>
    /// GPT'yi (açık depo bildirimi #3, 1.8.0; PR #5) Windows/macOS gibi doğrular: başlık boyutu, başlık CRC'si, kendi konumu,
    /// kullanılabilir aralık (FirstUsable ≥ 2), girdi tablosunun yeri (birincilde FirstUsable'dan önce, yedekte LastUsable ile yedek
    /// başlık arasında) ve CRC'si. Birincil başlık geçerliyse yedeğe hiç bakılmaz (yedeğin yeri/CRC'si bugün açılan bir diski
    /// kapatmasın: ör. büyütülmüş görüntüde yedek sonda değildir). Birincil geçersiz, okunamıyor ya da imzası yoksa (bu son
    /// durumda yalnız koruyucu MBR varsa; çağıran denetler) yedek başlık (birincilin <c>AlternateLBA</c>'sı diskin içindeyse
    /// orası, değilse son sektör) kullanılır; ikisi de olmazsa <c>null</c>. <paramref name="problem"/> yalnız bir GPT imzası
    /// görüldüyse doludur: birincilin imzası yok ve yedekte de yoksa (koruyucu MBR'si kalmış, yarım silinmiş disk) bu bir GPT
    /// değildir, "APFS yok" sayılır (PR #5'ten önceki davranış). LastUsable'ın disk sonuyla ilişkisi BİLEREK
    /// denetlenmez (kesilmiş görüntü / olduğundan küçük görünen disk kapanmasın); diskin dışına taşan girdiyi
    /// <see cref="ParseEntries"/> atlar.
    /// </summary>
    private static List<ApfsPartition>? ParseGpt(IBlockDevice device, byte[]? primary, int sector,
        ref Exception? readError, out string? problem, out List<HfsPartition> hfs)
    {
        long sectors = device.Length / sector;
        problem = null;
        hfs = [];
        byte[] table;
        if (primary is not null)
        {
            if (TryReadTable(device, primary, sector, 1, ref readError, out table, out string primaryProblem))
                return ParseEntries(device, primary, table, sector, out hfs);
            problem = primaryProblem;
        }

        ulong alt = primary is null ? 0 : Bin.U64(primary, 32);
        long backupLba = alt > 1 && alt < (ulong)sectors ? (long)alt : sectors - 1;
        foreach (long lba in new[] { backupLba, sectors - 1 }.Distinct())
        {
            if (lba <= 1) continue;
            var backup = new byte[sector];
            if (!TryRead(device, lba * sector, backup, ref readError) || !HasGptSignature(backup)) continue;
            if (TryReadTable(device, backup, sector, lba, ref readError, out table, out _))
                return ParseEntries(device, backup, table, sector, out hfs);
            problem ??= CoreText.T("Partition.GptHeaderInvalid");
        }
        return null;
    }

    /// <summary>
    /// Başlığı doğrular ve girdi tablosunu okur; geçersizse <paramref name="problem"/> nedenin metnidir. Okuma hatası
    /// <paramref name="readError"/>'a (ilki) yazılır; hiçbir yol açılmazsa <see cref="FindApfsPartitions"/> onu yeniden atar.
    /// </summary>
    private static bool TryReadTable(IBlockDevice device, byte[] header, int sector, long expectedLba,
        ref Exception? readError, out byte[] table, out string problem)
    {
        table = [];
        problem = CoreText.T("Partition.GptHeaderInvalid");
        long sectors = device.Length / sector;
        uint headerSize = Bin.U32(header, 12);
        if (headerSize < 92 || headerSize > sector) return false;
        var copy = header.AsSpan(0, (int)headerSize).ToArray();
        uint headerCrc = Bin.U32(copy, 16);
        copy.AsSpan(16, 4).Clear();
        if (GptCrc32.Compute(copy) != headerCrc) return false;
        if (Bin.U64(header, 24) != (ulong)expectedLba) return false;
        ulong firstUsable = Bin.U64(header, 40), lastUsable = Bin.U64(header, 48);
        if (firstUsable < 2 || firstUsable > lastUsable) return false;

        ulong entriesLba = Bin.U64(header, 72);
        uint count = Bin.U32(header, 80);
        uint entrySize = Bin.U32(header, 84);
        if (entrySize < 128 || entrySize > 4096 || entrySize % 8 != 0 || count == 0 || (long)count * entrySize > MaxTableBytes)
            return false;

        long tableLength = (long)count * entrySize; // ≤ 4 MiB
        ulong tableSectors = (ulong)((tableLength + sector - 1) / sector);
        if (entriesLba < 2 || entriesLba >= (ulong)sectors || tableSectors > (ulong)sectors - entriesLba)
        {
            problem = CoreText.T("Partition.GptOutsideDisk");
            return false;
        }
        ulong tableEnd = entriesLba + tableSectors;
        if (expectedLba == 1 ? tableEnd > firstUsable : entriesLba <= lastUsable || tableEnd > (ulong)expectedLba)
            return false;

        var entries = new byte[tableLength];
        if (!TryRead(device, (long)entriesLba * sector, entries, ref readError)
            || GptCrc32.Compute(entries) != Bin.U32(header, 88)) return false;
        table = entries;
        return true;
    }

    /// <param name="hfs">Tablodaki Apple HFS+ türlü, aralığı geçerli girdiler (imzaya bakılmadan; bkz. <see cref="Survey"/>).</param>
    private static List<ApfsPartition> ParseEntries(IBlockDevice device, byte[] header, byte[] table, int sector, out List<HfsPartition> hfs)
    {
        hfs = [];
        uint count = Bin.U32(header, 80);
        uint entrySize = Bin.U32(header, 84);
        ulong firstUsable = Bin.U64(header, 40), lastUsable = Bin.U64(header, 48);
        ulong sectors = (ulong)(device.Length / sector);
        var result = new List<ApfsPartition>();
        var taken = new List<(ulong First, ulong Last)>();
        // APFS dışı girdilerin aralıkları (boş tür ve ters aralık hariç; kullanılabilir alanın dışındakiler de: bozuk tablo)
        var others = new List<(ulong First, ulong Last)>();
        for (int i = 0; i < count; i++)
        {
            var entry = table.AsSpan((int)(i * entrySize), (int)entrySize);
            var type = new Guid(entry[..16]);
            if (type == Guid.Empty || type == ApfsPartitionType) continue;
            ulong f = Bin.U64(entry, 32), l = Bin.U64(entry, 40);
            if (f > l) continue;
            others.Add((f, l));
            if (type != HfsPlusPartitionType || hfs.Count >= MaxHfsPartitions) continue;
            // APFS girdileriyle aynı sınır: kullanılabilir aralığın ya da diskin dışındaki girdi atlanır
            if (f < firstUsable || l > lastUsable || l >= sectors) continue;
            long hfsOffset = (long)f * sector, hfsLength = (long)(l - f + 1) * sector;
            if (Overlaps(hfs, hfsOffset, hfsLength)) continue;
            hfs.Add(new HfsPartition(hfsOffset, hfsLength, i + 1, PartitionName(entry, i + 1)));
        }
        // En çok 1024 APFS bölümü (önceki tablo sınırının izin verdiği kadar): çok girdili tablo örtüşme denetimini (n²)
        // ve hizmetin bölüm başına işini büyütmesin; gerçek disklerde birkaç APFS bölümü olur
        for (int i = 0; i < count && result.Count < MaxApfsPartitions; i++)
        {
            var entry = table.AsSpan((int)(i * entrySize), (int)entrySize);
            var type = new Guid(entry[..16]);
            if (type != ApfsPartitionType) continue;
            ulong first = Bin.U64(entry, 32);
            ulong last = Bin.U64(entry, 40);
            // Taşmasız: önce kullanılabilir aralık ve sektör sayısıyla karşılaştırılır, sonra çarpılır (aralık dışı, diskin
            // dışına taşan ya da ters bölüm: atla; yazıcı GPT yapılarını ezemesin)
            if (first < firstUsable || last < first || last > lastUsable || last >= sectors) continue;
            // Önceki bir APFS girdisiyle örtüşen (kopya ya da kısmen üst üste) girdi atlanır, yalnız ilki alınır: aynı kapsayıcı iki
            // bölüm olup iki ayrı yazma oturumuyla aynı alan yöneticisinden blok ayırmasın (1.8.1: sessiz veri kaybı)
            if (taken.Exists(t => first <= t.Last && t.First <= last)) continue;
            taken.Add((first, last));
            long offset = (long)first * sector;
            long length = (long)(last - first + 1) * sector;
            bool overlaps = others.Exists(o => first <= o.Last && o.First <= last);
            result.Add(new ApfsPartition(offset, length, i + 1, PartitionName(entry, i + 1), overlaps));
        }
        return result;
    }

    private static string PartitionName(ReadOnlySpan<byte> entry, int number)
    {
        string name = System.Text.Encoding.Unicode.GetString(entry.Slice(56, 72)).TrimEnd('\0');
        return name.Length == 0 ? CoreText.U("Partition.Numbered", number) : name;
    }
}
