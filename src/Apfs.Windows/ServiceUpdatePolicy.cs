using System.Globalization;

namespace Apfs.Windows;

/// <summary>Hizmetin disklerinin o anki durumu (sessiz kurulum kararı için; <c>MountManager.UpdateDiskState</c>).</summary>
/// <param name="Disks">Takılı (izlenen) disk sayısı.</param>
/// <param name="AnyWritable">Bir bölüm yazmaya açık (yazma oturumu var).</param>
/// <param name="OpenFiles">Bağlı sürücülerdeki bütün açık dosya tanıtıcıları (boşta olanlar dahil).</param>
/// <param name="IdleFor">Bağlı sürücülerde son açılış/okuma/yazmadan beri geçen süre (sürücü yoksa çok büyük).</param>
/// <param name="OperationInProgress">Süren kilit açma, çıkarma, yazmaya geçiş ya da açık disk görüntüsü (<see cref="BusyMarker"/>) var.</param>
public readonly record struct ServiceDiskState(int Disks, bool AnyWritable, int OpenFiles, TimeSpan IdleFor, bool OperationInProgress);

/// <summary>Sessiz kurulumun koşulları (hepsi o anki durum; <see cref="ServiceUpdatePolicy.ShouldInstall"/>).</summary>
/// <param name="Enabled">Yönetici seçimi (<c>update-config</c>; varsayılan açık).</param>
/// <param name="SetupVerified">İndirilmiş, boyut + SHA-256 + imza + sürümle doğrulanmış setup elde (tutamak açık).</param>
/// <param name="Held">Bu sürüm bekletmede (son 24 sa içinde kurulamadı/doğrulanamadı) ya da deneme sınırı doldu.</param>
/// <param name="SetupRunning">Bir Hashido setup'ı zaten çalışıyor (mutex).</param>
/// <param name="OperationInProgress">Süren kilit açma, çıkarma ya da yazmaya geçiş.</param>
/// <param name="UiActiveRecently">Son <see cref="ServiceUpdatePolicy.UiActiveWindow"/> içinde bir tepsi penceresi/kutusu açık bildirdi.</param>
/// <param name="Disks">Takılı disk sayısı.</param>
/// <param name="AnyWritable">Bir bölüm yazmaya açık.</param>
/// <param name="DisksIdle">Açık tanıtıcı yok ve son <see cref="ServiceUpdatePolicy.DiskIdleFor"/> içinde disk kullanılmadı.</param>
/// <param name="UserRequested">Kullanıcı "Güncellemeyi yükle"ye bastı (<c>update-install</c>).</param>
/// <param name="FilesOpen">Bağlı sürücülerde açık dosya var (kullanıcı isteği de bunu aşmaz: başka bir oturumun kopyası kesilmesin).</param>
public readonly record struct ServiceInstallConditions(bool Enabled, bool SetupVerified, bool Held, bool SetupRunning, bool OperationInProgress,
    bool UiActiveRecently, int Disks, bool AnyWritable, bool DisksIdle, bool UserRequested, bool FilesOpen = false);

/// <summary>
/// Hizmetin sessiz güncellemesinin saf kararları (1.9.5, surum195Plan P3.4; tablo testi <c>ServiceUpdatePolicyTests</c>). Kullanıcının
/// işi kesilmez: yazılabilir oturum varken ASLA, süren disk işi varken asla; kendiliğinden kurulum tepsi penceresi/kutusu açıkken ve
/// diskler son 5 dk içinde kullanıldıysa (ya da açık dosya varsa) yapılmaz. Kullanıcının isteği pencere kuralını ve 5 dk sessizliği aşar,
/// AÇIK DOSYAYI aşmaz (kanala erişen her etkileşimli hesap isteyebilir; başka oturumun kopyası kesilmesin — kendi akışında
/// düğme diskleri önce çıkarır).
/// </summary>
public static class ServiceUpdatePolicy
{
    /// <summary>Hizmet açıldıktan bu kadar sonra ilk denetim.</summary>
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(60);

    /// <summary>Kendi denetimleri arası.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    /// <summary>Tepsinin dürtmesiyle (<c>update-nudge</c>) denetimler arasında en az bu kadar.</summary>
    public static readonly TimeSpan NudgeInterval = TimeSpan.FromMinutes(10);

    /// <summary>Tepsinin "pencere/kutu açık" bildirimi bu kadar süre geçerli (tepsi açıkken birkaç saniyede bir sorar).</summary>
    public static readonly TimeSpan UiActiveWindow = TimeSpan.FromSeconds(15);

    /// <summary>Diskler bu kadar süre kullanılmadıysa (ve açık dosya yoksa) "boşta".</summary>
    public static readonly TimeSpan DiskIdleFor = TimeSpan.FromMinutes(5);

    /// <summary>Kurulamayan ya da doğrulanamayan sürüm bu kadar bekler.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromHours(24);

    /// <summary>Bir sürüm için en çok bu kadar kurulum denemesi (sonra o sürüm için sessiz yol kapanır).</summary>
    public const int MaxFailures = 3;

