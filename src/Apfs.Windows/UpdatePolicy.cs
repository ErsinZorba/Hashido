using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Apfs.Windows;

/// <summary>Güncelleme denetimini başlatan an (1.8.0).</summary>
public enum UpdateTrigger
{
    /// <summary>Tepsi açıldıktan ~10 sn sonra (1.9.5; önce 30 sn).</summary>
    Startup,
    /// <summary>Ana pencere açıldı.</summary>
    MainWindow,
    /// <summary>Saatlik zamanlayıcı (1.9.5; önce 6 saatte bir): son denetimden <see cref="UpdatePolicy.PeriodicInterval"/> geçtiyse.</summary>
    Timer,
    /// <summary>Kullanıcı istedi (Ayarlar › Şimdi denetle, alt bağlantı): sınırsız, bildirim kapalıyken de.</summary>
    Manual,
    /// <summary>Yanıtsız kalan otomatik denetimden sonra kademeli yeniden deneme (1.9.3; 1.9.5'ten beri 2 dk → 10 dk → 1 sa).</summary>
    Retry,
    /// <summary>Uyanıştan ~60 sn sonra (1.9.5): zamanlayıcının kuralıyla (zamanlayıcı uykuda saymaz).</summary>
    Resume,
}

/// <summary>Kendiliğinden kurulumun koşulları (hepsi o anki durum; <see cref="UpdatePolicy.ShouldAutoInstall"/>).</summary>
/// <param name="AutoInstall">Ayarlar: bildirim VE kendiliğinden kurulum açık.</param>
/// <param name="SetupReady">İndirilip doğrulanmış setup elde.</param>
/// <param name="DiskCount">Hizmetin bu an bildirdiği disk sayısı; hizmet yanıt vermediyse null (= kurma).</param>
/// <param name="IsAdministrator">Kullanıcı yönetici grubunda (bölünmüş jeton dahil).</param>
/// <param name="DeclinedRecently">Bu sürüm son 24 saatte reddedildi ya da uygulanamadı.</param>
/// <param name="SetupRunning">Bir Hashido setup'ı zaten çalışıyor (bu tepsiden ya da başka oturumdan).</param>
/// <param name="AtStartup">Karar oturum açılışındaki denetimden (1.9.2; ana pencere kapanışı ve zamanlayıcı değil).</param>
/// <param name="DisksReadOnly">Takılı bütün diskler salt okunur bağlı (hiçbir bölüm yazmaya açık değil; hizmete taze soruldu).</param>
public readonly record struct UpdateInstallConditions(
    bool AutoInstall, bool SetupReady, int? DiskCount, bool IsAdministrator, bool DeclinedRecently, bool SetupRunning,
    bool AtStartup = false, bool DisksReadOnly = false);

/// <summary>
/// Uygulama içi güncellemenin saf kararları (1.8.0, <c>guncellemePlan</c> 2.3; tablo testleri <c>UpdatePolicyTests</c>) ve
/// iki küçük sistem sorgusu (yönetici mi, setup çalışıyor mu). Kurulum anı: açılıştaki denetimin indirmesi bitince ve ana
/// pencere kapatılınca; takılı Mac diski yokken (hizmet yanıt vermediyse kurulmaz). 1.9.2: oturum açılışında takılı diskler
/// salt okunur ve boşsa onlar önce çıkarılır, sonra kurulur (<see cref="ShouldAutoInstall"/>).
/// </summary>
public static class UpdatePolicy
{
    /// <summary>Açılış denetimleri arasında en az bu kadar (1.9.5; önce 1 sa): dil/tasarım yeniden başlamaları GitHub'a art arda sormasın.</summary>
    public static readonly TimeSpan StartupInterval = TimeSpan.FromMinutes(5);

    /// <summary>Ana pencere açılışındaki denetimler arasında en az bu kadar (1.9.5; önce 1 sa).</summary>
    public static readonly TimeSpan MainWindowInterval = TimeSpan.FromMinutes(15);

    /// <summary>Çalışan tepside (saatlik zamanlayıcı) ve uyanışta en az bu kadar (1.9.5; önce günde bir). GitHub'ın kimliksiz sınırı saatte 60 istek.</summary>
    public static readonly TimeSpan PeriodicInterval = TimeSpan.FromHours(3);

