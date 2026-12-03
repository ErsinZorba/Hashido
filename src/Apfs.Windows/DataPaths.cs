using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Apfs.Windows;

/// <summary>
/// Programın veri yerleri (1.9.2): ProgramData'daki hizmet klasörü (günlük, rapor kuyruğu ve onayı), kullanıcının LOCALAPPDATA'sındaki
/// klasör (tepsi/CLI günlüğü, tepsinin rapor kuyruğu, indirilen güncellemeler) ve kullanıcı ayarları anahtarı (HKCU). 1.9.1'e dek
/// üçü de programın eski adını taşıyordu (<see cref="LegacyDirName"/>); artık "Hashido". Taşımayı yalnız sahibi yapar: ProgramData'yı kurulu
/// hizmet, güvenceye almadan ÖNCE (<see cref="DataDirSecurity.MigrateServiceDataDirectory"/>); LOCALAPPDATA'yı ve HKCU'yu tepsi,
/// açılışta (<see cref="MigrateUserData"/>). Okuyan her yer taşımayı beklemeden çalışsın diye yolları buradan alır: yeni yer varsa
/// o, yalnız eski varsa eski (<see cref="Pick"/>). Değişmeyen teknik kimlikler: hizmet adı, kanal, Inno AppId, HKLM Run değeri, HKLM
/// <see cref="TrayRestart.KeyPath"/>.
/// </summary>
public static class DataPaths
{
    public const string DirName = "Hashido";

    /// <summary>1.9.1 ve öncesinin klasör ve anahtar adı.</summary>
    public const string LegacyDirName = "APFS for Windows";

    public const string UserKeyPath = @"Software\" + DirName;
    public const string LegacyUserKeyPath = @"Software\" + LegacyDirName;

    /// <summary>Anahtar taşınırken önce bu ada kopyalanır, sonra tek adımda yeni adına çevrilir (yarım kopya yeni adla görünmesin).</summary>
    internal const string StagingSuffix = ".tasiniyor";

    private static string CommonData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string ProgramDataDirectory => Path.Combine(CommonData, DirName);
    public static string LegacyProgramDataDirectory => Path.Combine(CommonData, LegacyDirName);
    public static string LocalDirectory => Path.Combine(LocalData, DirName);
    public static string LegacyLocalDirectory => Path.Combine(LocalData, LegacyDirName);

    /// <summary>
    /// Hizmetin veri klasörü, okuyanın gözüyle: yeni varsa yeni, yalnız eski varsa eski (taşıma henüz olmadıysa ya da olamadıysa).
    /// SYSTEM süreçlerinde <see cref="PinServiceDataDirectory"/> ile sabitlenmişse o.
    /// </summary>
    public static string ServiceDataDirectory => _pinned ?? Pick(ProgramDataDirectory, LegacyProgramDataDirectory);

    private static volatile string? _pinned;

    /// <summary>
    /// SYSTEM olarak yazan süreç (hizmet, Launcher) klasörü açılışta BİR KEZ seçer ve sabitler: güvenceye aldığı ya da denetlediği klasör
    /// çalışma boyunca yazdığı klasördür. Sabitlenmeseydi taşıma başarısız kalıp eski klasör kullanılırken standart kullanıcının sonradan
    /// açtığı yeni adlı klasör "yeni varsa yeni" kuralıyla seçilir, SYSTEM güvenceye alınmamış bir klasöre yazardı (bağımsız inceleme).
    /// </summary>
    public static string PinServiceDataDirectory(string directory) => _pinned = directory;

    /// <summary>Hizmetin sabitleyeceği klasör: taşıma başarısız kaldıysa ve eski klasör duruyorsa eski (o çalışmada), yoksa yeni ad.</summary>
    public static string ServiceDirectoryAfter(Migration migration) =>
        migration.Outcome == Outcome.Failed && Directory.Exists(migration.Legacy) ? migration.Legacy : ProgramDataDirectory;

    /// <summary>Yalnız testler: sabitlemeyi kaldırır.</summary>
    internal static void Unpin() => _pinned = null;

    /// <summary>Bu hesabın LOCALAPPDATA klasörü, aynı kuralla.</summary>
    public static string UserDataDirectory => Pick(LocalDirectory, LegacyLocalDirectory);