    public static bool ShouldInstall(ServiceInstallConditions c) =>
        c.Enabled && c.SetupVerified && !c.Held && !c.SetupRunning && !c.OperationInProgress && !c.AnyWritable
        && (c.UserRequested || !c.UiActiveRecently)
        && (c.Disks == 0 || c.DisksIdle || (c.UserRequested && !c.FilesOpen));

    /// <summary>Diskler boşta mı: açık tanıtıcı yok ve son <see cref="DiskIdleFor"/> içinde kullanılmadı.</summary>
    public static bool DisksIdle(ServiceDiskState s) => s.OpenFiles == 0 && s.IdleFor >= DiskIdleFor;

    /// <summary>
    /// Kurulumdan önce yazılan iz (HKLM <c>UpdatePending</c>, <see cref="TrayRestart.KeyPath"/> anahtarında): yeni hizmet açılışta okur,
    /// siler; hedef sürüme ulaşıldıysa tepsileri "güncellendi"yle açar, ulaşılmadıysa sürümü bekletir. <paramref name="Session"/>: düğmeye
    /// basan kullanıcının oturumu (tepsisi pencereyle açılır; hizmet kanaldan okudu, istemciden alınmadı).
    /// </summary>
    public sealed record Pending(Version From, Version To, DateTime AtUtc, uint? Session);

    /// <summary>İzin değer adı.</summary>
    public const string PendingValueName = "UpdatePending";

    /// <summary>Geliştirme kipinin (<c>--console</c>) güncelleme klasörü: kanal adına göre geçici klasörde (kurulu hizmette ProgramData).</summary>
    public static string DevUpdatesDirectory(string pipe) => Path.Combine(Path.GetTempPath(), "apfs-dev-updates", pipe);

    /// <summary>Geliştirme kipinde iz HKLM yerine bu dosyada.</summary>
    public static string DevPendingPath(string pipe) => Path.Combine(DevUpdatesDirectory(pipe), "pending.txt");

    /// <summary>
    /// "Devri okudum" işareti (1.9.6): yeni hizmet açılışta devir okumasını bitirince (boş da olsa, hata da olsa) izin <c>at=</c>
    /// alanının HAM dizesini <see cref="TrayRestart.KeyPath"/> anahtarına bu adla yazar; sessiz kurulumda (kip 2) setup çıkmadan bunu
    /// bekler (en çok 30 sn), çünkü devir nesnesini yaşatan tek tutucu odur.
    /// </summary>
    public const string HandoverDoneValueName = "HandoverDone";

    /// <summary>Geliştirme kipinde işaret HKLM yerine bu dosyada (iz dosyasının yanında).</summary>
    public static string DevHandoverDonePath(string pipe) => Path.Combine(DevUpdatesDirectory(pipe), "handover-done.txt");

    /// <summary>İzin <c>at=</c> alanının ham dizesi (yalnız rakam, ≤ 19); iz yok ya da alan bulunamıyorsa null (setup da bulamaz → beklemez).</summary>
    public static string? RawAt(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 200) return null;
        foreach (var part in value.Split(';'))
            if (part.StartsWith("at=", StringComparison.Ordinal))
            {
                string at = part[3..];
                return at.Length is > 0 and <= 19 && at.All(char.IsAsciiDigit) ? at : null;
            }
        return null;
    }

    /// <summary>Bundan eski iz yok sayılır (yarıda kalmış kurulumun izi sonraki bir açılışta "güncellendi" dedirtmesin).</summary>
    public static readonly TimeSpan PendingMaxAge = TimeSpan.FromMinutes(30);

    public static string Format(Pending p) => string.Create(CultureInfo.InvariantCulture,
        $"from={p.From.ToString(3)};to={p.To.ToString(3)};at={p.AtUtc.Ticks}{(p.Session is uint s ? $";session={s}" : "")}");

    /// <summary>İz: biçimsiz, <see cref="PendingMaxAge"/>'den eski ya da 2 dk'dan ileri tarihliyse null.</summary>
    public static Pending? Parse(string? value, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200) return null;
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in value.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) return null;
            parts[part[..eq]] = part[(eq + 1)..];
        }
        if (!parts.TryGetValue("from", out var f) || !TryVersion(f, out var from)) return null;
        if (!parts.TryGetValue("to", out var t) || !TryVersion(t, out var to)) return null;
        if (!parts.TryGetValue("at", out var a) || !long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
            || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return null;
        var at = new DateTime(ticks, DateTimeKind.Utc);
        var age = nowUtc - at;
        if (age > PendingMaxAge || age < TimeSpan.FromMinutes(-2)) return null;
        uint? session = null;
        if (parts.TryGetValue("session", out var s))
        {
            if (!uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out uint n) || n == 0) return null;
            session = n;
        }
        return new Pending(from, to, at, session);
    }

    private static bool TryVersion(string s, out Version v)
    {
        v = new Version(0, 0, 0);
        if (s.Length > 20 || !s.All(c => c is >= '0' and <= '9' or '.')) return false;
        if (!Version.TryParse(s, out var parsed) || parsed.Build < 0) return false;
        v = UpdateChecker.Normalize(parsed);
        return true;
    }
}
