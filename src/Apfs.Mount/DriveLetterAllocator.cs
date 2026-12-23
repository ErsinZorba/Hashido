using System.Runtime.InteropServices;
using Fsp;

namespace Apfs.Mount;

/// <summary>
/// Bağlama noktası verilmediğinde sürücü harfini seçer (açık depo bildirimi #4, 1.8.0). Hizmet LocalSystem olarak çalışır ve
/// kullanıcının ağ sürücülerini görmez; WinFsp'nin kendi seçimi (Z'den geriye) kullanıcının sonradan bağlanan ağ sürücüleriyle
/// (genelde Z, Y, X…) çakışıyordu. Sıra: T'den F'ye geriye, hiç boş yoksa son çare U–Z. Biçim düz "X:" (Bağlama Yöneticisi'ne
/// kaydedilmez → Geri Dönüşüm Kutusu kurulmaz); yalnız Geri Dönüşüm Kutusu açık YAZILABİLİR bağlamada <c>\\.\X:</c> (1.9.4;
/// kurallar/yazma.md "Sürücü harfi ve Geri Dönüşüm Kutusu").
/// </summary>
public static class DriveLetterAllocator
{
    /// <summary>Harf arada başka biri tarafından kapılırsa en çok bu kadar harf denenir.</summary>
    internal const int MaxAttempts = 3;

    /// <summary>Bağlama Yöneticisi'ne kayıtlı bağlama noktasının öneki (<c>\\.\X:</c>; 1.9.4).</summary>
    internal const string RegisteredPrefix = @"\\.\";

    /// <summary>WinFsp'nin döndürdüğü bağlama noktasının sürücü harfi biçimi ("<c>\\.\X:</c>" → "X:").</summary>
    internal static string Letter(string mountPoint) =>
        mountPoint.StartsWith(RegisteredPrefix, StringComparison.Ordinal) ? mountPoint[RegisteredPrefix.Length..] : mountPoint;

    /// <summary>Denenecek harfler, sırasıyla.</summary>
    public static IReadOnlyList<char> Order { get; } = [.. Enumerable.Range(0, 'T' - 'F' + 1).Select(i => (char)('T' - i)),
        .. Enumerable.Range('U', 'Z' - 'U' + 1).Select(i => (char)i)];

    /// <summary>
    /// Disk görüntülerinin harfleri (1.9.8): M'den geriye H'ye, sonra N'den ileri, en son G ve F. Görüntünün harfi yalnız kullanıcının oturumundadır:
    /// hizmet onu görmez ve T'den geriye seçer, Windows da USB diske en küçük boş harfi verir; ortadan başlamak ikisinin de üstünü örtmez.
    /// </summary>
    public static IReadOnlyList<char> ImageOrder { get; } = [.. "MLKJIHNOPQRSTUVWXYZGF"];

    /// <summary>
    /// <paramref name="usedMask"/> (bit 0 = A:, <c>GetLogicalDrives</c> biçimi) dışındaki ilk harf ("T:" biçiminde); yoksa null.
    /// </summary>
    public static string? Pick(uint usedMask, IReadOnlyList<char>? order = null)
    {
        foreach (char c in order ?? Order)
            if ((usedMask & (1u << (c - 'A'))) == 0) return c + ":";
        return null;
    }

    /// <summary>
    /// <paramref name="fs"/>'i bağlar: <paramref name="mountPoint"/> verilmişse oraya; null ise seçilen harfe (harf arada
    /// kapılırsa sıradaki, en çok <see cref="MaxAttempts"/> deneme; her denemede YENİ host, başarısız host bırakılır). Başarısızsa
    /// <see cref="ApfsException"/> (<c>Fs.MountFailed</c> ya da <c>Fs.NoFreeDriveLetter</c>); WinFsp yüklenemezse onun istisnası
    /// olduğu gibi geçer (çağıran anlaşılır iletiye çevirir).
    /// </summary>
    /// <param name="registered">1.9.4: seçilen harf Bağlama Yöneticisi'ne kayıtlı bağlanır (<c>\\.\X:</c>; Windows birime
    /// GUID verir, Geri Dönüşüm Kutusu kurar). Yönetici/SYSTEM ister: kayıt olmazsa (yöneticisiz süreçte erişim reddi ya da başka
    /// bir hata) aynı harf düz biçimde denenir ve <paramref name="onPlainFallback"/> kayıt denemesinin durum koduyla çağrılır.</param>
    internal static FileSystemHost MountHost(FileSystemBase fs, string? mountPoint, bool registered = false, Action<int>? onPlainFallback = null,
        IReadOnlyList<char>? order = null)
    {
        if (mountPoint is not null)
        {
            int st = TryMount(fs, mountPoint, out var h);
            return h ?? throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Fs.MountFailed", st));
        }
        uint tried = 0;
        int status = 0;
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            string? letter = Pick(GetLogicalDrives() | tried, order);
            if (letter is null) break;
            FileSystemHost? host;
            if (registered)
            {
                status = TryMount(fs, RegisteredPrefix + letter, out host);
                if (host is not null) return host;
                // Kayıt hangi nedenle olursa olsun olmadı (yöneticisiz süreçte ACCESS_DENIED; Bağlama Yöneticisi hatası…): bu bağlama
                // kutusuz sürer, AYNI harf düz biçimde denenir (Opus incelemesi: yalnız ACCESS_DENIED'de düşülseydi başka bir kayıt
                // hatası "Yazmaya izin ver"i 1.9.3'te çalışırken bozardı). Kutu bir daha denenmez.
                registered = false;
                onPlainFallback?.Invoke(status);
                status = TryMount(fs, letter, out host);
            }
            else status = TryMount(fs, letter, out host);
            if (host is not null) return host;
            tried |= 1u << (letter[0] - 'A');
        }
        if (tried == 0) throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Fs.NoFreeDriveLetter"));
        throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Fs.MountFailed", status));
    }

    private static int TryMount(FileSystemBase fs, string mountPoint, out FileSystemHost? host)
    {
        var h = new FileSystemHost(fs);
        int status;
        try
        {
            status = h.Mount(mountPoint, null, false, 0);
        }
        catch
        {
            h.Dispose();
            throw;
        }
        if (status == 0)
        {
            host = h;
            return 0;
        }
        h.Dispose();
        host = null;
        return status;
    }

    [DllImport("kernel32.dll")] private static extern uint GetLogicalDrives();
}