    /// <summary>
    /// Yeni yer yoksa ve eski varsa eski, yoksa yeni. Böylece taşıma olmadan önce hiçbir yazan yeni klasörü erkenden açıp taşımayı
    /// "ikisi de var" durumuna düşürmez.
    /// </summary>
    internal static string Pick(string fresh, string legacy) => !Directory.Exists(fresh) && Directory.Exists(legacy) ? legacy : fresh;

    /// <summary>Ayar anahtarını okumak için açar: yeni yoksa eskisi (taşımadan önce koşan CLI ya da ilk açılış). Yoksa null.</summary>
    internal static RegistryKey? OpenUserKeyForRead(string keyPath) =>
        Registry.CurrentUser.OpenSubKey(keyPath)
        ?? (keyPath == UserKeyPath ? Registry.CurrentUser.OpenSubKey(LegacyUserKeyPath) : null);

    /// <summary>
    /// Ayar anahtarına YAZMADAN önce: yazılacak anahtar varsayılan anahtarsa ve henüz yoksa ama eskisi duruyorsa önce taşınır. Yoksa
    /// taşımadan önce yazan biri (ör. tepsi taşıyamadıysa) yeni anahtarı tek değerle açar, taşıma "ikisi de var"a düşer ve eski
    /// anahtardaki öbür ayarlar (rapor onayı, dil) geride kalırdı (bağımsız inceleme). Hiçbir istisna dışarı çıkmaz.
    /// </summary>
    internal static void BeforeUserKeyWrite(string keyPath) => BeforeUserKeyWrite(keyPath, UserKeyPath, LegacyUserKeyPath, ServiceLog.Write);

    /// <summary>Testler kendi yollarıyla (gerçek HKCU ayarlarına dokunmadan).</summary>
    internal static void BeforeUserKeyWrite(string keyPath, string defaultPath, string legacyPath, Action<string> log)
    {
        if (keyPath != defaultPath) return;
        try
        {
            using (var fresh = Registry.CurrentUser.OpenSubKey(defaultPath))
                if (fresh is not null) return;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return; }
        if (MigrateKey(Registry.CurrentUser, legacyPath, defaultPath).LogLine is { } line) log(line);
    }

    /// <summary>Taşımanın sonucu.</summary>
    public enum Outcome
    {
        /// <summary>Eski yer yok: yapılacak bir şey yok.</summary>
        None,
        /// <summary>Eski yer yeni adına taşındı.</summary>
        Moved,
        /// <summary>İkisi de var: yeni kazanır, eskiye dokunulmaz.</summary>
        BothKept,
        /// <summary>Taşınamadı: eski yer yerinde kalır ve kullanılmaya devam eder; sonraki açılışta yeniden denenir.</summary>
        Failed,
    }

    /// <param name="MovedAside">Yeni adda bulunup kenara alınan kirli klasör (yalnız ProgramData; yoksa null).</param>
    public sealed record Migration(Outcome Outcome, string Legacy, string Fresh, string? Error = null, string? MovedAside = null)
    {
        /// <summary>Günlük satırı (Tech, tr + en); <see cref="Outcome.None"/> için null.</summary>
        public string? LogLine => Outcome switch
        {
            Outcome.Moved => WinText.T("Data.Moved", Legacy, Fresh),
            Outcome.BothKept => WinText.T("Data.BothKept", Legacy, Fresh),
            Outcome.Failed => WinText.T("Data.MoveFailed", Legacy, Fresh, Error ?? ""),
            _ => null,
        };
    }

    /// <summary>
    /// Tepsinin açılışı (kurulu kanal): bu hesabın LOCALAPPDATA klasörünü ve ayar anahtarını yeni adlarına taşır; sonuçları günlüğe
    /// yazar (önce klasör: günlük satırları yeni klasöre düşsün). Hiçbir istisna dışarı çıkmaz.
    /// </summary>
    public static void MigrateUserData()
    {
        var dir = MigrateLocalDirectory();
        var key = MigrateKey(Registry.CurrentUser, LegacyUserKeyPath, UserKeyPath);
        if (dir.LogLine is { } a) ServiceLog.Write(a);
        if (key.LogLine is { } b) ServiceLog.Write(b);
    }

