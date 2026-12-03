using System.Globalization;
using Apfs.Localization;
using Microsoft.Win32;

namespace Apfs.Windows.Localization;

/// <summary>
/// Kullanıcının elle seçtiği arayüz dili (HKCU\Software\Hashido, "Language"; 1.9.1'e dek eski adlı anahtar — taşınmadıysa
/// okurken o, <see cref="DataPaths.LegacyUserKeyPath"/>). Değer yoksa ya da geçersizse Windows'un görüntü dili kullanılır.
/// </summary>
public static class LanguageSetting
{
    public const string DefaultKeyPath = DataPaths.UserKeyPath;
    private const string ValueName = "Language";

    /// <summary>Kayıt yolu; yalnız testler değiştirir.</summary>
    public static string KeyPath { get; set; } = DefaultKeyPath;

    /// <summary>Kayıtlı ve desteklenen dil; yoksa null ("Windows dili").</summary>
    public static CultureInfo? Load()
    {
        try
        {
            using var key = DataPaths.OpenUserKeyForRead(KeyPath);
            return Languages.Resolve(key?.GetValue(ValueName) as string);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    /// <summary>
    /// Seçimi kaydeder; null "Windows dili"ne döner (değer silinir). Kayıt yazılamazsa false + günlüğe tek satır (1.9.0: istisna
    /// dil menüsünden tepsiyi düşürüyordu; öbür ayarlar gibi).
    /// </summary>
    public static bool Save(CultureInfo? language) => Save(language, ServiceLog.Write);

    internal static bool Save(CultureInfo? language, Action<string> log)
    {
        if (UserSettings.WriteFault?.Invoke(ValueName) == true)
        {
            log(WinText.T("Language.SaveFailed", "test"));
            return false;
        }
        DataPaths.BeforeUserKeyWrite(KeyPath); // eski adlı anahtar taşınmadıysa önce o (1.9.2)
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            if (language is null) key.DeleteValue(ValueName, throwOnMissingValue: false);
            else key.SetValue(ValueName, language.Name, RegistryValueKind.String);
            return true;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            log(WinText.T("Language.SaveFailed", e.Message));
            return false;
        }
    }

    /// <summary>
    /// Geçerli arayüz dili: kayıtlı seçim, yoksa Windows'un görüntü dili (desteklenmiyorsa İngilizce). Süreç kendi dilini
    /// ayarlamadan önce çağrılmalıdır (sonra <see cref="CultureInfo.CurrentUICulture"/> artık Windows'unki değildir).
    /// </summary>
    public static CultureInfo Effective() =>
        Load() ?? Languages.Resolve(CultureInfo.CurrentUICulture) ?? CultureInfo.GetCultureInfo("en");
}
