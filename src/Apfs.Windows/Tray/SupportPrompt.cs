using System.Globalization;

namespace Apfs.Windows.Tray;

/// <summary>Destek satırının koşulları (o anki durum; <see cref="SupportPrompt.ShouldShow"/>).</summary>
/// <param name="FirstRunUtc">Tepsinin ilk çalıştığı an (yoksa gösterilmez).</param>
/// <param name="UsageDays">Disk bağlı görülen ayrı gün sayısı.</param>
/// <param name="Done">Daha önce kapatıldı ya da tıklandı.</param>
/// <param name="HasProblem">Listede o an sorun/uyarı satırı var (sorunlu birim, yazma reddi, az yer).</param>
/// <param name="UpdateVisible">"Güncellemeyi yükle" düğmesi görünüyor.</param>
public readonly record struct SupportState(DateTime? FirstRunUtc, int UsageDays, bool Done, bool HasProblem, bool UpdateVisible);

/// <summary>
/// "Hashido işinize yarıyor mu? Gelişimine destek olabilirsiniz." satırı (1.9.5, surum195Plan P2.4; kullanıcı kararı: BİR KEZ). Bildirim ya
/// da kutu değil, ana pencerede disk listesinin altında sakin bir satır; kapatınca ya da tıklayınca bir daha çıkmaz. Kayıtlar HKCU
/// (<see cref="UserSettings.FirstRunUtc"/>, <see cref="UserSettings.UsageDays"/>, <see cref="UserSettings.SupportPromptDone"/>).
/// </summary>
public static class SupportPrompt
{
    /// <summary>İlk çalıştırmadan en az bu kadar sonra.</summary>
    public static readonly TimeSpan MinAge = TimeSpan.FromDays(14);

    /// <summary>Disk bağlı görülen en az bu kadar ayrı gün.</summary>
    public const int MinUsageDays = 5;

    /// <summary>Destek adresi (koddaki tek adres; tarayıcıda açılır, uygulama istek yapmaz).</summary>
    public const string SponsorUrl = "https://github.com/sponsors/ErsinZorba";

    /// <summary>Satır gösterilsin mi: ≥ 14 gün, ≥ 5 kullanım günü, sorun satırı yok, güncelleme düğmesi yok, daha önce bitmedi. Saat geri alınmışsa: hayır.</summary>
    public static bool ShouldShow(SupportState s, DateTime nowUtc) =>
        !s.Done && !s.HasProblem && !s.UpdateVisible && s.UsageDays >= MinUsageDays
        && s.FirstRunUtc is { } first && first <= nowUtc && nowUtc - first >= MinAge;

    /// <summary>Kayıttaki durum + o anki liste.</summary>
    public static SupportState Current(bool hasProblem, bool updateVisible) =>
        new(UserSettings.FirstRunUtc, ParseUsage(UserSettings.UsageDays).Count, UserSettings.SupportPromptDone, hasProblem, updateVisible);

    /// <summary>
    /// Tepsi açılışında: ilk çalıştırma anı yoksa yazılır. Önceki sürümleri kullanmış kişi (<see cref="UserSettings.TrayHintShown"/> var) için
    /// 14 gün geriye yazılır: yalnız kullanım günü sayacı bekler.
    /// </summary>
    public static void EnsureFirstRun(DateTime nowUtc)
    {
        if (UserSettings.FirstRunUtc is not null) return;
        UserSettings.FirstRunUtc = UserSettings.TrayHintShown ? nowUtc - MinAge : nowUtc;
    }

    /// <summary>Bağlı disk görüldü: bugün (yerel gün) henüz sayılmadıysa sayaç bir artar.</summary>
    public static void RecordUsage(DateTime localToday)
    {
        var (count, last) = ParseUsage(UserSettings.UsageDays);
        string today = localToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (last == today) return;
        UserSettings.UsageDays = (Math.Min(count, 9999) + 1).ToString(CultureInfo.InvariantCulture) + ";" + today;
    }

    /// <summary>Kapatıldı ya da tıklandı: bir daha gösterilmez.</summary>
    public static void Finish() => UserSettings.SupportPromptDone = true;

    internal static (int Count, string? Last) ParseUsage(string? s)
    {
        var parts = (s ?? "").Split(';');
        return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? (n, parts[1]) : (0, null);
    }
}
