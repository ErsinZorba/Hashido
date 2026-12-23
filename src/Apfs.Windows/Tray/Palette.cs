using System.Drawing;
using System.Runtime.InteropServices;

namespace Apfs.Windows.Tray;

// ---- Paletler (1.6.0: iki tasarım × açık/koyu; winuiPlan P1'de Apfs.Tray.Ui.Theme'den taşındı, saf kısım) ----
// 橋戸 marka (1.5.0): kâğıt, mürekkep, tek vurgu zinober. Zinober (Shu) yalnız dikkat isteyen yerde: yazılabilir birim,
// dolmak üzere disk, sorun; "Güvenle çıkar" 1.9.6'dan turuncu (Eject); "Yazmaya izin ver" kincha (金茶). Windows 11: Fluent nötrleri + Windows'un
// vurgu rengi (AccentPalette). Denetimler rengi ROLDEN alır (Alert, Caution, Focus, Accent…), sabit renk yok.

/// <summary>
/// Renk takımı; dört palet aynı adları taşır. Roller: <see cref="Alert"/> sorun/uyarı (az boş alan, parola hatası,
/// Güvenle çıkar), <see cref="WritableMark"/> yazılabilir birim, <see cref="Caution"/> dikkatli eylem (Yazmaya izin ver),
/// <see cref="Focus"/> odak halkası, <see cref="Accent"/>/<see cref="OnAccent"/> birincil düğme ve işaretli kutu dolgusu
/// ve üstündeki işaret/metin, <see cref="Link"/> bağlantı metni, <see cref="Eject"/> "Güvenle çıkar" (1.9.6: kırmızı "sorun" gibi
/// görünmesin; sorun rengi ile dikkat rengi arasında turuncu, ikisinden de ≥ 10° ayrı). <see cref="Light"/>/<see cref="Dark"/> markadır.
/// </summary>
public sealed record Palette(Color Paper, Color Washi, Color Ink, Color InkSoft, Color Hair, Color Bar, Color Shu,
    Color Alert, Color WritableMark, Color Caution, Color Focus, Color Accent, Color OnAccent, Color Link, bool IsDark, AppDesign Design,
    Color Eject)
{
    /// <summary>
    /// Windows'un karşıtlık teması açık (1.9.9): bütün roller onun renklerinden (<see cref="WithContrast"/>); pencere markanın ve temanın öbür
    /// renklerini hiç ezmez. null = kapalı.
    /// </summary>
    public ContrastColors? Contrast { get; init; }

    public bool IsContrast => Contrast is not null;

    public static readonly Palette Light = Brand(false);
    public static readonly Palette Dark = Brand(true);

    private static Palette Brand(bool dark)
    {
        if (!dark)
        {
            Color paper = Hex(0xFBFAF7), ink = Hex(0x1E1C19), shu = Hex(0xC2412A);
            return new(paper, Hex(0xF5F2EC), ink, Hex(0x6B665E), Hex(0xDCD6CB), Hex(0x4A4640), shu,
                Alert: shu, WritableMark: shu, Caution: Hex(0x9A6200), Focus: shu, Accent: ink, OnAccent: paper, Link: ink,
                IsDark: false, Design: AppDesign.Brand, Eject: Hex(0xAD4E12));
        }
        Color dPaper = Hex(0x1B1A18), dInk = Hex(0xECE7DF), dShu = Hex(0xE4664C);
        return new(dPaper, Hex(0x141312), dInk, Hex(0x9D978D), Hex(0x34312C), Hex(0xBDB6AA), dShu,
            Alert: dShu, WritableMark: dShu, Caution: Hex(0xD9A44A), Focus: dShu, Accent: dInk, OnAccent: dPaper, Link: dInk,
            IsDark: true, Design: AppDesign.Brand, Eject: Hex(0xEE8A45));
    }

    /// <summary>Windows 11 (Fluent) paleti: nötrler sabit, vurgu Windows'un vurgu renginden.</summary>
    public static Palette Windows(bool dark, AccentColors accent)
    {
        if (!dark)
        {
            Color caution = Hex(0x9D5D00);
            return new(Hex(0xF3F3F3), Hex(0xFBFBFB), Hex(0x1A1A1A), Hex(0x5D5D5D), Hex(0xE5E5E5), accent.Dark1,
                Hex(0xC2412A), Alert: Hex(0xC42B1C), WritableMark: caution, Caution: caution, Focus: Hex(0x1A1A1A),
                Accent: accent.Dark1, OnAccent: Hex(0xFFFFFF), Link: accent.Dark2, IsDark: false, Design: AppDesign.Windows, Eject: Hex(0xB8440B));
        }
        Color dCaution = Hex(0xFCE100);
        return new(Hex(0x202020), Hex(0x2B2B2B), Hex(0xFFFFFF), Hex(0xC5C5C5), Hex(0x333333), accent.Light2,
            Hex(0xE4664C), Alert: Hex(0xFF99A4), WritableMark: dCaution, Caution: dCaution, Focus: Hex(0xFFFFFF),
            Accent: accent.Light2, OnAccent: Hex(0x000000), Link: accent.Light3, IsDark: true, Design: AppDesign.Windows, Eject: Hex(0xFF9B5E));
    }

    /// <summary>
    /// Karşıtlık temasında (1.9.9): metin ve çizgiler <c>WindowText</c>, zeminler <c>Window</c>, bağlantı <c>HotTrack</c>. Soluk metin de
    /// <c>WindowText</c>: Windows'un gri metni "etkin değil" demektir.
    /// </summary>
    private Palette WithContrast(ContrastColors c) => this with
    {
        Paper = c.Window, Washi = c.Window, Ink = c.WindowText, InkSoft = c.WindowText, Hair = c.WindowText, Bar = c.WindowText, Shu = c.WindowText,
        Alert = c.WindowText, WritableMark = c.WindowText, Caution = c.WindowText, Focus = c.WindowText, Accent = c.WindowText, OnAccent = c.Window,
        Link = c.HotTrack, Eject = c.WindowText, Contrast = c,
    };

    // "Sponsor ol" (1.9.5, kullanıcı 2026-12-12: göz alıcı olsun; iki seçenek arasından): Ayarlar'da DEGRADE (pembeden mercana, beyaz metin,
    // iki tasarımda ve iki temada aynı), ana penceredeki bir kezlik satırda YUMUŞAK (açık pembe zemin, pembe kenar, pembe kalp, metin mürekkep;
    // koyu temada mürdüm). Üzerine gelince ve basınca koyulaşır (saydamlık değil: metin her durumda ≥ 4,5 kalsın; PaletteTests).

    /// <summary>Degrade (Ayarlar): uçlar [başlangıç, bitiş]; üzerine gelince ve basınca koyu uçlar. Üstündeki metin <see cref="OnSponsorBold"/>.</summary>
    public (Color From, Color To) SponsorBold => (Hex(0xB8326F), Hex(0xC8473A));
    public (Color From, Color To) SponsorBoldPointerOver => (Hex(0xA62C64), Hex(0xB53F33));
    public (Color From, Color To) SponsorBoldPressed => (Hex(0x942758), Hex(0xA1382D));
    public Color OnSponsorBold => Hex(0xFFFFFF);

    /// <summary>Yumuşak (ana pencere): zemin, üzerine gelince, basınca, kenar ve kalp; metin <see cref="Ink"/>. Karşıtlıkta zemin ve metin ayrı
    /// kalır (düğme bir kez kurulup bu renklere bağlanır).</summary>
    public Color SponsorSoft => Contrast is { } c ? c.Window : IsDark ? Hex(0x3A2030) : Hex(0xFCEAF3);
    public Color SponsorSoftPointerOver => Contrast is { } c ? c.Window : IsDark ? Hex(0x452538) : Hex(0xF9DCEB);
    public Color SponsorSoftPressed => Contrast is { } c ? c.Window : IsDark ? Hex(0x4F2A40) : Hex(0xF5CFE3);
    public Color SponsorSoftBorder => Contrast is { } c ? c.WindowText : IsDark ? Hex(0x7A3D60) : Hex(0xEBB3D0);
    public Color SponsorHeart => Contrast is { } c ? c.WindowText : IsDark ? Hex(0xF07BB8) : Hex(0xBF3989);

    public static Color Hex(int rgb) => Color.FromArgb(255, Color.FromArgb(rgb));

    /// <summary>
    /// Saf palet seçimi: tasarım = <c>APFS_DEV_DESIGN</c> &gt; kayıtlı tasarım; koyu mu = <c>APFS_DEV_THEME</c> &gt; kayıtlı tema
    /// (açık/koyu) &gt; Windows'un uygulama modu; Windows tasarımında vurgu = AccentPalette. Okunamayan girdi (null): açılışta
    /// (<paramref name="current"/> null) varsayılan, çalışırken GEÇERLİ paletin değeri — geçici bir okuma hatası paleti
    /// değiştirip tepsiyi yeniden başlatmasın (sonraki okuma tutunca geri başlatırdı). Karşıtlık teması açıksa (1.9.9) renkler onun.
    /// </summary>
    public static Palette Resolve(PaletteInputs i, Palette? current)
    {
        var p = ResolveColors(i, current);
        return i.Contrast is { } c ? p.WithContrast(c) : p;
    }

    private static Palette ResolveColors(PaletteInputs i, Palette? current)
    {
        AppDesign design = i.DevDesign?.Trim().ToLowerInvariant() switch
        {
            "windows" => AppDesign.Windows,
            "brand" => AppDesign.Brand,
            _ => i.Design ?? current?.Design ?? AppDesign.Windows, // varsayılan Windows 11 (kullanıcı kararı 2026-11-15)
        };
        bool dark = i.DevTheme?.Trim().ToLowerInvariant() switch
        {
            "dark" => true,
            "light" => false,
            _ => i.Mode switch
            {
                ThemeMode.Light => false,
                ThemeMode.Dark => true,
                ThemeMode.System => i.SystemDark ?? current?.IsDark ?? false,
                // Tema ayarı okunamadı: çalışırken geçerli palet; açılışta varsayılan "Windows'a uy" (1.6.1: önceden açık)
                _ => current?.IsDark ?? i.SystemDark ?? false,
            },
        };
        if (design == AppDesign.Brand) return dark ? Dark : Light;
        AccentColors accent = i.Accent ?? (current is { Design: AppDesign.Windows, IsContrast: false } c && c.IsDark == dark
            ? (dark ? AccentColors.Default with { Light2 = c.Accent, Light3 = c.Link } : AccentColors.Default with { Dark1 = c.Accent, Dark2 = c.Link })
            : AccentColors.Default);
        return Windows(dark, accent);
    }

    /// <summary>Girdileri okuyup paleti seçer (<see cref="Resolve"/>). <paramref name="current"/>: çalışırken geçerli palet.</summary>
    public static Palette Effective(Palette? current = null) => Resolve(ReadInputs(), current);

    public static PaletteInputs ReadInputs() => ReadInputs(Ipc.PipeProtocol.PipeName != Ipc.PipeProtocol.DefaultPipeName);

    /// <param name="dev">Geliştirme kanalı (<c>--pipe</c> varsayılandan farklı): yalnız o zaman <c>APFS_DEV_THEME</c>/<c>APFS_DEV_DESIGN</c>
    /// okunur (1.9.1; kurulu tepside etkisiz, öbür geliştirme kancaları gibi).</param>
    internal static PaletteInputs ReadInputs(bool dev) => new(
        dev ? Environment.GetEnvironmentVariable("APFS_DEV_THEME") : null,
        dev ? Environment.GetEnvironmentVariable("APFS_DEV_DESIGN") : null,
        UserSettings.TryReadThemeMode(out var mode) ? mode : null,
        UserSettings.TryReadDesign(out var design) ? design : null,
        ReadHkcu(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", out var light)
            ? light is int v && v == 0 : null,
        ReadHkcu(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", out var accent)
            ? AccentColors.FromBytes(accent as byte[]) : null,
        dev && Environment.GetEnvironmentVariable("APFS_DEV_CONTRAST") == "1" ? ContrastColors.NightSky : ContrastColors.Read());

    /// <summary>HKCU değeri; false yalnız okunamadığında (anahtar/değer yoksa true + null).</summary>
    private static bool ReadHkcu(string path, string name, out object? value)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path);
            value = key?.GetValue(name);
            return true;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            value = null;
            return false;
        }
    }
}

