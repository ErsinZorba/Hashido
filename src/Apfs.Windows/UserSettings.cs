using System.Globalization;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Microsoft.Win32;

namespace Apfs.Windows;

/// <summary>
/// Tepsinin kullanıcı başına ayarları (dil ile aynı anahtar: <see cref="LanguageSetting.KeyPath"/>, HKCU). Kayıt okunamazsa
/// varsayılanlar geçerlidir; yazılamazsa sessizce geçilir (ayar bir sonraki açılışta yine sorulur/varsayılan kalır).
/// </summary>
public static class UserSettings
{
    private const string ReportsValue = "Reports";             // DWORD 1/0; yok = onay penceresi henüz cevaplanmadı
    private const string UpdateNotifyValue = "UpdateNotify";   // DWORD 1/0; yok = açık
    private const string UpdateLastCheckValue = "UpdateLastCheck"; // metin, ISO 8601 UTC
    private const string UpdateNotifiedValue = "UpdateNotified";   // metin, en son bildirilen sürüm ("1.4.0")
    private const string UpdateUrlValue = "UpdateUrl";             // metin, o sürümün Release sayfası

    /// <summary>
    /// Otomatik raporlama onayı: true/false, cevaplanmadıysa null (o hâlde hiçbir şey toplanmaz ve gönderilmez). Yazılamazsa
    /// (1.9.1) seçilen değer bu süreç boyunca yine geçerlidir (hizmete o gider; kayıttaki eski değer geri okunmaz): "Hayır" diyen
    /// kullanıcının raporları, kayıt defteri yazılamadı diye gönderilmeye devam etmesin.
    /// </summary>
    public static bool? ReportsConsent
    {
        get => _consentUnsaved ? _consentThisRun : ReadInt(ReportsValue) is int v ? v != 0 : null;
        set => SetReportsConsent(value);
    }

    private static bool _consentUnsaved;
    private static bool? _consentThisRun;

    /// <inheritdoc cref="ReportsConsent"/>
    /// <returns>Kayda yazıldı.</returns>
    public static bool SetReportsConsent(bool? value)
    {
        bool ok = Write(ReportsValue, value is null ? null : value.Value ? 1 : 0);
        if (value is not null) ReportsAskedRound = Tray.ConsentPrompt.Round; // Ayarlar'dan verilen cevap da cevaptır
        _consentThisRun = value;
        _consentUnsaved = !ok;
        return ok;
    }

    private const string ReportsAskedValue = "ReportsAsked"; // DWORD, cevaplanan onay sorusunun sürümü (1.9.9; Tray.ConsentPrompt.Round)
    private static int _askedThisRun;

    /// <summary>Son cevaplanan (ya da ikinci kez sorulup kapatılan) onay sorusunun sürümü; 0 = kayıt yok (1.9.8 ve öncesi). Yazılamazsa bu süreç boyunca geçerlidir.</summary>
    public static int ReportsAskedRound
    {
        get => Math.Max(_askedThisRun, ReadInt(ReportsAskedValue) ?? 0);
        set => _askedThisRun = Write(ReportsAskedValue, value) ? 0 : value;
    }

    /// <summary>"Yeni sürüm var" bildirimi (varsayılan açık).</summary>
    public static bool UpdateNotify
    {
        get => ReadInt(UpdateNotifyValue) is not 0;
        set => SetUpdateNotify(value);
    }

    /// <returns>Kayda yazıldı (1.9.1: Ayarlar kaydedilemeyeni söyler).</returns>
    public static bool SetUpdateNotify(bool value) => Write(UpdateNotifyValue, value ? 1 : 0);