    /// <summary>Yanıtsız otomatik denetimden sonra yeniden deneme kademeleri (1.9.5; önce yalnız 1 sa): oturum açılışında ağ henüz hazır
    /// değilken bir saat kaybolmasın. Son kademe tekrarlanır.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetrySteps = [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)];

    /// <summary><paramref name="failures"/> art arda yanıtsız denetimden sonra bekleme (1 → 2 dk, 2 → 10 dk, 3+ → 1 sa; 0 da ilk kademe).</summary>
    public static TimeSpan RetryDelay(int failures) => RetrySteps[Math.Clamp(failures - 1, 0, RetrySteps.Count - 1)];

    /// <summary>Bu sürümün yanıt almış son denetimi bu kadar yeniyse ana pencere "güncel" der (1.9.5).</summary>
    public static readonly TimeSpan UpToDateFor = TimeSpan.FromDays(7);

    /// <summary>Reddedilen sürüm bu kadar süre kendiliğinden önerilmez.</summary>
    public static readonly TimeSpan DeclineHold = TimeSpan.FromHours(24);

    /// <summary>
    /// Denetim yapılsın mı (1.9.5 tablosu). Elle her zaman; bildirim kapalıysa yalnız elle. Açılış en az 5 dk arayla, ama bilinen daha
    /// yeni bir sürüm bekliyorsa (kurulumu için setup bilgisi gerekir) her açılışta; ana pencere en az 15 dk; saatlik zamanlayıcı ve
    /// uyanış en az 3 sa; yeniden deneme her zaman (yanıtsız denetim son denetim saatini ilerletmez). Saat geri alınmışsa denetlenir.
    /// <paramref name="lastCheckUtc"/> BU sürümün yanıt almış son denetimi olmalı: başka sürümün damgası çağıranda yok sayılır
    /// (<c>UpdateCheckedBy</c>; eski sürüm kurulunca yeni sürümün az önceki "güncel" damgası onu bir gün susturuyordu).
    /// </summary>
    public static bool ShouldCheck(UpdateTrigger trigger, bool notify, DateTime? lastCheckUtc, DateTime nowUtc, bool newerKnown)
    {
        if (trigger == UpdateTrigger.Manual) return true;
        if (!notify) return false;
        if (lastCheckUtc is not { } last || last > nowUtc) return true;
        var since = nowUtc - last;
        return trigger switch
        {
            UpdateTrigger.Timer or UpdateTrigger.Resume => since >= PeriodicInterval,
            UpdateTrigger.Startup => newerKnown || since >= StartupInterval,
            UpdateTrigger.MainWindow => since >= MainWindowInterval,
            _ => true, // Retry
        };
    }

    /// <summary>Bu sürüm son <see cref="DeclineHold"/> içinde reddedildi mi (saat geri alınmışsa: hayır).</summary>
    public static bool DeclinedRecently(Version version, string? declinedVersion, DateTime? declinedUtc, DateTime nowUtc) =>
        Version.TryParse(declinedVersion, out var d) && UpdateChecker.Normalize(d) == UpdateChecker.Normalize(version)
        && declinedUtc is { } t && t <= nowUtc && nowUtc - t < DeclineHold;

    /// <summary>
    /// Kendiliğinden kurulum: her koşul tutmalı (biri yanlışsa kurulmaz). Takılı disk yoksa her kurulum anında; disk takılıysa
    /// (1.9.2, kullanıcı kararının dar değişikliği) YALNIZ oturum açılışında ve bütün diskler salt okunurken — çağıran diskleri
    /// "Güvenle çıkar"ın denetimiyle çıkarır (diskte açık dosya ya da süren kopyalama varsa hiçbir şey yapmadan vazgeçer, yalnız
    /// "hazır" haberi), kurar, kurulum olmazsa geri bağlar. Neden: Mac'in iç diski hep takılı olan makinelerde kurulum hiç olmuyordu.
    /// </summary>
    public static bool ShouldAutoInstall(UpdateInstallConditions c) =>
        c.AutoInstall && c.SetupReady && c.IsAdministrator && !c.DeclinedRecently && !c.SetupRunning
        && (c.DiskCount == 0 || (c.DiskCount > 0 && ReleasesDisks(c)));

