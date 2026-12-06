using System.Text;

namespace Apfs.Util;

/// <summary>
/// macOS'ta geçerli olup Windows'ta yasak olan karakterleri Unicode özel kullanım alanına eşler (SFM, "Services for Mac" eşlemesi;
/// Windows'un ve macOS'un SMB paylaşımlarında Mac dosya adları için kullandığı standart). Örnek: "a:b" → "ab".
/// Böylece bu dosyalar Gezgin'de görünür, açılır ve NTFS'e kopyalanabilir.
/// </summary>
public static class WindowsNames
{
    private const string Forbidden = "\"*:<>?\\|"; // sırasıyla U+F020 … U+F027
    private const char TrailingSpace = '';
    private const char TrailingPeriod = '';

    /// <summary>APFS adını Windows'ta gösterilecek ada çevirir.</summary>
    public static string ToWindows(string name)
    {
        if (!NeedsMapping(name)) return name;
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c is >= '\u0001' and <= '\u001F') sb.Append((char)(0xF000 + c));
            else if (Forbidden.IndexOf(c) is int k and >= 0) sb.Append((char)(0xF020 + k));
            else sb.Append(c);
        }
        // Windows sondaki boşluk ve noktaları siler; bu yüzden sondakiler de eşlenir.
        for (int i = sb.Length - 1; i >= 0 && sb[i] is ' ' or '.'; i--)
            sb[i] = sb[i] == ' ' ? TrailingSpace : TrailingPeriod;
        return sb.ToString();
    }

    /// <summary>Windows'tan gelen adı APFS adına geri çevirir.</summary>
    public static string FromWindows(string name)
    {
        bool any = false;
        foreach (char c in name) if (c is >= '' and <= '') { any = true; break; }
        if (!any) return name;
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(c switch
            {
                >= '' and <= '' => (char)(c - 0xF000),
                >= '' and <= '' => Forbidden[c - 0xF020],
                TrailingSpace => ' ',
                TrailingPeriod => '.',
                _ => c,
            });
        }
        return sb.ToString();
    }

    /// <summary>
    /// Windows adı bir aygıt adı ADAYIYSA (CON, PRN, AUX, NUL, COM0–9, LPT0–9, COM¹²³, LPT¹²³) o adın uzunluğu, yoksa 0. En geniş
    /// (Windows 10) kural: adın İLK noktadan önceki bölümü, sondaki boşluklar atılarak, harf büyüklüğüne bakılmadan karşılaştırılır
    /// — <c>aux.txt</c>, <c>NUL.tar.gz</c> ve <c>con .a</c> de adaydır. Adayın bu makinede gerçekten aygıt sayılıp sayılmadığını
    /// <see cref="IsReserved"/> söyler.
    /// </summary>
    public static int DeviceNameLength(string windowsName)
    {
        if (windowsName.Length < 3 || (windowsName[0] | 0x20) is not ('c' or 'p' or 'a' or 'n' or 'l')) return 0;
        int end = windowsName.IndexOf('.');
        if (end < 0) end = windowsName.Length;
        while (end > 0 && windowsName[end - 1] == ' ') end--;
        if (end is not (3 or 4)) return 0;
        Span<char> up = stackalloc char[3];
        for (int i = 0; i < 3; i++) up[i] = windowsName[i] is >= 'a' and <= 'z' ? (char)(windowsName[i] - 32) : windowsName[i];
        if (end == 3) return up is "CON" or "PRN" or "AUX" or "NUL" ? 3 : 0;
        return up is "COM" or "LPT" && windowsName[3] is (>= '0' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3' ? 4 : 0;
    }

    /// <summary>
    /// Aday adın aygıt sayılıp sayılmadığını söyleyen kural. Varsayılan: BU Windows'un kendi yol çözümü (<see cref="OsResolvesToDevice"/>).
    /// Hangi adların ayrılmış olduğu Windows sürümüne göre değişir (ölçüm 2026-12-06: Windows 10 kuralında adayların hepsi; Windows 11
    /// 26300'de yalnız yalın <c>NUL</c>) — her makinede yalnız orada gerçekten açılamayan ad değiştirilir. Süreç genelinde değişimi
    /// yalnız geliştirme modu içindir (hizmetin <c>APFS_DEV_RESERVED_NAMES=all</c> kancası: bütün adaylar ayrılmış).
    /// </summary>
    public static Func<string, bool> ReservedRule { get; set; } = OsResolvesToDevice;

    /// <summary>Yalnız testler: bu akışta (iş parçacığı/async bağlamı) <see cref="ReservedRule"/> yerine geçen kural; paralel testleri etkilemez.</summary>
    internal static readonly AsyncLocal<Func<string, bool>?> RuleForThisFlow = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> OsAnswers = new(StringComparer.Ordinal);

    /// <summary>
    /// Windows bu adı bir klasörün içinde aygıta çeviriyor mu: tam yol <c>\\.\</c> ile başlıyorsa yol dosya sistemine ulaşmaz. Windows
    /// dışında (araçlar) hep false. Yanıtlar saklanır (aday adlar az; sınır aşılırsa sıfırlanır).
    /// </summary>
    internal static bool OsResolvesToDevice(string windowsName)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (OsAnswers.TryGetValue(windowsName, out bool known)) return known;
        bool device;
        try { device = Path.GetFullPath(@"C:\_\" + windowsName).StartsWith(@"\\.\", StringComparison.Ordinal); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { device = false; }
        if (OsAnswers.Count >= 4096) OsAnswers.Clear();
        OsAnswers[windowsName] = device;
        return device;
    }

    /// <summary>Bu makinede Windows bu adı aygıt sayıyor mu (aday + kural).</summary>
    public static bool IsReserved(string windowsName) =>
        DeviceNameLength(windowsName) > 0 && (RuleForThisFlow.Value ?? ReservedRule)(windowsName);

    /// <summary>
    /// Aygıt sayılan Windows adının gösterilecek biçimi: aygıt adının hemen ardına <c>_</c> (<c>CON</c> → <c>CON_</c>,
    /// <c>aux.txt</c> → <c>aux_.txt</c>, <c>NUL.tar.gz</c> → <c>NUL_.tar.gz</c>); 255 karakteri aşarsa sondan kısaltılır. Aygıt
    /// sayılmıyorsa ad olduğu gibi döner.
    /// </summary>
    public static string Unreserve(string windowsName)
    {
        if (!IsReserved(windowsName)) return windowsName;
        string shown = windowsName.Insert(DeviceNameLength(windowsName), "_");
        if (shown.Length > 255)
        {
            shown = shown[..(char.IsHighSurrogate(shown[254]) ? 254 : 255)];
            shown = shown.TrimEnd('.', ' '); // kısaltma sonu nokta/boşluk bırakmasın (Windows siler, ad açılamazdı)
        }
        return shown;
    }

    private static bool NeedsMapping(string name)
    {
        if (name.Length == 0) return false;
        if (name[^1] is ' ' or '.') return name is not "." and not "..";
        foreach (char c in name)
            if (c < ' ' || Forbidden.IndexOf(c) >= 0) return true;
        return false;
    }
}