    /// <summary>Bu hesabın (hizmette SYSTEM'in) LOCALAPPDATA klasörünü yeni adına taşır (<see cref="MigrateDirectory"/>).</summary>
    public static Migration MigrateLocalDirectory() => MigrateDirectory(LegacyLocalDirectory, LocalDirectory);

    /// <summary>
    /// Kullanıcının kendi klasörünü tek adımlık yeniden adlandırmayla taşır (aynı birimde; içerik kopyalanmaz). İçinde açık bir dosya
    /// varsa Windows reddeder → <see cref="Outcome.Failed"/>, eski yer kullanılmaya devam eder.
    /// </summary>
    internal static Migration MigrateDirectory(string legacy, string fresh)
    {
        try
        {
            if (!Directory.Exists(legacy)) return new Migration(Outcome.None, legacy, fresh);
            if (Directory.Exists(fresh) || File.Exists(fresh)) return new Migration(Outcome.BothKept, legacy, fresh);
            Directory.Move(legacy, fresh);
            return new Migration(Outcome.Moved, legacy, fresh);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Migration(Outcome.Failed, legacy, fresh, e.Message);
        }
    }

    /// <summary>
    /// Ayar anahtarını taşır: eski anahtar yeni anahtarın kardeşi olan geçici adlı (<see cref="StagingSuffix"/>) anahtara kopyalanır,
    /// geçici anahtar <c>RegRenameKey</c> ile tek adımda yeni adını alır, sonra eski silinir. Yeni anahtar zaten varsa hiçbir şeye
    /// dokunulmaz. Önceki yarım denemeden kalan geçici anahtar baştan silinir. Kesilirse: geçici anahtar varken yeni yok → sonraki
    /// açılış baştan alır; yeni var + eski duruyor → "ikisi de var" (yeni eksiksiz, eski kullanılmaz).
    /// </summary>
    internal static Migration MigrateKey(RegistryKey hive, string legacyPath, string freshPath)
    {
        string legacyName = hive.Name + "\\" + legacyPath, freshName = hive.Name + "\\" + freshPath;
        string parentPath = Path.GetDirectoryName(freshPath) ?? "";
        string leaf = Path.GetFileName(freshPath), staging = leaf + StagingSuffix;
        try
        {
            using (var legacy = hive.OpenSubKey(legacyPath))
            {
                if (legacy is null) return new Migration(Outcome.None, legacyName, freshName);
                using (var existing = hive.OpenSubKey(freshPath))
                    if (existing is not null) return new Migration(Outcome.BothKept, legacyName, freshName);
                using var parent = hive.OpenSubKey(parentPath, writable: true)
                    ?? throw new IOException(parentPath);
                parent.DeleteSubKeyTree(staging, throwOnMissingSubKey: false);
                using (var copy = parent.CreateSubKey(staging)) Copy(legacy, copy);
                int rc = RenameFault?.Invoke() ?? RegRenameKey(parent.Handle, staging, leaf);
                if (rc != 0)
                {
                    parent.DeleteSubKeyTree(staging, throwOnMissingSubKey: false);
                    return new Migration(Outcome.Failed, legacyName, freshName, new System.ComponentModel.Win32Exception(rc).Message);
                }
            }
            hive.DeleteSubKeyTree(legacyPath, throwOnMissingSubKey: false);
            return new Migration(Outcome.Moved, legacyName, freshName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return new Migration(Outcome.Failed, legacyName, freshName, e.Message);
        }
    }

    /// <summary>Yalnız testler: <c>RegRenameKey</c> yerine dönecek hata kodu (yarım durumu sınamak için).</summary>
    internal static Func<int>? RenameFault { get; set; }

    private static void Copy(RegistryKey from, RegistryKey to)
    {
        foreach (string name in from.GetValueNames())
            to.SetValue(name, from.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, from.GetValueKind(name));
        foreach (string sub in from.GetSubKeyNames())
        {
            using var s = from.OpenSubKey(sub);
            if (s is null) continue;
            using var d = to.CreateSubKey(sub);
            Copy(s, d);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegRenameKey(Microsoft.Win32.SafeHandles.SafeRegistryHandle key, string? subKey, string newName);
}