    /// <summary>Kurulum takılı diskler çıkarılarak yapılacak (1.9.2): disk var, oturum açılışı, hepsi salt okunur.</summary>
    public static bool ReleasesDisks(UpdateInstallConditions c) => c.DiskCount > 0 && c.AtStartup && c.DisksReadOnly;

    /// <summary>
    /// "Hazır, tıklayıp Kur'a basabilirsiniz" balonu (1.9.0): kendiliğinden kurulumu YALNIZ takılı Mac diski engelliyor (öbür her koşul
    /// tutuyor). Disk hep takılı kalan yönetici yeni sürümü yoksa hiç duymazdı; kurulum anı değişmez, sürpriz izin penceresi yok.
    /// Sürüm başına bir kez (tepsi hatırlar).
    /// </summary>
    public static bool ShouldAnnounceReady(UpdateInstallConditions c) =>
        c.AutoInstall && c.SetupReady && c.DiskCount > 0 && c.IsAdministrator && !c.DeclinedRecently && !c.SetupRunning
        && !ReleasesDisks(c);

    /// <summary>
    /// Zamanlayıcı (6 sa) denetiminin indirdiği sürüm için "hazır" haberi (1.9.1): zamanlayıcı kurmaz, o yüzden disk sayısına
    /// bakılmaz; öbür koşullar <see cref="ShouldAnnounceReady"/> ile aynı. Sürüm başına bir kez (tepsi hatırlar).
    /// </summary>
    public static bool ShouldAnnounceTimerReady(UpdateInstallConditions c) =>
        c.AutoInstall && c.SetupReady && c.IsAdministrator && !c.DeclinedRecently && !c.SetupRunning;

    /// <summary>Setup kendiliğinden indirilsin mi (kurulamayacaksa indirilmez: yönetici olmayan kullanıcı, setup bilgisi yok).</summary>
    public static bool ShouldDownload(bool autoInstall, bool hasSetup, bool isAdministrator) => autoInstall && hasSetup && isAdministrator;

    /// <summary>
    /// "Yeni sürüm çıktı" balonu: kendiliğinden kurulum bu sürümü üstlenemiyorsa (kapalı, setup bilgisi yok, yönetici değil).
    /// Üstleniyorsa yalnız "kuruluyor" ve "güncellendi" balonları çıkar (bildirim ilkesi: gerektiği kadar).
    /// </summary>
    public static bool ShouldAnnounceFound(bool autoInstall, bool hasSetup, bool isAdministrator) =>
        !ShouldDownload(autoInstall, hasSetup, isAdministrator);

    /// <summary>
    /// Kullanıcı Yöneticiler grubunda mı: UAC'li bölünmüş jetonda (sınırlı) da true (<see cref="IsAdministrator"/>).
    /// </summary>
    public static bool UserIsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return IsAdministrator(id);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Verilen belirtecin hesabı Yöneticiler grubunda mı (1.9.5: hizmet kanaldaki arayanın — kimlik düzeyinde bürünülmüş — belirtecine
    /// de uygular, <c>update-config</c>). Belirtecin gruplarında BUILTIN\Administrators (S-1-5-32-544) etkin ya da yalnız-ret (bölünmüş
    /// jetonun sınırlı yarısı) olarak bulunmalı. Önceden yükseltme türüne bakılıyordu: "sınırlı" tür Yedekleme İşleçleri gibi başka ayrıcalıklı
    /// grupların yönetici olmayan üyelerine de verilir. Sorgu düşerse false.
    /// </summary>
    public static bool IsAdministrator(WindowsIdentity id)
    {
        try { return HasAdministratorsGroup(id.Token); }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return false; }
    }

