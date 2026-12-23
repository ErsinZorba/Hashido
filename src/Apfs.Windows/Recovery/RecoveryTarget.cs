using System.Runtime.InteropServices;
using System.Text;
using Apfs.Windows.Localization;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows.Recovery;

/// <summary>
/// Kurtarma hedefinin denetimi (1.9.8). 🔴 Hedef, kurtarılan diskin KENDİSİ olamaz: oraya yazmak kurtarılacak dosyaların üstüne yazmaktır.
/// Hedefin fiziksel diskleri Windows'a sorulur (bağlama noktası, <c>subst</c> ve kısayol klasör çözülür); hangi diskte olduğu öğrenilemeyen
/// yerel hedef de reddedilir.
/// </summary>
public static class RecoveryTarget
{
    /// <param name="sourceDisk">Kaynak fiziksel diskse numarası.</param>
    /// <param name="sourcePath">Kaynak görüntüyse yolu (paket klasörünün içi hedef olamaz).</param>
    /// <param name="diskOfDrive">Fiziksel diski sorulamayan sürücünün (Hashido'nun bağladığı) diski; bilinmiyorsa null.</param>
    public static void Check(int? sourceDisk, string? sourcePath, string target, Func<char, int?>? diskOfDrive = null)
    {
        string existing = ExistingFolder(target);
        if (sourcePath is not null && Directory.Exists(sourcePath)
            && (Final(existing, 0) + "\\").StartsWith(Final(sourcePath, 0) + "\\", StringComparison.OrdinalIgnoreCase)) throw OnSource();
        if (sourceDisk is not { } disk) return;
        if (DisksOf(existing, diskOfDrive) is not { } disks) throw new ApfsException(ApfsErrorCode.InvalidArgument, WinText.U("Recovery.TargetUnknown"));
        if (disks.Contains(disk)) throw OnSource();
    }

    private static ApfsException OnSource() => new(ApfsErrorCode.InvalidArgument, WinText.U("Recovery.TargetOnSource"));

    /// <summary>Yolun var olan en yakın klasörü (hedef klasör henüz açılmamış olabilir).</summary>
    private static string ExistingFolder(string path)
    {
        for (string? p = Path.GetFullPath(path); p is not null; p = Path.GetDirectoryName(p))
            if (Directory.Exists(p)) return p;
        throw new ApfsException(ApfsErrorCode.NotFound, path);
    }

    /// <summary>
    /// Klasörün bulunduğu fiziksel diskler; ağ paylaşımında boş, öğrenilemezse null. Bu bilgisayarın kendi paylaşımı da öğrenilemez sayılır.
    /// </summary>
    internal static IReadOnlyList<int>? DisksOf(string folder, Func<char, int?>? diskOfDrive = null)
    {
        if (Final(folder, 1) is { } guid && guid.IndexOf('}') is > 0 and var end)
        {
            using var volume = CreateFileW(guid[..(end + 1)], 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            var buffer = new byte[8 + 24 * 64];
            if (volume.IsInvalid || !DeviceIoControl(volume, 0x00560000, IntPtr.Zero, 0, buffer, buffer.Length, out _, IntPtr.Zero)) return null; // VOLUME_GET_VOLUME_DISK_EXTENTS
            int count = BitConverter.ToInt32(buffer, 0);
            return count is > 0 and <= 64 ? Enumerable.Range(0, count).Select(i => BitConverter.ToInt32(buffer, 8 + 24 * i)).ToList() : null;
        }
        string path = Final(folder, 0) ?? RecoveryPath.Long(folder); // WinFsp sürücüsünü bağlama yöneticisi tanımaz: harfinden bilinir
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            string host = path[8..].Split('\\')[0];
            // WinFsp'nin ağ biçimli sürücüsü ve bu bilgisayarın kendi paylaşımı yerel bir disktir
            return IsThisComputer(host) ? null : [];
        }
        return path.Length >= 6 && path[5] == ':' && diskOfDrive?.Invoke(path[4]) is { } disk ? [disk] : null;
    }