/// <summary>
/// Windows'un vurgu renginin tonları (HKCU <c>…\Explorer\Accent\AccentPalette</c>, 8 × RGBA: [0] Light3, [1] Light2,
/// [4] Dark1, [5] Dark2). Fluent: açık temada dolgu Dark1, bağlantı Dark2; koyuda dolgu Light2, bağlantı Light3.
/// </summary>
public readonly record struct AccentColors(Color Light3, Color Light2, Color Dark1, Color Dark2)
{
    /// <summary>Değer yoksa ya da bozuksa: Windows'un varsayılan mavisi.</summary>
    public static readonly AccentColors Default = new(Palette.Hex(0x99EBFF), Palette.Hex(0x4CC2FF), Palette.Hex(0x0067C0), Palette.Hex(0x003E92));

    public static AccentColors FromBytes(byte[]? b)
    {
        if (b is not { Length: >= 32 }) return Default;
        Color At(int i) => Color.FromArgb(255, b[i * 4], b[i * 4 + 1], b[i * 4 + 2]);
        return new(At(0), At(1), At(4), At(5));
    }
}

/// <summary>
/// Paletin girdileri; null = o girdi OKUNAMADI (yetki/G/Ç hatası — değer yoksa varsayılan verilir, null değil).
/// <paramref name="DevTheme"/>/<paramref name="DevDesign"/> geliştirme kancaları (<c>APFS_DEV_THEME</c>, <c>APFS_DEV_DESIGN</c>).
/// <paramref name="Contrast"/>: karşıtlık teması KAPALIYSA null.
/// </summary>
public sealed record PaletteInputs(string? DevTheme, string? DevDesign, ThemeMode? Mode, AppDesign? Design, bool? SystemDark,
    AccentColors? Accent, ContrastColors? Contrast = null);