    private static bool HasAdministratorsGroup(IntPtr token)
    {
        GetTokenInformation(token, TokenGroups, IntPtr.Zero, 0, out int size);
        if (size <= 0) return false;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, TokenGroups, buffer, size, out _)) return false;
            int count = Marshal.ReadInt32(buffer);
            int entrySize = IntPtr.Size * 2; // SID_AND_ATTRIBUTES (işaretçi + 4 bayt öznitelik, hizalı)
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            for (int i = 0; i < count; i++)
            {
                IntPtr entry = buffer + IntPtr.Size + i * entrySize;
                IntPtr sid = Marshal.ReadIntPtr(entry);
                uint attributes = (uint)Marshal.ReadInt32(entry + IntPtr.Size);
                if ((attributes & (SeGroupEnabled | SeGroupUseForDenyOnly)) != 0 && new SecurityIdentifier(sid) == admins) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private const int TokenGroups = 2;
    private const uint SeGroupEnabled = 0x4, SeGroupUseForDenyOnly = 0x10;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

    /// <summary>
    /// Bir Hashido setup'ı çalışıyor mu (1.9.1): Inno'nun <c>Global\HashidoSetup</c> mutex'i (bütün oturumlar; <c>.iss</c>
    /// <c>SetupMutex</c>) ya da BU oturumda <c>Hashido-Setup…</c> adlı süreç. Önceden her oturumdaki süreç adına bakılıyordu: başka bir
    /// hesap o adla bir süreç çalıştırarak güncellemeleri süresiz bekletebiliyordu. Kendi oturumundaki süreç yine sayılır: Inno mutex'i
    /// ancak yükseltilmiş süreç başladıktan birkaç saniye sonra açıyor, elle açılan setup'ın UAC penceresi açıkken mutex YOK (ölçüldü,
    /// surum191Plan P6.7).
    /// </summary>
    public static bool AnySetupRunning()
    {
        int session;
        using (var self = Process.GetCurrentProcess()) session = self.SessionId;
        var names = new List<(string, int)>();
        Process[] all;
        try { all = Process.GetProcesses(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { all = []; } // liste yok: yalnız mutex
        foreach (var p in all)
            using (p)
            {
                try { names.Add((p.ProcessName, p.SessionId)); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // süreç bitti
            }
        return SetupRunning(SetupMutexExists(), names, session);
    }

    /// <summary><see cref="AnySetupRunning"/>'in saf kararı: mutex varsa ya da bu oturumda setup adlı süreç varsa.</summary>
    internal static bool SetupRunning(bool mutexExists, IEnumerable<(string Name, int Session)> processes, int session) =>
        mutexExists || processes.Any(p => p.Session == session && p.Name.StartsWith("Hashido-Setup", StringComparison.OrdinalIgnoreCase));

    /// <summary>Setup'ın tek uçuş mutex'i (<c>.iss</c> <c>SetupMutex=HashidoSetup,Global\HashidoSetup</c>).</summary>
    internal const string SetupMutexName = @"Global\HashidoSetup";

    /// <summary>Setup'ın mutex'i var mı (1.9.5: hizmetin sessiz kurulumu; süreç adına bakılmaz — hizmet bütün oturumları görür, ad taklit edilebilir).</summary>
    public static bool SetupMutexHeld() => SetupMutexExists();

    /// <summary>Mutex var mı (yükseltilmiş setup'ınkine erişim reddi de "var").</summary>
    internal static bool SetupMutexExists(string name = SetupMutexName)
    {
        try
        {
            if (!System.Threading.Mutex.TryOpenExisting(name, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Güncelleme klasörü ağ yolunda mı (UNC; 1.9.1): öyleyse kendiliğinden indirme ve kurulum yapılmaz, yalnız haber verilir ve "Kur"
    /// Release sayfasını açar (setup ağ paylaşımından yükseltilmiş çalışmasın; doğrulamadan sonra paylaşımın sahibi dosyayı
    /// değiştirebilir). Yol çözülemezse de öyle sayılır (güvenli yön).
    /// </summary>
    public static bool IsNetworkPath(string path)
    {
        try { return new Uri(System.IO.Path.GetFullPath(path)).IsUnc; }
        catch (Exception e) when (e is ArgumentException or UriFormatException or NotSupportedException or System.IO.PathTooLongException) { return true; }
    }

}