    private static bool IsThisComputer(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || host is "." or "127.0.0.1" or "--1.ipv6-literal.net" || host.StartsWith("winfsp", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).ToHashSet();
            return System.Net.Dns.GetHostAddresses(host).Any(a => System.Net.IPAddress.IsLoopback(a) || own.Contains(a));
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or ArgumentException or System.Net.NetworkInformation.NetworkInformationException) { return false; }
    }

    /// <summary>Yolun bağlama noktaları ve bağlar çözülmüş hâli; <paramref name="flags"/> 1: birim kimliğiyle (yalnız Windows'un tanıdığı yerel birimde).</summary>
    private static string? Final(string folder, uint flags)
    {
        using var h = CreateFileW(RecoveryPath.Long(folder), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); // FILE_FLAG_BACKUP_SEMANTICS
        if (h.IsInvalid) return null;
        var name = new StringBuilder(32768);
        uint n = GetFinalPathNameByHandleW(h, name, (uint)name.Capacity, flags);
        return n > 0 && n < name.Capacity ? name.ToString().TrimEnd('\\') : null;
    }

    /// <summary>Hedefin biçimine göre gereken yer.</summary>
    /// <param name="sparse">Hedef delikli dosya tutabiliyor.</param>
    /// <param name="all">Dosyaların boyu; <paramref name="withoutHoles"/>: delikler çıkınca.</param>
    /// <param name="everyName">Sert bağın her adı ayrı kopya olursa.</param>
    internal static long BytesNeeded(string format, bool sparse, long all, long withoutHoles, long everyName) =>
        KeepsNoHardLinks(format) ? Math.Max(everyName, all) : sparse ? withoutHoles : all;

    /// <summary>Biçim adından: ağ sunucusu sert bağ tutsa da Windows'a bildirmeyebilir, bayrağa bakılsa boşuna reddedilirdi.</summary>
    private static bool KeepsNoHardLinks(string format) => format.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) || format.Equals("exFAT", StringComparison.OrdinalIgnoreCase);

    /// <summary>Hedefte yer var mı ve biçimi 4 GB'tan büyük dosyayı alıyor mu.</summary>
    /// <param name="sparseBytes">Hedef delikli dosya tutabiliyorsa gereken yer.</param>
    /// <param name="everyName">Sert bağın her adı ayrı kopya olursa gereken yer (exFAT, FAT).</param>
    /// <returns>Her ad ayrı kopyalanacak.</returns>
    public static bool RequireSpace(string target, long bytes, long sparseBytes, bool hasLargeFile, long everyName = 0)
    {
        string existing = ExistingFolder(target);
        using var h = CreateFileW(RecoveryPath.Long(existing), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        var format = new StringBuilder(64);
        bool known = !h.IsInvalid && GetVolumeInformationByHandleW(h, null, 0, IntPtr.Zero, IntPtr.Zero, out uint features, format, format.Capacity) && (features & 0x40) != 0; // FILE_SUPPORTS_SPARSE_FILES
        bytes = BytesNeeded(format.ToString(), known, bytes, sparseBytes, everyName);
        string folder = RecoveryPath.Long(existing);
        if (GetDiskFreeSpaceExW(Path.EndsInDirectorySeparator(folder) ? folder : folder + "\\", out ulong free, out _, out _) && (ulong)bytes > free)
            throw new ApfsException(ApfsErrorCode.InvalidArgument, WinText.U("Recovery.TargetFull", SizeText.Format(bytes), SizeText.Format((long)Math.Min(free, long.MaxValue))));
        if (hasLargeFile && format.ToString().StartsWith("FAT", StringComparison.OrdinalIgnoreCase))
            throw new ApfsException(ApfsErrorCode.InvalidArgument, WinText.U("Recovery.TargetFat32"));
        return KeepsNoHardLinks(format.ToString());
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out ulong available, out ulong total, out ulong free);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, StringBuilder? name, int nameSize, IntPtr serial, IntPtr maxComponent, out uint flags, StringBuilder format, int formatSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
