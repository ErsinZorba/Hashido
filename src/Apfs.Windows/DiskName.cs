using System.Text;

namespace Apfs.Windows;

/// <summary>
/// Disk başlığındaki aygıt adı (1.9.6): aygıtın bildirdiği üretici + ürün adı ("KIOXIA EXCERIA PLUS G2") başlıkta ancak
/// ANLAMLIYSA kullanılır; değilse bugünkü numaralı başlık ("Disk 2 (931 GB)") kalır. Ad dış veridir: denetim/yön karakterleri
/// atılır, boşluklar tekleşir, en çok <see cref="MaxChars"/> karakter. Saf (testli: <c>DiskNameTests</c>).
/// </summary>
public static class DiskName
{
    public const int MaxChars = 40;

    /// <summary>Yalnız bunlardan (ve rakam/noktalamadan) oluşan ad bir şey söylemez ("USB Mass Storage Device", "Generic SD/MMC").</summary>
    private static readonly HashSet<string> GenericWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "generic", "usb", "mass", "storage", "device", "disk", "external", "sata", "scsi", "nvme", "uas", "bridge", "ata", "ide",
        "flash", "drive", "hdd", "ssd", "sd", "mmc", "card", "reader", "media", "multi", "msft",
    };

    /// <summary>USB köprü yongası üreticileri: kutunun içindeki sürücünün değil köprünün adı ("ASMT 2115", "JMicron Generic", "Realtek RTL9210").</summary>
    private static readonly string[] BridgePrefixes = ["asmedia", "asmt", "jmicron", "jms", "realtek", "rtl", "vli"];

    /// <summary>Başlıkta kullanılacak temizlenmiş ad; anlamsızsa (boş, çok kısa, yalnız genel sözcük, köprü yongası, sanal disk) null.</summary>
    public static string? Meaningful(string? raw)
    {
        if (raw is null) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsControl(c) || Apfs.Util.TextSafety.IsUnsafe(c) || char.IsWhiteSpace(c) ? ' ' : c);
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        // Üretici ürün adının başında da yazıyorsa bir kez ("Samsung Samsung Portable SSD")
        if (words.Count >= 2 && words[1].Equals(words[0], StringComparison.OrdinalIgnoreCase)) words.RemoveAt(0);
        // Baştaki genel sözcükler (SATA sürücünün "ATA" üreticisi, "USB SanDisk …") anlamlı bir sözcük kalıyorsa atılır
        while (words.Count > 1 && IsGeneric(words[0]) && words.Skip(1).Any(w => !IsGeneric(w))) words.RemoveAt(0);
        string name = string.Join(' ', words);
        if (name.Length < 3) return null;
        if (name.Contains("virtual disk", StringComparison.OrdinalIgnoreCase)) return null;
        if (words.Any(w => w.Equals("via", StringComparison.OrdinalIgnoreCase)
                || BridgePrefixes.Any(p => w.StartsWith(p, StringComparison.OrdinalIgnoreCase)))) return null;
        if (words.All(IsGeneric)) return null;
        return Apfs.Util.TextClamp.WithEllipsis(name, MaxChars);
    }

    /// <summary>Harfleri (rakam ve noktalama atılınca) genel bir sözcük ya da hiç harfi yok ("USB3.0" → "usb", "2.0" → "").</summary>
    private static bool IsGeneric(string word)
    {
        string letters = new(word.Where(char.IsLetter).ToArray());
        if (letters.Length == 0) return true;
        // "SD/MMC", "USB-Stick" gibi birleşikler: parçaların hepsi genelse genel
        var parts = word.Split(['/', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => new string(p.Where(char.IsLetter).ToArray())).Where(p => p.Length > 0).ToList();
        return parts.Count > 0 && parts.All(GenericWords.Contains) || GenericWords.Contains(letters);
    }
}