    public static DateTime? UpdateLastCheckUtc
    {
        get => ReadString(UpdateLastCheckValue) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        set => Write(UpdateLastCheckValue, value?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
    }

    public static string? UpdateNotifiedVersion
    {
        get => ReadString(UpdateNotifiedValue);
        set => Write(UpdateNotifiedValue, value);
    }

    public static string? UpdateUrl
    {
        get => ReadString(UpdateUrlValue);
        set => Write(UpdateUrlValue, value);
    }

    private const string UpdateAutoInstallValue = "UpdateAutoInstall";   // DWORD 1/0; yok = açık (1.8.0)
    private const string UpdateDeclinedVersionValue = "UpdateDeclinedVersion"; // metin, reddedilen/uygulanamayan sürüm
    private const string UpdateDeclinedUtcValue = "UpdateDeclinedUtc";         // metin, ISO 8601 UTC

    /// <summary>
    /// Güncellemeleri kendiliğinden indir ve kur (1.8.0; varsayılan açık, kullanıcı kararı 2026-11-17). Yalnız
    /// <see cref="UpdateNotify"/> da açıkken geçerlidir (Ayarlar'da ona bağlı).
    /// </summary>
    public static bool UpdateAutoInstall
    {
        get => ReadInt(UpdateAutoInstallValue) is not 0;
        set => SetUpdateAutoInstall(value);
    }

    /// <returns>Kayda yazıldı.</returns>
    public static bool SetUpdateAutoInstall(bool value) => Write(UpdateAutoInstallValue, value ? 1 : 0);

    /// <summary>Kendiliğinden kurulumu reddedilen (izin verilmedi, setup hata verdi) ya da uygulanamayan son sürüm.</summary>
    public static string? UpdateDeclinedVersion
    {
        get => ReadString(UpdateDeclinedVersionValue);
        set => Write(UpdateDeclinedVersionValue, value);
    }

    private const string UpdateReadyValue = "UpdateReady"; // metin, "hazır, Kur'a basabilirsiniz" balonu gösterilen sürüm (1.9.0)

    /// <summary>Kendiliğinden kurulumu takılı disk beklettiği için "hazır" balonu gösterilen son sürüm (sürüm başına bir balon).</summary>
    public static string? UpdateReadyAnnounced
    {
        get => ReadString(UpdateReadyValue);
        set => Write(UpdateReadyValue, value);
    }

    private const string UpdateReportedValue = "UpdateReported"; // metin, ";" ile ayrılmış "<sürüm>:<sonuç>.<kod>" (1.9.3)

    /// <summary>
    /// Rapor kuyruğuna yazılmış <c>update</c> olaylarının anahtarları (1.9.3; aynı sürüm ve sonuç bir kez raporlanır). Sıra eskiden yeniye.
    /// </summary>
    public static string? UpdateReported
    {
        get => ReadString(UpdateReportedValue);
        set => Write(UpdateReportedValue, value);
    }

    private const string UpdateTriggerValue = "UpdateTrigger"; // metin: "manual" | "auto" (1.9.5)

    /// <summary>
    /// İzin penceresiyle başlatılan son setup'ı kim başlattı (1.9.5): setup tepsiyi kapatır, yeni tepsi <c>--updated</c>'la açılınca
    /// <c>update ok</c>/<c>NotApplied</c> olayı tetiği buradan alır, sonra silinir.
    /// </summary>
    public static string? UpdateTrigger
    {
        get => ReadString(UpdateTriggerValue);
        set => Write(UpdateTriggerValue, value);
    }

    private const string WinFspReportedValue = "WinFspReported"; // metin: "WinFsp yüklenemiyor" olayını yazan sürüm (1.9.5)

    /// <summary>
    /// Hizmetin WinFsp yüzünden başlamadığını kuyruğa yazmış son sürüm (1.9.5): olay kurulu sürüm başına bir kez gider.
    /// Kaldırma bırakır (yeniden kurulumda WinFsp de kurulur; aynı sürümde yine eksikse ikinci olay gerekmez).
    /// </summary>
    public static string? WinFspReported
    {
        get => ReadString(WinFspReportedValue);
        set => Write(WinFspReportedValue, value);
    }

    private const string UpdateFailedValue = "UpdateFailed"; // metin, ISO 8601 UTC: son yanıtsız denetim (1.9.3); yanıt gelince silinir

    /// <summary>
    /// Son yanıtsız güncelleme denetiminin anı (1.9.3): yanıtsız denetim <see cref="UpdateLastCheckUtc"/>'yi ilerletmez; bu değer tepsi
    /// yeniden başlasa da açılış ve ana pencere denetimlerini bir saat bekletir. Yanıt alınınca silinir.
    /// </summary>
    public static DateTime? UpdateFailedUtc
    {
        get => ReadString(UpdateFailedValue) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        set => Write(UpdateFailedValue, value?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
    }

    private const string UpdateCheckedByValue = "UpdateCheckedBy"; // metin, "1.9.5": UpdateLastCheck/UpdateFailed damgalarını yazan sürüm (1.9.5)

    /// <summary>
    /// <see cref="UpdateLastCheckUtc"/> ve <see cref="UpdateFailedUtc"/>'yi yazan sürüm (1.9.5, surum195Plan P1.1). Kurulu sürümden farklıysa
    /// iki damga yok sayılır: 1.9.4'ün "güncel" denetiminden hemen sonra kurulan 1.9.2 bir gün hiç sormuyordu (ölçüldü 2026-12-11).
    /// </summary>
    public static string? UpdateCheckedBy
    {
        get => ReadString(UpdateCheckedByValue);
        set => Write(UpdateCheckedByValue, value);
    }

    /// <summary><see cref="UpdateDeclinedVersion"/>'ın kaydedildiği an (24 saat o sürüm kendiliğinden önerilmez).</summary>
    public static DateTime? UpdateDeclinedUtc
    {
        get => ReadString(UpdateDeclinedUtcValue) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        set => Write(UpdateDeclinedUtcValue, value?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
    }

    private const string NotificationsValue = "Notifications"; // metin: "all" | "important" | "off" (1.8.0); yok = all

    /// <summary>
    /// Tepsi balonları (1.8.0, kullanıcı kararı 2026-11-22: "tam kontrol"): hepsi (varsayılan), yalnız önemliler (uyarı/hata ve
    /// kullanıcının başlattığı işin sonucu) ya da hiçbiri. Değer yoksa ya da bilinmiyorsa → hepsi. Karar <see cref="Tray.TrayModel.ShowsNotice"/>.
    /// </summary>
    public static NotificationMode Notifications
    {
        get => ParseNotifications(ReadString(NotificationsValue));
        set => SetNotifications(value);
    }

    /// <returns>Kayda yazıldı.</returns>
    public static bool SetNotifications(NotificationMode value) =>
        Write(NotificationsValue, value switch { NotificationMode.Important => "important", NotificationMode.Off => "off", _ => "all" });

    private static NotificationMode ParseNotifications(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "important" => NotificationMode.Important,
        "off" => NotificationMode.Off,
        _ => NotificationMode.All,
    };

    private const string FirstRunValue = "FirstRunUtc";        // metin, ISO 8601 UTC: tepsinin ilk çalıştığı an (1.9.5)
    private const string UsageDaysValue = "UsageDays";         // metin, "<sayı>;<yyyy-MM-dd>": disk bağlı görülen ayrı gün sayısı ve son gün (1.9.5)
    private const string SupportPromptValue = "SupportPrompt"; // metin, "done": destek satırı kapatıldı ya da tıklandı (1.9.5)

    /// <summary>Tepsinin ilk çalıştığı an (1.9.5, destek satırı; <see cref="Tray.SupportPrompt"/>). Kaldırma bırakır.</summary>
    public static DateTime? FirstRunUtc
    {
        get => ReadString(FirstRunValue) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        set => Write(FirstRunValue, value?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
    }

    /// <summary>Disk bağlı görülen ayrı günler: "&lt;sayı&gt;;&lt;son gün yyyy-MM-dd&gt;" (1.9.5; <see cref="Tray.SupportPrompt"/>).</summary>
    public static string? UsageDays
    {
        get => ReadString(UsageDaysValue);
        set => Write(UsageDaysValue, value);
    }

    /// <summary>Destek satırı bitti mi (1.9.5): kapatıldı (×) ya da "Sponsor ol" tıklandı; bir daha gösterilmez.</summary>
    public static bool SupportPromptDone
    {
        get => ReadString(SupportPromptValue) == "done";
        set => Write(SupportPromptValue, value ? "done" : null);
    }

    private const string TrayHintShownValue = "TrayHintShown"; // DWORD 1; yok = gösterilmedi

    /// <summary>
    /// "Program tepside çalışmaya devam ediyor" ipucu gösterildi mi (1.6.3): kullanıcı başına bir kez, kalıcı (önceden her
    /// oturumda ana pencerenin ilk kapatılışında çıkıyordu).
    /// </summary>
    public static bool TrayHintShown
    {
        get => ReadInt(TrayHintShownValue) is int v && v != 0;
        set => Write(TrayHintShownValue, value ? 1 : null);
    }

    /// <summary>
    /// Tepsinin tasarımı (1.6.0): sade Windows 11 (varsayılan, kullanıcı kararı 2026-11-15; 1.6.x'te marka) ya da 橋戸 marka.
    /// Yalnız "brand" markadır; değer yoksa ya da bilinmiyorsa → Windows 11.
    /// </summary>
    public static AppDesign Design
    {
        get => ParseDesign(ReadString(DesignValue));
        set => SetDesign(value);
    }

    /// <returns>Kayda yazıldı (yazılamadıysa tasarım için yeniden başlamak boşunadır).</returns>
    public static bool SetDesign(AppDesign value) => Write(DesignValue, value == AppDesign.Windows ? "windows" : "brand");

    /// <summary>Tepsinin teması (1.6.0): Windows'a uy (varsayılan), açık ya da koyu. Bilinmeyen değer → Windows'a uy.</summary>
    public static ThemeMode ThemeMode
    {
        get => ParseTheme(ReadString(ThemeValue));
        set => SetThemeMode(value);
    }

    /// <returns>Kayda yazıldı.</returns>
    public static bool SetThemeMode(ThemeMode value) => Write(ThemeValue, value switch { ThemeMode.Light => "light", ThemeMode.Dark => "dark", _ => "system" });

    /// <summary>
    /// <see cref="Design"/>'ı okur; false = kayıt OKUNAMADI (değer yoksa true + varsayılan). Çalışırken tema yeniden başlaması
    /// geçici bir okuma hatasını değişiklik saymasın diye (gidip gelen yeniden başlama).
    /// </summary>
    public static bool TryReadDesign(out AppDesign design)
    {
        bool ok = TryRead(DesignValue, out var v);
        design = ParseDesign(v as string);
        return ok;
    }

    /// <summary><see cref="ThemeMode"/>'u okur; false = kayıt okunamadı (bkz. <see cref="TryReadDesign"/>).</summary>
    public static bool TryReadThemeMode(out ThemeMode mode)
    {
        bool ok = TryRead(ThemeValue, out var v);
        mode = ParseTheme(v as string);
        return ok;
    }

    private const string DesignValue = "Design"; // metin: "brand" | "windows"
    private const string DesignDefaultValue = "DesignDefault"; // DWORD 2 = 1.6.2 varsayılan tasarım geçişi yapıldı

    /// <summary>
    /// 1.6.2 geçişi (kullanıcı kararı 2026-11-15), kullanıcı başına BİR KEZ: 1.6.0/1.6.1 Ayarlar'da tasarım ya da tema
    /// değişince ikisini birlikte yazıyordu, kayıtlı "brand" bilinçli seçimden ayırt edilemiyor → bir kez Windows 11 yapılır ve
    /// işaretlenir. Sonra Hashido'yu seçen markada kalır. Kayıt okunamazsa hiçbir şey yapılmaz (sonraki açılışta yeniden denenir).
    /// İşaret ÖNCE yazılır; yazılamazsa tasarıma dokunulmaz (1.9.0: yoksa geçiş her açılışta yeniden koşup arada seçilen
    /// Hashido'yu yine Windows 11 yapardı).
    /// Tepsi paleti ilk kez okumadan önce çağrılmalı.
    /// </summary>
    public static void MigrateDesignDefault() => MigrateDesignDefault(Write);

    internal static void MigrateDesignDefault(Func<string, object?, bool> write)
    {
        if (!TryRead(DesignDefaultValue, out var done) || done is int) return;
        if (!TryRead(DesignValue, out var design)) return;
        if (!write(DesignDefaultValue, 2)) return;
        if (design is string s && string.Equals(s.Trim(), "brand", StringComparison.OrdinalIgnoreCase)) write(DesignValue, "windows");
    }
    private const string ThemeValue = "Theme";   // metin: "system" | "light" | "dark"

    private static AppDesign ParseDesign(string? s) =>
        string.Equals(s?.Trim(), "brand", StringComparison.OrdinalIgnoreCase) ? AppDesign.Brand : AppDesign.Windows;

    private static ThemeMode ParseTheme(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "light" => ThemeMode.Light,
        "dark" => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    private const string RecycleBinValue = "RecycleBin";         // DWORD 1/0; yok = açık (1.9.4)
    private const string RecycleVolumesValue = "RecycleVolumes"; // metin, ";" ile ayrılmış "{GUID}" (1.9.4)

    /// <summary>
    /// Yazmaya açılan diskte silinen dosyalar Windows'un Geri Dönüşüm Kutusu'na gitsin (1.9.4; varsayılan AÇIK, kullanıcı kararı
    /// 2026-12-07). Yazmayı AÇAN kullanıcının ayarı; "Yazmaya izin ver" isteğiyle hizmete gider, sonraki yazmaya açışta geçerli olur.
    /// </summary>
    public static bool RecycleBin
    {
        get => ReadInt(RecycleBinValue) is not 0;
        set => SetRecycleBin(value);
    }

    /// <returns>Kayda yazıldı.</returns>
    public static bool SetRecycleBin(bool value) => Write(RecycleBinValue, value ? 1 : 0);

    /// <summary>
    /// Bu kullanıcının gördüğü kutulu (Bağlama Yöneticisi'ne kayıtlı) birimlerin GUID'leri (<see cref="Tray.RecycleVolumeKeys"/>):
    /// birim gidince Gezgin'in o GUID için bıraktığı kayıtlar silinir (tepsi kapalıyken gidenler sonraki açılışta).
    /// </summary>
    public static string? RecycleVolumes
    {
        get => ReadString(RecycleVolumesValue);
        set => Write(RecycleVolumesValue, value);
    }

    private const string NoticeCursorValue = "NoticeCursor"; // metin "<hizmet çalışması>|<son bildirim kimliği>" (1.9.4)

    /// <summary>
    /// Tepsinin gördüğü son hizmet bildirimi (1.9.4): tepsi yeniden açılınca kapalıyken gelenleri gösterir, gösterdiğini yinelemez
    /// (<see cref="Tray.AppController.MissedNotices"/>). Geliştirme kanalında kanal adına göre ayrı değer (kurulu tepsininkine karışmasın).
    /// </summary>
    public static Tray.NoticeCursor? NoticeCursor
    {
        get => Tray.NoticeCursor.Parse(ReadString(NoticeCursorName));
        set => Write(NoticeCursorName, value?.ToString());
    }

    private static string NoticeCursorName => ForChannel(NoticeCursorValue);

    /// <summary>Geliştirme kanalında ayrı değer: deneme, aynı hesaptaki kurulu tepsinin kaydını değiştirmesin.</summary>
    private static string ForChannel(string name) => PipeProtocol.PipeName == PipeProtocol.DefaultPipeName ? name : name + "." + PipeProtocol.PipeName;

    // ---- "Sorunu bildir" (1.9.9; Tray.ProblemDesk) ----

    private const string ProblemWindowValue = "ProblemWindow";       // DWORD 1/0; yok = açık
    private const string ProblemsAskedValue = "ProblemsAsked";       // metin, ";" ile ayrılmış sorun imzaları (son 30)
    private const string ProblemLastAskedValue = "ProblemLastAsked"; // metin, ISO 8601 UTC: kendiliğinden açılan son pencere

    /// <summary>Bir sorun çıkınca bildirmek isteyip istemediği sorulsun (varsayılan açık).</summary>
    public static bool ProblemWindow => ReadInt(ForChannel(ProblemWindowValue)) is not 0;

    /// <returns>Kayda yazıldı.</returns>
    public static bool SetProblemWindow(bool value) => Write(ForChannel(ProblemWindowValue), value ? 1 : 0);

    /// <summary>Sorulmuş sorunların imzaları (<see cref="Reporting.ProblemPolicy.Signature"/>). Yazılamazsa bu süreç boyunca geçerlidir: aynı sorun durmadan sorulmasın.</summary>
    public static string? ProblemsAsked
    {
        get => _problemsThisRun ?? ReadString(ForChannel(ProblemsAskedValue));
        set => _problemsThisRun = Write(ForChannel(ProblemsAskedValue), value) ? null : value;
    }

    private static string? _problemsThisRun;

    public static DateTime? ProblemLastAskedUtc
    {
        get => ReadUtc(ForChannel(ProblemLastAskedValue));
        set => Write(ForChannel(ProblemLastAskedValue), value?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
    }

    private const string CrashRestartValue = "CrashRestart"; // metin, ISO 8601 UTC: çökünce son yeniden açılış

    /// <summary>Tepsinin çöktükten sonra kendini son açtığı an (<see cref="Tray.CrashRestart"/>).</summary>
    public static DateTime? CrashRestartUtc => ReadUtc(ForChannel(CrashRestartValue));

    /// <returns>Kayda yazıldı.</returns>
    public static bool SetCrashRestart(DateTime utc) => Write(ForChannel(CrashRestartValue), utc.ToString("o", CultureInfo.InvariantCulture));

    private static DateTime? ReadUtc(string name) =>
        ReadString(name) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static object? Read(string name) => TryRead(name, out var v) ? v : null;

    /// <summary>Değeri okur; false yalnız kayıt okunamadığında (yetki, G/Ç). Anahtar ya da değer yoksa true + null.</summary>
    private static bool TryRead(string name, out object? value)
    {
        try
        {
            using var key = DataPaths.OpenUserKeyForRead(LanguageSetting.KeyPath); // taşınmadıysa eski anahtar (1.9.2)
            value = key?.GetValue(name);
            return true;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            value = null;
            return false;
        }
    }

    private static int? ReadInt(string name) => Read(name) is int v ? v : null;

    private static string? ReadString(string name) => Read(name) as string;

    /// <summary>Test kancası: değer adı için true dönerse yazma kayıt defteri hatası gibi başarısız olur (dil seçimi: "Language").</summary>
    internal static Func<string, bool>? WriteFault { get; set; }

    /// <returns>Yazıldı (yetki/G/Ç hatası sessizce yutulur: false).</returns>
    private static bool Write(string name, object? value)
    {
        if (WriteFault?.Invoke(name) == true) return false;
        DataPaths.BeforeUserKeyWrite(LanguageSetting.KeyPath); // eski adlı anahtar taşınmadıysa önce o (1.9.2)
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(LanguageSetting.KeyPath);
            if (value is null) key.DeleteValue(name, throwOnMissingValue: false);
            else key.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
            return true;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }
}

/// <summary>Tepsinin görünümü: 橋戸 marka ya da sade Windows 11 (renk, yazı tipi, düğme davranışı; yerleşim aynı).</summary>
public enum AppDesign { Brand, Windows }

/// <summary>Tepsinin teması: Windows'un uygulama modunu izle, ya da hep açık / hep koyu.</summary>
public enum ThemeMode { System, Light, Dark }

/// <summary>Hangi tepsi balonları gösterilir (1.8.0): hepsi, yalnız önemliler, hiçbiri.</summary>
public enum NotificationMode { All, Important, Off }