/// <summary>Windows'un karşıtlık temasının renkleri (1.9.9): pencere zemini, metni ve bağlantısı (kullanıcı onları kendisi de seçebilir).</summary>
public sealed record ContrastColors(Color Window, Color WindowText, Color HotTrack)
{
    /// <summary>Windows 11'in "Gece gökyüzü" teması (yalnız geliştirme: <c>APFS_DEV_CONTRAST=1</c>).</summary>
    public static readonly ContrastColors NightSky = new(Palette.Hex(0x000000), Palette.Hex(0xFFFFFF), Palette.Hex(0x8080FF));

    /// <summary>Şu anki tema; karşıtlık açık değilse null.</summary>
    public static ContrastColors? Read()
    {
        var info = new HIGHCONTRAST { cbSize = Marshal.SizeOf<HIGHCONTRAST>() };
        if (!SystemParametersInfoW(SPI_GETHIGHCONTRAST, info.cbSize, ref info, 0) || (info.dwFlags & HCF_HIGHCONTRASTON) == 0) return null;
        return new(Sys(COLOR_WINDOW), Sys(COLOR_WINDOWTEXT), Sys(COLOR_HOTLIGHT));

        static Color Sys(int index)
        {
            uint c = GetSysColor(index); // 0x00BBGGRR
            return Color.FromArgb(255, (int)(c & 0xFF), (int)(c >> 8 & 0xFF), (int)(c >> 16 & 0xFF));
        }
    }

    private const int SPI_GETHIGHCONTRAST = 0x42, HCF_HIGHCONTRASTON = 1, COLOR_WINDOW = 5, COLOR_WINDOWTEXT = 8, COLOR_HOTLIGHT = 26;

    [StructLayout(LayoutKind.Sequential)]
    private struct HIGHCONTRAST
    {
        public int cbSize, dwFlags;
        public IntPtr lpszDefaultScheme; // sahibi Windows, okunmaz
    }

    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(int action, int size, ref HIGHCONTRAST info, int flags);
    [DllImport("user32.dll")] private static extern uint GetSysColor(int index);
}
