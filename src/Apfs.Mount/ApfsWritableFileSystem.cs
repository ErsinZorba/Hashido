using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Apfs.Util;
using Apfs.Volume;
using Apfs.Write;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace Apfs.Mount;

/// <summary>Yazma oturumu sayaçları (ham; rapora yalnız aralık olarak geçer).</summary>
public readonly record struct WriteStats(long Commits, long Bytes, long Operations);

/// <summary>
/// APFS birimini WinFsp üzerinden YAZILABİLİR sürücü olarak sunar (Faz 3). Salt okunur sınıf (<see cref="ApfsFileSystem"/>)
/// değişmeden kalır; bu sınıf yalnızca yazma kapısından geçmiş bir oturumla kurulur.
/// <list type="bullet">
/// <item>Okumalar oturumun güncel görüntüsünden (<see cref="VolumeWriter.View"/>), değişiklikler <see cref="VolumeWriter"/>'dan.</item>
/// <item>Bütün çağrılar OTURUMUN kilidi (<see cref="WriteSession.SyncRoot"/>) altında: yazıcı iş parçacığı güvenli değildir ve
/// aynı oturumu (aynı kapsayıcının) başka birimlerin sürücüleri de kullanabilir.</item>
/// <item>Değişiklikler ~5 sn'de bir, Flush'ta ve ayırmada commit edilir. Windows önbelleği kapalıdır (bkz. Init): her yazma
/// doğrudan buraya gelir, dosya kapandıktan sonra geç yazma olmaz.</item>
/// </list>
/// </summary>
public sealed class ApfsWritableFileSystem : FileSystemBase, IDisposable
{
    internal const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    internal const int StatusDirectoryNotEmpty = unchecked((int)0xC0000101);
    internal const int StatusDiskFull = unchecked((int)0xC000007F);
    internal const int StatusInvalidParameter = unchecked((int)0xC000000D);
    internal const int StatusNameTooLong = unchecked((int)0xC0000106);
    internal const int StatusObjectNameInvalid = unchecked((int)0xC0000033);
    internal const int StatusFileIsADirectory = unchecked((int)0xC00000BA);
    internal const int StatusFileTooLarge = unchecked((int)0xC0000904);
    internal const int StatusCannotDelete = unchecked((int)0xC0000121);

    private const uint FileDirectoryFile = 0x1, FileDeleteOnClose = 0x1000;
    private const uint FileWriteData = 0x2, FileAppendData = 0x4; // erişim hakları (grantedAccess)
    private const uint FileAttributeReadOnly = 0x1, FileAttributeHidden = 0x2, FileAttributeDirectory = 0x10, FileAttributeNormal = 0x80;


    /// <summary>
    /// Yazılabilir birim: tam erişim yalnız SYSTEM, Yöneticiler ve oturum açmış (etkileşimli) kullanıcılara; sahibi Yöneticiler.
    /// Everyone (WD) değil: ağ oturumları ve hizmet hesapları yazamaz (açık depo bildirimi #2, 1.8.0; kanalın modeliyle aynı,
    /// <c>Protocol.cs</c>). Salt okunur sürücünün (<see cref="ApfsFileSystem"/>) okuma ACL'si değişmedi.
    /// </summary>
    internal const string SecurityDescriptorSddl = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;IU)";

    /// <summary>Windows'un Geri Dönüşüm Kutusu klasörü (kökte).</summary>
    internal const string RecycleFolder = "$RECYCLE.BIN";

    /// <summary>
    /// Geri Dönüşüm Kutusu açık bağlama (1.9.4; <see cref="ApfsWritableMount"/> Bağlama Yöneticisi'ne kayıtlı bağlarken
    /// açar): <c>$RECYCLE.BIN\&lt;SID&gt;</c> ve altı NTFS'teki kullanıcı kutusu klasörünün BİREBİR güvenliğiyle görünür
    /// (<see cref="RecycleSddl"/>): Windows kutuyu yalnız bu biçimde kabul ediyor (surum194Plan P4.1 ölçümü: sahip BA, sahip SID +
    /// SY/BA/IU, + OWNER RIGHTS, + ağ reddi satırı → hepsinde kutu "bozuk", listelenmiyor). Kullanıcı kararı (2026-12-07): bu istisna
    /// YALNIZ o alt ağaçta; sürücünün geri kalanı <see cref="SecurityDescriptorSddl"/>. NTFS gibi kutunun kökü
    /// (<see cref="RecycleRootSddl"/>) etkileşimli kullanıcıya yalnız okuma + alt klasör kurma verir; başkasının kutusu silinemez,
    /// kenara çekilemez, kutuya hazır klasör taşınamaz (<see cref="RefusedRenameTarget"/>; Opus incelemesi: aksi hâlde bir kullanıcı
    /// öbürünün kutusuna geri yükleme yolu diskin dışını gösteren sahte öğe koyabilirdi). Kökte <c>System Volume Information</c>
    /// oluşturulmaz, oraya taşınmaz (Windows diske kendiliğinden yazmasın).
    /// </summary>
    internal bool RecycleBin { get; set; }

    /// <summary>Kullanıcı kutusu klasörünün güvenliği: NTFS'in kurduğunun aynısı (grup BA).</summary>
    internal static string RecycleSddl(string sid) => $"O:{sid}G:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;{sid})";

    /// <summary>
    /// Kutunun kökü (<c>\$RECYCLE.BIN</c>): NTFS'teki gibi etkileşimli kullanıcıya 0x1201AD (oku, listele, gez, nitelik, alt klasör
    /// kur; dosya ekleme, silme, alt öğe silme YOK). NTFS'te bu satır BU (Kullanıcılar); burada IU (sürücünün kuralından dar).
    /// </summary>
    internal const string RecycleRootSddl = "O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1201ad;;;IU)";

    /// <summary>Kökte oluşturulması reddedilen Windows klasörü (kutu açıkken; dizin oluşturma, geri yükleme noktası…).</summary>
    internal const string SystemVolumeInformation = "System Volume Information";

    private readonly Dictionary<string, byte[]> _recycleSecurity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _accounts = new(StringComparer.Ordinal);
    private byte[]? _recycleRootSecurity;

    /// <summary>
    /// SID bu makinede oturum açmış bir HESABIN mı (kullanıcı profili var; grupların profili olmaz → "…-513" Domain Users adlı klasör
    /// grubun her üyesine erişim açmasın, Opus incelemesi). Yerel kayıt okuması (ağa/etki alanı denetleyicisine gitmez). Testler değiştirir.
    /// </summary>
    internal Func<string, bool> IsLocalAccount { get; init; } = HasProfile;

    private static bool HasProfile(string sid)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
            return key is not null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Yolun bileşenleri; ilki kutu klasörüyse (APFS katlamasıyla) true.</summary>
    private static bool InRecycleFolder(string fileName, out string[] parts)
    {
        parts = fileName.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 1 && ApfsNames.FoldKey(parts[0]) == ApfsNames.FoldKey(RecycleFolder);
    }

    /// <summary>
    /// <paramref name="fileName"/> (akışsız Windows yolu) <c>\$RECYCLE.BIN\&lt;SID&gt;</c> ya da altıysa SID'in metni; değilse null.
    /// Yalnız TEK kullanıcı hesabı biçimindeki SID (yerel/etki alanı <c>S-1-5-21-…</c>, Microsoft Entra <c>S-1-12-1-…</c>): "S-1-1-0"
    /// (Everyone) adlı bir klasör kimseye yeni erişim açmasın; hesabın gerçekten bu makinede olduğunu <see cref="IsLocalAccount"/>
    /// denetler. Klasör adları APFS katlamasıyla, SID'in baş harfi büyük/küçük ayırmadan (harf duyarsız birimde "s-1-5-21-…" yazımı
    /// aynı klasöre gider; sabit yanıtla oraya ulaşılmasın).
    /// </summary>
    internal static string? RecycleOwner(string fileName)
    {
        if (!InRecycleFolder(fileName, out var parts) || parts.Length < 2) return null;
        string name = parts[1];
        if (name.StartsWith("s-", StringComparison.Ordinal)) name = "S" + name[1..];
        if (!name.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !name.StartsWith("S-1-12-1-", StringComparison.Ordinal)) return null;
        try
        {
            string sid = new System.Security.Principal.SecurityIdentifier(name).Value;
            return sid == name ? sid : null; // biçimi Windows'un yazdığıyla birebir (baştaki sıfır, boşluk… yok)
        }
        catch (Exception e) when (e is ArgumentException or System.ComponentModel.Win32Exception or FormatException)
        {
            return null;
        }
    }

    /// <summary>Yol kökteki <c>System Volume Information</c> mı (APFS katlamasıyla).</summary>
    internal static bool IsSystemVolumeInformation(string fileName)
    {
        var parts = fileName.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 1 && ApfsNames.FoldKey(parts[0]) == ApfsNames.FoldKey(SystemVolumeInformation);
    }

    /// <summary>
    /// Kutu açıkken yeniden adlandırmanın reddedilen hedefleri: kökte <c>System Volume Information</c>, kutunun kökü ve kökün doğrudan
    /// altı (kullanıcı klasörleri). Windows bunları hep OLUŞTURARAK kurar; taşıyarak kurulursa içi sahibinden başkasının hazırladığı
    /// olurdu. Aynı yollar kaynak olarak da reddedilir (kenara çekilen kullanıcı klasörü sabit yanıtı alır, başkasının silinenleri
    /// açılırdı). Kutuya silme ve kutudan geri yükleme (<c>…\&lt;SID&gt;\$R…</c>, bir alt düzey) etkilenmez.
    /// </summary>
    internal static bool RefusedRenameTarget(string newFileName) =>
        IsSystemVolumeInformation(newFileName) || (InRecycleFolder(newFileName, out var parts) && parts.Length <= 2);

    /// <summary>Yolun güvenlik yanıtı: kutu açıkken kutunun kökü ve kullanıcı klasörleri için kendi biçimleri, yoksa sabit olan.</summary>
    internal byte[] SecurityFor(string fileName)
    {
        if (!RecycleBin || !InRecycleFolder(fileName, out var parts)) return _securityDescriptor;
        if (parts.Length == 1) return _recycleRootSecurity ??= Binary(RecycleRootSddl);
        if (RecycleOwner(fileName) is not { } sid) return _securityDescriptor;
        lock (_recycleSecurity)
        {
            if (_recycleSecurity.TryGetValue(sid, out var cached)) return cached;
            if (!_accounts.TryGetValue(sid, out bool account))
            {
                account = IsLocalAccount(sid);
                if (_accounts.Count < 256) _accounts[sid] = account;
            }
            if (!account) return _securityDescriptor;
            var bytes = Binary(RecycleSddl(sid));
            if (_recycleSecurity.Count < 64) _recycleSecurity[sid] = bytes; // bir makinede birkaç hesap; sınırsız büyümesin
            return bytes;
        }
    }

    private static byte[] Binary(string sddl)
    {
        var sd = new RawSecurityDescriptor(sddl);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private readonly WriteSession _session;
    private readonly VolumeWriter _vol;
    private readonly ApfsVolume _view;
    private readonly Lock _gate; // = oturumun kilidi (aynı kapsayıcının bütün sürücüleri paylaşır)
    private readonly byte[] _securityDescriptor;
    private readonly Timer _commitTimer;
    private readonly uint _bs;
    private int _openFiles;
    private long _commits, _bytesWritten, _operations; // _gate altında; raporlama için (yazma oturumu sayaçları)
    private long _lastIoTicks = long.MinValue / 2;
    private bool _disposed;

    public event Action<string>? Error;

    /// <summary>
    /// Yalnız günlüğe giden bilgi (bildirim değil): bir klasörde Windows'ta aynı ada düşen Mac adları ek alarak gösteriliyor (
    /// sürücü başına bir kez).
    /// </summary>
    public event Action<string>? Log;

    private int _namesLogged; // ek alan adlar günlüğe bir kez
    private bool _streamNameLogged; // adı yüzünden saklanmayan akış günlüğe bir kez (_gate altında)

    /// <summary>
    /// Kullanıcının başka yerden göremeyeceği değişiklik kaybı: bekleyen değişiklikler diske yazılamadı (commit zamanlayıcısı/
    /// Flush) ya da kapatılırken silinmek istenen dosya silinemedi. <see cref="Error"/>'dan ayrı: hizmet bunları seyreltmeden
    /// bildirir (1.6.4).
    /// </summary>
    public event Action<string>? ChangeLost;

    /// <summary>
    /// Oturumun bir commit'i yarıda kaldı ya da değiştiren bir işlem değişiklik evresinde düştü (1.8.1; <see cref="WriteSession.IsFaulted"/>):
    /// oturum bir daha yazmaz, tek doğru yol kaydetmeden bırakmak. Oturum başına BİR kez gelir (arızayı yaşayan sürücüden; çok birimde
    /// öbür sürücüler sessizce hata döner). Bir
    /// dinleyici varsa bu hata <see cref="ChangeLost"/>'a GİTMEZ (çift uyarı olmasın); yoksa eskisi gibi ChangeLost. İleti hatanın
    /// kendisidir ("Değişiklikler diske yazılamadı" öneki yok).
    /// </summary>
    public event Action<string>? Faulted;

    public ApfsWritableFileSystem(WriteSession session, int volumeIndex, TimeSpan? commitInterval = null)
    {
        _session = session;
        _gate = session.SyncRoot;
        _vol = session.Volume(volumeIndex);
        _view = _vol.View(session.Container);
        _bs = session.Container.BlockSize;
        var sd = new RawSecurityDescriptor(SecurityDescriptorSddl);
        _securityDescriptor = new byte[sd.BinaryLength];
        sd.GetBinaryForm(_securityDescriptor, 0);
        var interval = commitInterval ?? TimeSpan.FromSeconds(5);
        // Zamanlayıcı kurulduğu anın yürütme bağlamını (AsyncLocal'ları) taşımaz: hizmette yazmaya açan isteğin dili ve sayı biçimi
        // oturum boyunca zamanlayıcının ürettiği iletilere ("kaydedilemedi") sızmasın; arka plan işi varsayılanı kullanır
        if (ExecutionContext.IsFlowSuppressed()) _commitTimer = new Timer(_ => CommitIfDirty(), null, interval, interval);
        else
            using (ExecutionContext.SuppressFlow())
                _commitTimer = new Timer(_ => CommitIfDirty(), null, interval, interval);
    }

    public int OpenFileCount => Volatile.Read(ref _openFiles);

    /// <summary>
    /// Kullanımda mı: açık dosya ya da son 3 sn'de okuma/yazma (kopyalama sürüyor olabilir). Commit bekleyen değişiklik sayılmaz:
    /// ayırma onları zaten kalıcı yapar.
    /// </summary>
    public bool IsBusy => ActiveFileCount > 0 || Environment.TickCount64 - Interlocked.Read(ref _lastIoTicks) < 3000;

    private readonly HandleActivity _activity = new();

    /// <summary>Okumayan/yazmayan açık dosyanın boşta sayıldığı süre (ms); bkz. <see cref="HandleActivity"/>.</summary>
    public int HandleIdleMs { get; set; } = HandleActivity.DefaultIdleMs;

    /// <summary>
    /// Etkin açık dosya sayısı (1.9.3): yazma erişimiyle ya da sıralı okumayla açılmış, yeni oluşturulmuş, yakın zamanda açılmış
    /// ya da dosyası okunup yazılmış tanıtıcılar. Uzun süredir boşta duran salt okunur açılış sayılmaz.
    /// </summary>
    public int ActiveFileCount => _activity.ActiveCount(HandleIdleMs);

    private long _lastOpenTicks = long.MinValue / 2;

    /// <summary>Son okuma/yazmanın ya da dosya açılışının anı; Güvenle çıkar'ın ikinci bakışı için (IsBusy açılışı saymaz).</summary>
    public long LastIoTicks => Math.Max(Interlocked.Read(ref _lastIoTicks), Interlocked.Read(ref _lastOpenTicks));

    private int _refuseOpens, _opening;

    /// <summary>
    /// Ayırma kararı verildi (1.8.2): yeni açılış ve oluşturmalar "aygıt bağlı değil" ile reddedilir (bkz.
    /// <see cref="ApfsFileSystem.RefuseOpens"/>; yazma tam bariyerli). Çıkarma vazgeçilirse geri alınır.
    /// </summary>
    public bool RefuseOpens
    {
        get => Volatile.Read(ref _refuseOpens) != 0;
        set => Interlocked.Exchange(ref _refuseOpens, value ? 1 : 0);
    }

    /// <summary>Şu anda süren açılış/oluşturma sayısı (bkz. <see cref="ApfsFileSystem.OpeningCount"/>).</summary>
    public int OpeningCount => Volatile.Read(ref _opening);

    public bool HasPendingChanges { get { lock (_gate) return _vol.IsDirty; } }

    /// <summary>Oturumun sayaçları: başarılı commit, yazılan bayt, değiştiren işlem (oluştur/yaz/boyut/sil/ad/öznitelik) sayısı.</summary>
    public WriteStats Stats { get { lock (_gate) return new WriteStats(_commits, _bytesWritten, _operations); } }

    /// <summary>
    /// Bekleyen değişiklikleri kalıcı yapar (zamanlayıcı, Flush, ayırma). Döner: başarı, ya da oturum arızalıysa (bu commit ya da
    /// daha önceki bir commit düştüyse) STATUS_DEVICE_NOT_CONNECTED — Flush bunu uygulamaya dürüstçe iletir. Sürücü durdurulduktan
    /// sonra (<see cref="Dispose"/>; terk etmede ayrılmadan önce) Flush ve zamanlayıcı commit etmez: kaydedilmemiş değişiklik varsa
    /// STATUS_DEVICE_NOT_CONNECTED (önceden başarı dönüyordu), yoksa başarı.
    /// </summary>
    public int CommitIfDirty()
    {
        lock (_gate)
        {
            if (_disposed) return _vol.IsDirty ? ApfsFileSystem.StatusDeviceNotConnected : ApfsFileSystem.StatusSuccess;
            if (_session.IsFaulted) return ApfsFileSystem.StatusDeviceNotConnected; // bildirildi (oturum başına bir kez)
            if (!_vol.IsDirty)
            {
                // Yalnız okuyan gezinti de belleği doldurur ve hiç commit etmez (1.9.9). Bekletmede bırakılmaz: kimliği okunamayan
                // diskten düğüm yeniden okunmasın
                if (!Held && !_session.HasUncommittedChanges) _session.TrimNodes();
                return ApfsFileSystem.StatusSuccess;
            }
            if (Held) return ApfsFileSystem.StatusMediaWriteProtected; // bekletmede commit yok (zamanlayıcı, Flush; 1.9.1)
            return CommitLocked();
        }
    }

    /// <summary>Oturumu commit eder (<see cref="_gate"/> altında); düşerse arızayı bildirir (oturum bir daha yazmaz).</summary>
    private int CommitLocked()
    {
        try
        {
            _session.Commit();
            _commits++;
            return ApfsFileSystem.StatusSuccess;
        }
        catch (Exception e)
        {
            if (Faulted is { } faulted) faulted(e.Message); // hatanın kendisi (hizmet "son değişikliklerin bir kısmı…" ayrıntısına koyar)
            else ChangeLost?.Invoke(CoreText.T("Fs.WriteBackFailed", e.Message));
            return ApfsFileSystem.StatusDeviceNotConnected;
        }
    }

    /// <summary>
    /// Değiştiren bir işlemi yürütür; yer yetmediği için reddedilirse (denetim evresi: hiçbir şey değişmedi) ve oturumda kaydedilmemiş
    /// değişiklik varsa bir kez commit edip yeniden dener (1.8.2). Bu işlemde bırakılan bloklar (silinen dosyalar, üzerine
    /// yazılan veri) ancak commit'te boşa çıkar ve değişmiş düğümlerin payı sıfırlanır: dolu diskte silerek açılan yer hemen
    /// kullanılır, çok sayıda silme "disk dolu" ile kesilmez. <see cref="_gate"/> altında çağrılır.
    /// </summary>
    private void WithRoom(Action op)
    {
        try
        {
            op();
            return;
        }
        catch (ApfsException e) when (e.Code == ApfsErrorCode.DiskFull)
        {
            // Durdurulmuş sürücü commit etmez (girişteki Stopped denetimi zaten buraya getirmez)
            if (_disposed || _session.IsFaulted || Held || !_session.HasUncommittedChanges) throw;
            // Commit düştüyse oturum arızalı ve CommitLocked bunu bildirdi: çağrı "aygıt bağlı değil" döner, ikinci uyarı yok
            if (CommitLocked() != ApfsFileSystem.StatusSuccess) throw new CommitFailedException();
        }
        op();
    }

    /// <summary><see cref="WithRoom"/>'un commit'i düştü (bildirildi): <see cref="ExceptionHandler"/> yalnız durum kodunu döner.</summary>
    private sealed class CommitFailedException : Exception;

    /// <summary>
    /// Oturum arızalıysa ya da sürücü durdurulduysa (<see cref="Dispose"/>; terk etmede ayrılmadan önce) değiştiren çağrılar
    /// diske hiçbir şey vermeden STATUS_DEVICE_NOT_CONNECTED döner (_gate altında okunur; <see cref="Dispose"/> da _gate altında
    /// işaretler: denetimi geçen çağrı bitene dek sürücü durdurulmuş sayılmaz).
    /// </summary>
    private bool Stopped => _disposed || _session.IsFaulted;

    private int _held;

    /// <summary>
    /// Yazma bekletmesi (1.9.1): uykudan önce ve disk kimliği bir kez okunamayınca hizmet sürücüyü bekletir. Bekletmede
    /// değiştiren çağrılar STATUS_MEDIA_WRITE_PROTECTED döner (diske hiçbir şey vermeden), okuma sürer; commit YOK (zamanlayıcı,
    /// Flush, "disk dolu"daki yeniden deneme) — tek istisna hizmetin kendi uyku kaydı (<see cref="CommitForSleep"/>). Kilit almadan
    /// kurulur (süren uzun bir yazma bekletmeyi geciktirmesin); kilidi geçmiş süren çağrı biter, sonrakiler reddedilir.
    /// </summary>
    public void SetWriteHold(bool hold) => Interlocked.Exchange(ref _held, hold ? 1 : 0);

    /// <summary>Sürücü bekletmede mi (<see cref="SetWriteHold"/>).</summary>
    public bool Held => Volatile.Read(ref _held) != 0;

    /// <summary>
    /// Değiştiren çağrının reddi: durdurulmuş/arızalı → STATUS_DEVICE_NOT_CONNECTED; bekletmede → STATUS_MEDIA_WRITE_PROTECTED;
    /// yoksa başarı (yapılabilir). <see cref="_gate"/> altında okunur.
    /// </summary>
    private int Refused => Stopped ? ApfsFileSystem.StatusDeviceNotConnected : Held ? ApfsFileSystem.StatusMediaWriteProtected : ApfsFileSystem.StatusSuccess;

    /// <summary>
    /// Uyku kaydı (1.9.1): bekletmeden SONRA oturumun tek commit'i; oturum kilidi en çok <paramref name="wait"/> beklenir (süren
    /// uzun bir yazma onu tutuyor olabilir). true = değişiklikler diskte (ya da kaydedilecek değişiklik yoktu); false = kilit
    /// alınamadı, oturum arızalı ya da commit düştü (oturum arızalı olur; bildirimi uyanışta hizmet verir, <see cref="Faulted"/> gelmez).
    /// Oturum başına bir kez çağrılır (commit oturumun bütün birimlerini kaydeder).
    /// </summary>
    /// <param name="mayWrite">Kilit alındıktan sonra yeniden sorulur: false ise yazılmaz (ör. hizmet bu arada oturumu disk kimliği
    /// okunamadığı için bekletti).</param>
    public bool CommitForSleep(TimeSpan wait, Func<bool>? mayWrite = null)
    {
        if (!_gate.TryEnter(wait)) return false;
        try
        {
            if (_disposed || _session.IsFaulted) return false;
            if (mayWrite is not null && !mayWrite()) return false;
            if (!_session.HasUncommittedChanges) return true;
            try
            {
                _session.Commit(keepNodes: true); // uyanışta disk hemen okunamayabilir: bekletilen sürücünün okumaları bellekten sürsün
                _commits++;
                return true;
            }
            catch (Exception) { return false; } // oturum arızalı: diskte önceki checkpoint sağlam
        }
        finally { _gate.Exit(); }
    }

    /// <summary>
    /// Değiştiren bir işlem değişiklik evresinde düşüp oturumu arızalı yaptıysa (<paramref name="ex"/> oturumun
    /// <see cref="WriteSession.FaultCause"/>'u; 1.8.1): <see cref="Faulted"/> hatanın kendisiyle. Oturumu arızalı
    /// yapan istisna tek bir çağrıdan çıkar → oturum başına BİR kez (çok birimde öbür sürücüler girişte arızayı görüp sessizce döner);
    /// commit arızası bu yoldan gelmez (<see cref="CommitIfDirty"/> kendisi bildirir). Dinleyici yoksa false: eski yol (Error/ChangeLost).
    /// </summary>
    private bool ReportFault(Exception ex)
    {
        if (!ReferenceEquals(ex, _session.FaultCause) || Faulted is not { } faulted) return false;
        faulted(ex.Message);
        return true;
    }

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        // Windows önbelleği KAPALI (WinFsp yalnız "sonsuz"da açar): yavaş USB bellekte Gezgin'in büyük kopyası önbellek
        // frenlemesinde kilitlendi — istekler hizmete hiç ulaşmadı, dosyayı açmak isteyen her süreç de askıda kaldı (2026-10-05,
        // yavaşlatılmış görüntüyle yeniden üretildi). Önbelleksiz her yazma doğrudan buraya gelir.
        host.FileInfoTimeout = 1_000;
        host.DirInfoTimeout = 1_000;
        host.VolumeInfoTimeout = 1_000;
        host.SecurityTimeout = 60_000;
        host.CaseSensitiveSearch = !_view.IsCaseInsensitive;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        host.NamedStreams = true; // 1.9.4: ek veri akışları ↔ xattr (WindowsStreams)
        host.PostCleanupWhenModifiedOnly = false;
        host.FlushAndPurgeOnCleanup = true;
        host.PassQueryDirectoryPattern = false;
        host.FileSystemName = "APFS";
        host.VolumeCreationTime = (ulong)ApfsFileSystem.ToFileTime(_view.LastModTimeNs);
        host.VolumeSerialNumber = BitConverter.ToUInt32(_view.Uuid.ToByteArray(), 0);
        return ApfsFileSystem.StatusSuccess;
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        lock (_gate)
        {
            volumeInfo.TotalSize = _session.Container.Superblock.BlockCount * _bs;
            // Yedek pay ve commit'in ayıracağı üst veri düşülür: Gezgin'in kopyadan önceki "yer var mı" denetimi doğru çıksın
            volumeInfo.FreeSize = _vol.AvailableBytes();
        }
        volumeInfo.SetVolumeLabel(Apfs.Util.TextClamp.Prefix(_view.Name, 32)); // Windows etiket sınırı; vekil çifti bölünmez
        return ApfsFileSystem.StatusSuccess;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Düğümler ve yol çözümü

    /// <summary>Dosya/klasör ya da (1.9.4) onun bir ek veri akışı: <see cref="Stream"/> = xattr adı (ana akışta null).</summary>
    private sealed class Node(ulong id, string? stream = null, byte[]? security = null)
    {
        public ulong Id { get; } = id;
        public string? Stream { get; } = stream;
        /// <summary>Açıldığı yola göre güvenlik yanıtı (kutu klasörü; <see cref="SecurityFor"/>); null = sabit yanıt.</summary>
        public byte[]? Security { get; } = security;
        /// <summary>
        /// Ek veri akışı kayda sığmadığı için bu tanıtıcıda SAKLANMIYOR (<see cref="DropStream"/>): yazımlar yok sayılır, boy yalnız
        /// Windows'a tutarlı görünsün diye izlenir (<see cref="DroppedSize"/>).
        /// </summary>
        public bool Dropped { get; set; }
        public ulong DroppedSize { get; set; }
    }

    private sealed class OpenHandle(bool isDirectory, bool contentReadOnly = false, bool locked = false)
    {
        public bool IsDirectory { get; } = isDirectory;
        /// <summary>
        /// Klon/sıkıştırılmış dosya yazma hakkı açıkça istenmeden (ör. MAXIMUM_ALLOWED) açıldı: açılış geçer, bu tanıtıcıdan
        /// içerik değişikliği (yazma, boyut, üzerine yazma) erişim engellendi alır (NTFS'teki READONLY dosya gibi).
        /// </summary>
        public bool ContentReadOnly { get; } = contentReadOnly;
        /// <summary>
        /// Adı eşlemeden geri dönmeyen (tuhaf; haritadan bulunan) girdi: içeriği de, adı, silinmesi ve öznitelikleri de
        /// değişmez — adla yapılan işlemler eşlemeden geri çevrilmiş adı hedeflerdi.
        /// </summary>
        public bool Locked { get; } = locked;
        public int Released;
        public List<(string Name, FileInfo Info)>? Listing;
        /// <summary>
        /// Bu tanıtıcıda yazma zamanı açıkça ayarlandı: sonraki yazım ve boy değişiklikleri değiştirme zamanına dokunmaz (NTFS gibi;
        /// 1.9.1). _gate altında.
        /// </summary>
        public bool KeepWriteTime;
    }

    /// <summary>Yolun girdisi; <paramref name="name"/> son bileşenin Mac adı, <paramref name="canonical"/> bkz. <see cref="WindowsPath.Resolve"/>.</summary>
    private Inode Resolve(string fileName, out List<string> shown, out string name, out bool canonical) =>
        WindowsPath.Resolve(_view, WindowsPath.Split(fileName), out shown, out name, out canonical);

    /// <summary>
    /// Yolun üst klasörü ve son bileşenin APFS adı (eşlemeden geri çevrilmiş; oluşturma, silme ve ad değiştirme bu adı kullanır).
    /// <c>Odd</c>: son bileşen haritadan bulunan (tuhaf) bir girdiye gidiyor — adla işlem o girdiyi değil eşlemeden geri çevrilmiş
    /// adı hedeflerdi; o ada oluşturma/ad değiştirme bir çakışma doğurur. <c>Shadowed</c>: üst yolun bir bileşeni haritadan (tuhaf
    /// adlı klasörün altı): altında oluşturma, ad değiştirme ve silme "erişim engellendi" — klasörün kendisi gibi.
    /// </summary>
    private (Inode Parent, string Name, bool Odd, bool Shadowed) ResolveParent(string fileName)
    {
        var parts = WindowsPath.Split(fileName);
        if (parts.Length == 0) throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.T("Fs.RootDirectory"));
        var parent = WindowsPath.Resolve(_view, parts[..^1], out _, out _, out bool parentCanonical);
        if (!parent.IsDirectory) throw new ApfsException(ApfsErrorCode.NotFound, fileName);
        bool odd = WindowsNameMap.Find(_view.GetDirectory(parent.Id), parts[^1], out bool canonical) is not null && !canonical;
        return (parent, WindowsNames.FromWindows(parts[^1]), odd, !parentCanonical);
    }

    /// <summary>
    /// Hedef ad Windows'un aygıt saydığı bir ad (CON, aux.txt…; uzun yol önekiyle ya da uzantılı adları dosya sayan Windows 11'den
    /// gelebilir): oluşturma/ad değiştirme "ad geçersiz" — böyle bir dosya sonra başka adla (<c>CON_</c>) ve kilitli görünürdü.
    /// </summary>
    private static void RefuseReservedTarget(string fileName)
    {
        var parts = WindowsPath.Split(fileName);
        if (parts.Length > 0 && WindowsNames.IsReserved(parts[^1])) throw new ApfsException(ApfsErrorCode.InvalidName, fileName);
    }

    /// <summary>Hedef ad haritadan bulunan bir girdiye gidiyor: oluşturma/ad değiştirme reddedilir ("ad zaten var").</summary>
    private static void RefuseOddTarget(bool odd, string fileName)
    {
        if (odd) throw new ApfsException(ApfsErrorCode.AlreadyExists, fileName);
    }

    /// <summary>
    /// 1.9.4: harf duyarlı birimde hedef ad klasördeki bir girdiyle yalnız harf büyüklüğünde ayrılıyorsa (katlanmış anahtar
    /// aynı, ad bayt bayt farklı) oluşturma/ad değiştirme "ad zaten var" — Windows'ta ikisi aynı addır; yeni dosya anında "~2" ile ve
    /// kilitli görünürdü. <paramref name="source"/> (ad değiştirmede taşınan girdi) sayılmaz: yalnız harf büyüklüğünü değiştirmek serbest.
    /// Bayt bayt aynı ad bugünkü kurallarla (oluşturmada çakışma, ad değiştirmede üzerine yazma) — o ad gölgedeki bir ikizse değil:
    /// görünen <c>Kitap.txt</c>'yi <c>kitap.txt</c> yapmak Windows için harf değişikliği, diskte gizli ikizin üzerine yazmaydı.
    /// </summary>
    private void RefuseCaseTwinTarget(Inode parent, string name, DirEntry? source, string fileName)
    {
        if (_view.IsCaseInsensitive) return;
        var dir = _view.GetDirectory(parent.Id);
        foreach (var x in dir.FoldCandidates(name))
            if (!ReferenceEquals(x, source) && (!string.Equals(x.Name, name, StringComparison.Ordinal) || WindowsNameMap.IsMapped(dir, x)))
                throw new ApfsException(ApfsErrorCode.AlreadyExists, fileName);
    }

    private FileInfo InfoOf(Inode ino, string name)
    {
        ulong size = ino.IsDirectory ? 0 : ino.IsSymlink ? (ulong)System.Text.Encoding.UTF8.GetByteCount(_view.ReadSymlinkTarget(ino.Id) ?? "") : _view.GetFileSize(ino);
        uint attr = (ino.IsDirectory ? FileAttributeDirectory : 0) | ino.WindowsAttributes; // salt okunur, sistem (1.9.4; arşiv saklanmaz)
        if (ino.IsHidden || (name.StartsWith('.') && name is not "." and not "..")) attr |= FileAttributeHidden;
        var fi = default(FileInfo);
        fi.FileAttributes = attr == 0 ? FileAttributeNormal : attr;
        fi.FileSize = size;
        fi.AllocationSize = (size + _bs - 1) / _bs * _bs;
        fi.CreationTime = (ulong)ApfsFileSystem.ToFileTime(ino.CreateTimeNs);
        fi.LastAccessTime = (ulong)ApfsFileSystem.ToFileTime(ino.AccessTimeNs);
        fi.LastWriteTime = (ulong)ApfsFileSystem.ToFileTime(ino.ModTimeNs);
        fi.ChangeTime = (ulong)ApfsFileSystem.ToFileTime(ino.ChangeTimeNs);
        fi.IndexNumber = ino.Id;
        fi.HardLinks = ino.IsDirectory ? 0 : (uint)Math.Max(1, ino.ChildrenOrLinks);
        return fi;
    }

    private FileInfo InfoOf(ulong id) => InfoOf(_view.GetInode(id), "");

    /// <summary>Düğümün bilgisi: ek veri akışında ana dosyanınki, boyu akışın (akış klasör değildir; WinFsp memfs gibi).</summary>
    private FileInfo InfoOf(Node node)
    {
        var fi = InfoOf(node.Id);
        if (node.Stream is not { } stream) return fi;
        ulong size = node.Dropped ? node.DroppedSize : StreamSize(node.Id, stream);
        uint attr = fi.FileAttributes & ~FileAttributeDirectory;
        fi.FileAttributes = attr == 0 ? FileAttributeNormal : attr;
        fi.FileSize = size;
        fi.AllocationSize = (size + _bs - 1) / _bs * _bs;
        return fi;
    }

    /// <summary>Akışın (xattr) boyu; yoksa (silinmiş) 0.</summary>
    private ulong StreamSize(ulong id, string xattr)
    {
        foreach (var (n, size) in WindowsPath.Streams(_view, id))
            if (n == xattr) return size;
        return 0;
    }

    /// <summary>Gömülü akışın içeriği (yazmadan önce; veri akışında saklanan xattr bu sürümde yazılmaz → yazıcı reddeder).</summary>
    private byte[] StreamBytes(ulong id, string xattr) => _view.ReadXattr(id, xattr, WindowsStreams.MaxEmbedded) ?? [];

    /// <summary>
    /// Kayda sığmayan ek veri akışı (1.9.4 yayın kapısı, kullanıcı 2026-12-08): SAKLANMAZ, Windows'a başarı döner. "Dosya çok büyük"
    /// dönünce CopyFileEx ve Gezgin bütün dosyayı kopyalamıyordu (ölçüldü: 9 durum kodunun hiçbiri akışı atlatmıyor; sürücü akış
    /// desteği bildirdiği için Gezgin "özellikler olmadan kopyala" da sormuyor). Varsa eski GÖMÜLÜ akış silinir (yarım akış saklanmaz);
    /// bu tanıtıcıdan sonraki yazımlar yok sayılır, boyu <paramref name="size"/>. Mac'in veri akışında tuttuğu büyük xattr'a dokunulmaz
    /// (Windows onu yazamaz: eskisi gibi erişim engellendi). Günlüğe tanıtıcı başına bir satır. <see cref="_gate"/> altında.
    /// Windows'tan yazılamayan ADLI akış da böyle (1.9.9; <see cref="WindowsStreams.IsWritableName"/>): Mac'in SMB ile PC'ye bıraktığı
    /// <c>com.apple.*</c> akışı "ad geçersiz" dönünce dosya hiç kopyalanmıyordu. O adda var olan xattr Mac'in kendi verisidir: ASLA
    /// silinmez, aranmaz bile. Günlüğe sürücü başına bir satır (ağdan gelen her dosyada birkaç tane olur).
    /// </summary>
    private void DropStream(Node node, string stream, ulong size)
    {
        if (!node.Dropped && !WindowsStreams.IsWritableName(stream))
        {
            node.Dropped = true;
            if (!_streamNameLogged) Log?.Invoke(CoreText.T("Fs.StreamNameNotKept", stream));
            _streamNameLogged = true;
        }
        if (!node.Dropped)
        {
            foreach (var (name, flags, _) in _view.ListXattrs(node.Id))
            {
                if (name != stream) continue;
                if ((flags & ApfsVolume.XattrDataEmbedded) == 0)
                    throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("VolWriter.XattrStreamReadOnly", stream));
                WithRoom(() => _vol.RemoveXattr(node.Id, stream));
                _operations++;
                Touched();
            }
            node.Dropped = true;
            Log?.Invoke(CoreText.T("Fs.StreamNotKept", stream, size, WindowsStreams.MaxEmbedded));
        }
        node.DroppedSize = size;
    }

    /// <summary>
    /// Akışın yeni içeriği; kayda sığmıyorsa (uzun adla 3 804 bayttan az da olabilir) <see cref="DropStream"/> ve false.
    /// </summary>
    private bool PutStream(Node node, string stream, byte[] value)
    {
        try { WithRoom(() => _vol.SetXattr(node.Id, stream, value)); }
        catch (ApfsException e) when (e.Code == ApfsErrorCode.TooLarge)
        {
            DropStream(node, stream, (ulong)value.Length);
            return false;
        }
        _operations++;
        return true;
    }

    /// <summary>
    /// Ek veri akışının sahibi: ana yol çözülür; ana girdi bugünkü yolla bulunmalı (tuhaf/eşlenmiş adlı girdinin akışı da kilitli)
    /// ve sembolik bağ olmamalı.
    /// </summary>
    private Inode ResolveStreamOwner(string mainPath, out List<string> shown, out bool canonical)
    {
        var ino = Resolve(mainPath, out shown, out _, out canonical);
        if (ino.IsSymlink) throw new ApfsException(ApfsErrorCode.NotFound, mainPath);
        return ino;
    }

    private void Touched() => Interlocked.Exchange(ref _lastIoTicks, Environment.TickCount64);

    /// <summary>
    /// FILETIME → APFS zaman damgası; null = değiştirme. 0 "değiştirme", −1 "bu tanıtıcıdaki yazımlar zamanı güncellemesin", −2
    /// "yeniden güncellesin" demektir (FILE_BASIC_INFO): üçü de zamanı DEĞİŞTİRMEZ (önceden −2 2185 yılına dönüyordu), öbür
    /// negatif değerler de geçersizdir. APFS'in aralığı (işaretli 64 bit ns: 1677-09-21 … 2262-04-11) dışındaki tarih en yakın
    /// sınıra kırpılır (önceden taşıp anlamsız bir tarihe dönüyordu); 1970 öncesi negatif yazılır.
    /// </summary>
    internal static long? FromFileTime(ulong ft)
    {
        if (ft == 0 || (long)ft < 0) return null;
        Int128 ns = ((Int128)(long)ft - ApfsFileSystem.UnixEpochFileTime) * 100;
        return (long)Int128.Clamp(ns, long.MinValue, long.MaxValue);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Açma, okuma, listeleme

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        lock (_gate)
        {
            string main = WindowsPath.SplitStream(fileName, out string? stream);
            if (stream is null)
            {
                var ino = Resolve(main, out _, out string name, out _);
                fileAttributes = InfoOf(ino, name).FileAttributes;
                // Klasörün salt okunur niteliği WinFsp'nin denetimlerine verilmez (1.9.9): yeni dosyanın "kapanınca sil" isteğini ÜST
                // klasörün niteliğiyle karşılaştırıp reddediyordu (NTFS reddetmez). Klasörün kendi koruması OpenCore, CanDelete ve
                // Rename'de; listeleme ve olağan açılış niteliği göstermeyi sürdürür
                if (ino.IsDirectory) fileAttributes &= ~FileAttributeReadOnly;
            }
            else
            {
                // Akış: ana dosyanın nitelikleri (WinFsp salt okunur denetimi bunlarla yapar); akış yoksa "bulunamadı" → oluşturma
                var ino = ResolveStreamOwner(main, out _, out _);
                string xattr = WindowsPath.FindStream(_view, ino.Id, stream) ?? throw new ApfsException(ApfsErrorCode.NotFound, fileName);
                fileAttributes = InfoOf(new Node(ino.Id, xattr)).FileAttributes;
            }
        }
        if (securityDescriptor is not null) securityDescriptor = SecurityFor(WindowsPath.SplitStream(fileName, out _));
        return ApfsFileSystem.StatusSuccess;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        Interlocked.Increment(ref _opening); // red denetiminden ÖNCE (Güvenle çıkar süren açılışı bekler)
        try
        {
            return OpenCore(fileName, createOptions, grantedAccess, out fileNode, out fileDesc, out fileInfo, out normalizedName);
        }
        finally { Interlocked.Decrement(ref _opening); }
    }

    private int OpenCore(string fileName, uint createOptions, uint grantedAccess,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _refuseOpens) != 0)
            {
                fileNode = null!;
                fileDesc = null!;
                fileInfo = default;
                normalizedName = null!;
                return ApfsFileSystem.StatusDeviceNotConnected;
            }
            string main = WindowsPath.SplitStream(fileName, out string? stream);
            Inode ino;
            List<string> shown;
            string name = "";
            bool canonical;
            string? xattr = null;
            if (stream is null) ino = Resolve(main, out shown, out name, out canonical);
            else
            {
                ino = ResolveStreamOwner(main, out shown, out canonical);
                xattr = WindowsPath.FindStream(_view, ino.Id, stream) ?? throw new ApfsException(ApfsErrorCode.NotFound, fileName);
            }
            bool isDirectory = ino.IsDirectory && xattr is null; // akış klasör değildir
            // Salt okunur klasörün kendisi "kapanınca sil" ile açılmaz (NTFS gibi): çekirdek son kapanışta CanDelete'e sormadan siler
            if (isDirectory && (createOptions & FileDeleteOnClose) != 0 && (ino.WindowsAttributes & WindowsStreams.ReadOnly) != 0)
            {
                fileNode = null!;
                fileDesc = null!;
                fileInfo = default;
                normalizedName = null!;
                return StatusCannotDelete;
            }
            if (xattr is null && ino.IsDataless && _view.GetFileSize(ino) == 0) ApfsFileSystem.RequireContentOnDisk(_view, ino, name, createOptions, grantedAccess);
            // Akış (1.9.4): ana dosyanın içerik kuralı (açılamayan sıkıştırma/tuhaf ad); veri akışında saklanan (macOS'un büyük) xattr da
            // bu sürümde yazılmaz
            bool readOnlyContent = !canonical || _vol.IsContentReadOnly(ino.Id) || (xattr is not null && !IsEmbeddedStream(ino.Id, xattr));
            // İçeriği yalnız bulutta olan dosya, macOS'un bu sürümün açamadığı türde sıkıştırdığı dosya (klon ve açılabilen sıkıştırılmış 1.9.4'ten beri yazılabilir) ve adı eşlemeden geri dönmeyen (tuhaf) dosya: içeriğe yazma erişimi AÇIKÇA
            // istenmişse açılışta reddedilir (Windows'un READONLY
            // dosyasındaki gibi); yoksa açılış başarılı olur ve ilk yazma uygulamaya "Bad file descriptor" gibi anlaşılmaz bir hatayla
            // düşer. MAXIMUM_ALLOWED gibi yazma istemeyen açılış ise açılır, yalnız o tanıtıcıdan içerik değişikliği reddedilir
            // (1.4.0 P2.7). İstenen erişim okunamazsa eski davranış: yazma hakkı verilmişse ret. Okuma, öznitelik/zaman, ad
            // değiştirme ve silme (DELETE erişimi) etkilenmez.
            bool contentReadOnly = false;
            if (!isDirectory && (grantedAccess & (FileWriteData | FileAppendData)) != 0 && readOnlyContent)
            {
                if (!RequestedAccess.TryGet(createOptions, grantedAccess, out uint desired)
                    || (RequestedAccess.MapGeneric(desired) & (FileWriteData | FileAppendData)) != 0)
                {
                    fileNode = null!;
                    fileDesc = null!;
                    fileInfo = default;
                    normalizedName = null!;
                    return ApfsFileSystem.StatusAccessDenied;
                }
                contentReadOnly = true;
            }
            var node = new Node(ino.Id, xattr, SecurityFor(main));
            fileNode = node;
            // Tuhaf girdinin tanıtıcısından içerik de ad, silme ve öznitelik de değişmez
            fileDesc = new OpenHandle(isDirectory, contentReadOnly || (!canonical && !isDirectory), locked: !canonical);
            if (!isDirectory)
            {
                Interlocked.Increment(ref _openFiles);
                _activity.Opened(fileDesc, ino.Id, always: (createOptions & HandleActivity.FileSequentialOnly) != 0
                    || (!contentReadOnly && (grantedAccess & HandleActivity.ChangingAccess) != 0));
                Interlocked.Exchange(ref _lastOpenTicks, Environment.TickCount64); // açılış da etkinlik (yalnız Güvenle çıkar'ın ikinci bakışı)
            }
            fileInfo = xattr is null ? InfoOf(ino, name) : InfoOf(node);
            if (xattr is null && !isDirectory && name.StartsWith('.') && Overwrites(createOptions)) ShowUnhidden(ref fileInfo);
            normalizedName = ApfsFileSystem.SameLengthOrNull("\\" + string.Join('\\', shown) + (xattr is null ? "" : ":" + xattr), fileName);
            return ApfsFileSystem.StatusSuccess;
        }
    }

    /// <summary>
    /// Açılış var olan dosyanın üzerine yazacak mı: WinFsp isteğin kipini <paramref name="createOptions"/>'ın üst baytında iletir
    /// (FILE_SUPERSEDE 0, FILE_OVERWRITE 4, FILE_OVERWRITE_IF 5).
    /// </summary>
    private static bool Overwrites(uint createOptions) => (createOptions >> 24) is 0 or 4 or 5;

    /// <summary>
    /// Noktayla başlayan dosyanın üzerine yazılırken açılış yanıtından Gizli çıkar (1.9.9). Çekirdek, yanıtta Gizli olup istekte olmayan
    /// üzerine yazmayı daha <see cref="Overwrite"/>'a gelmeden "erişim engellendi" ile reddediyor (NTFS'in gerçekten gizli dosyadaki
    /// davranışı); nokta adında Gizli'yi biz gösterdiğimiz için <c>.env</c>, <c>.gitignore</c>, <c>.DS_Store</c> ikinci kez
    /// kaydedilemiyordu. UF_HIDDEN kuruluyken de: Mac'te nokta adına bir şey katmaz, gösterdiğimiz niteliği geri yazan programlar koyar.
    /// Listeleme ve olağan açılış Gizli göstermeyi sürdürür; noktasız gizli dosya yine reddedilir.
    /// </summary>
    private static void ShowUnhidden(ref FileInfo info)
    {
        uint attr = info.FileAttributes & ~FileAttributeHidden;
        info.FileAttributes = attr == 0 ? FileAttributeNormal : attr;
    }

    /// <summary>Akış kayda gömülü mü (Windows'tan yazılabilir; macOS'un 3 804 bayttan büyük xattr'ı veri akışındadır).</summary>
    private bool IsEmbeddedStream(ulong id, string xattr)
    {
        foreach (var (n, flags, _) in _view.ListXattrs(id))
            if (n == xattr) return (flags & ApfsVolume.XattrDataEmbedded) != 0;
        return false;
    }

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes, byte[] securityDescriptor,
        ulong allocationSize, out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        Interlocked.Increment(ref _opening); // red denetiminden ÖNCE
        try
        {
            return CreateCore(fileName, createOptions, fileAttributes, allocationSize, out fileNode, out fileDesc, out fileInfo, out normalizedName);
        }
        finally { Interlocked.Decrement(ref _opening); }
    }

    private int CreateCore(string fileName, uint createOptions, uint fileAttributes, ulong allocationSize,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        lock (_gate)
        {
            int refused = Volatile.Read(ref _refuseOpens) != 0 ? ApfsFileSystem.StatusDeviceNotConnected : Refused;
            // Kutu açık (kayıtlı) bağlamada Windows kökte kendi klasörünü kurmaya kalkabilir (dizin oluşturma, geri yükleme noktası):
            // Mac diskine kendiliğinden yazılmasın (1.9.4)
            if (refused == ApfsFileSystem.StatusSuccess && RecycleBin && IsSystemVolumeInformation(WindowsPath.SplitStream(fileName, out _)))
                refused = ApfsFileSystem.StatusAccessDenied;
            if (refused != ApfsFileSystem.StatusSuccess)
            {
                fileNode = null!;
                fileDesc = null!;
                fileInfo = default;
                normalizedName = null!;
                return refused;
            }
            if (WindowsPath.SplitStream(fileName, out string? stream) is var main && stream is not null)
                return CreateStream(main, stream, createOptions, allocationSize, out fileNode, out fileDesc, out fileInfo, out normalizedName);
            var (parent, name, odd, shadowed) = ResolveParent(fileName);
            if (shadowed)
            {
                fileNode = null!;
                fileDesc = null!;
                fileInfo = default;
                normalizedName = null!;
                return ApfsFileSystem.StatusAccessDenied;
            }
            RefuseOddTarget(odd, fileName);
            RefuseReservedTarget(fileName);
            RefuseCaseTwinTarget(parent, name, null, fileName);
            bool dir = (createOptions & FileDirectoryFile) != 0;
            if (!dir) WithRoom(() => _vol.EnsureNewFileRoom(allocationSize)); // ön ayırma: sığmazsa dosya hiç oluşturulmaz
            // Gizli bayrağı ve DOS nitelikleri oluşturmayla tek işlemde (yarım kalmaz)
            bool hidden = (fileAttributes & FileAttributeHidden) != 0;
            uint dos = fileAttributes & WindowsStreams.StoredMask;
            ulong id = 0;
            WithRoom(() => id = dir ? _vol.CreateDirectory(parent.Id, name, hidden, dos) : _vol.CreateFile(parent.Id, name, hidden, dos));
            _operations++;
            fileNode = new Node(id, security: SecurityFor(fileName));
            fileDesc = new OpenHandle(dir);
            if (!dir)
            {
                Interlocked.Increment(ref _openFiles);
                _activity.Opened(fileDesc, id, always: true); // yeni dosya: yazılmak için oluşturuldu
            }
            fileInfo = InfoOf(id);
            normalizedName = null!;
            Touched();
            return ApfsFileSystem.StatusSuccess;
        }
    }

    /// <summary>
    /// Yeni ek veri akışı (1.9.4): ana dosya/klasör var olmalı ve bugünkü yolla bulunmalı (tuhaf adlı girdinin akışı yok); içeriği
    /// salt okunur dosyaya (açılamayan sıkıştırma) ve Windows'ta salt okunur dosyaya akış eklenmez; adı <see cref="WindowsStreams"/>
    /// kuralından geçmeyen akış oluşmuş sayılır ama saklanmaz (<see cref="DropStream"/>). Ön ayırma yalnız ipucu: sığmayan veri
    /// yazılınca akış yine saklanmaz.
    /// </summary>
    private int CreateStream(string main, string stream, uint createOptions, ulong allocationSize,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = null!;
        fileDesc = null!;
        fileInfo = default;
        normalizedName = null!;
        if ((createOptions & FileDirectoryFile) != 0) return StatusInvalidParameter; // akış klasör olamaz
        var ino = ResolveStreamOwner(main, out _, out bool canonical);
        if (!canonical || _vol.IsContentReadOnly(ino.Id) || (!ino.IsDirectory && (ino.WindowsAttributes & WindowsStreams.ReadOnly) != 0))
            return ApfsFileSystem.StatusAccessDenied;
        if (WindowsStreams.Collides(_view.ListXattrs(ino.Id).Select(x => x.Name), stream)) return StatusObjectNameCollision;
        var node = new Node(ino.Id, stream, SecurityFor(main));
        // Ön ayırma yalnız ipucu (yazılan veri sığabilir): akış hep oluşturulur; sığmayan veri gelince saklanmaz (DropStream)
        if (WindowsStreams.IsWritableName(stream)) PutStream(node, stream, []);
        else DropStream(node, stream, 0);
        fileNode = node;
        fileDesc = new OpenHandle(false);
        Interlocked.Increment(ref _openFiles);
        _activity.Opened(fileDesc, ino.Id, always: true);
        fileInfo = InfoOf(node);
        Touched();
        return ApfsFileSystem.StatusSuccess;
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes, ulong allocationSize, out FileInfo fileInfo)
    {
        if (fileDesc is OpenHandle { ContentReadOnly: true }) { fileInfo = default; return ApfsFileSystem.StatusAccessDenied; }
        lock (_gate)
        {
            if (Refused is var refused and not ApfsFileSystem.StatusSuccess) { fileInfo = default; return refused; }
            var node = (Node)fileNode;
            ulong id = node.Id;
            _activity.Io(id);
            if (node.Stream is { } stream)
            {
                // Akışın üzerine yazma: yalnız o akış boşalır (nitelikler ana dosyanındır); ön ayırma ipucu (bkz. CreateStream)
                if (node.Dropped) DropStream(node, stream, 0);
                else PutStream(node, stream, []);
                fileInfo = InfoOf(node);
                Touched();
                return ApfsFileSystem.StatusSuccess;
            }
            // İçeriği salt okunur kalan dosya (macOS'un bu sürümün açamadığı türde sıkıştırdığı; klon ve açılabilen sıkıştırılmış dosya
            // 1.9.4'ten beri yazılabilir): SetSize reddeder → "erişim engellendi", öznitelik de değişmeden
            if (_vol.IsContentReadOnly(id)) _vol.SetSize(id, 0);
            // Ön ayırma (eski içeriğin blokları sayılır) ve öznitelik içerik kesilmeden ÖNCE: reddedilirse eski içerik kalır
            if (allocationSize > 0) WithRoom(() => _vol.EnsureNewFileRoom(allocationSize, replacing: id));
            // Nitelikler (NTFS): FILE_SUPERSEDE yenilerini koyar, FILE_OVERWRITE eskilere ekler
            var ino = _view.GetInode(id);
            bool hidden = (fileAttributes & FileAttributeHidden) != 0;
            uint dos = fileAttributes & WindowsStreams.StoredMask;
            if (!replaceFileAttributes) { hidden |= ino.IsHidden; dos |= ino.WindowsAttributes; }
            if (hidden != ino.IsHidden || dos != ino.WindowsAttributes) WithRoom(() => _vol.SetWindowsAttributes(id, hidden, dos));
            WithRoom(() => _vol.SetSize(id, 0));
            // Windows'un adlı akışları silinir (NTFS CREATE_ALWAYS gibi; WinFsp TRUNCATE_EXISTING'i ayırt ettirmiyor); Mac'in xattr'ları
            // (com.apple.*) kalır — 1.9.1 kararı
            WithRoom(() => _vol.RemoveWindowsStreams(id));
            _operations++;
            fileInfo = InfoOf(id);
            Touched();
            return ApfsFileSystem.StatusSuccess;
        }
    }

    public override void Close(object fileNode, object fileDesc) => Release(fileDesc);

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        Release(fileDesc);
        if ((flags & CleanupDelete) == 0 || fileName is null) return;
        lock (_gate)
        {
            if (Refused != ApfsFileSystem.StatusSuccess) return; // CanDelete zaten reddeder; arada arızalandı, durduruldu ya da bekletildiyse silme bellekte bile yapılmaz
            try
            {
                if (fileNode is Node { Stream: { } stream } sn)
                {
                    // Akışın silinmesi: yalnız o xattr (ana dosya kalır)
                    if (fileDesc is OpenHandle { Locked: true }) return;
                    // Başka bir tanıtıcı ya da dosyanın üzerine yazılması onu zaten sildiyse: silinmiş sayılır (bildirim yok)
                    if (WindowsPath.FindStream(_view, sn.Id, stream) != stream) return;
                    WithRoom(() => _vol.RemoveXattr(sn.Id, stream));
                    _operations++;
                    Touched();
                    return;
                }
                var (parent, name, odd, shadowed) = ResolveParent(fileName);
                if (odd || shadowed || fileDesc is OpenHandle { Locked: true }) return; // tuhaf girdi ve altı silinmez (CanDelete zaten reddeder)
                WithRoom(() => _vol.Delete(parent.Id, name));
                _operations++;
                Touched();
            }
            catch (ApfsException e) when (e.Code is not ApfsErrorCode.IoError)
            {
                if (!ReportFault(e)) ChangeLost?.Invoke(CoreText.T("Fs.DeleteFailed", fileName, e.Message));
            }
            catch (CommitFailedException) { } // WithRoom'un commit'i düştü: bildirildi
        }
    }

    private void Release(object fileDesc)
    {
        if (fileDesc is OpenHandle h && !h.IsDirectory && Interlocked.Exchange(ref h.Released, 1) == 0)
        {
            Interlocked.Decrement(ref _openFiles);
            _activity.Closed(h);
        }
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        lock (_gate) fileInfo = InfoOf((Node)fileNode);
        return ApfsFileSystem.StatusSuccess;
    }

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        securityDescriptor = ((Node)fileNode).Security ?? _securityDescriptor;
        return ApfsFileSystem.StatusSuccess;
    }

    public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections, byte[] securityDescriptor) =>
        ApfsFileSystem.StatusSuccess; // APFS'te Windows erişim listesi saklanmaz; kopyalama başarısız olmasın diye sessizce kabul edilir

    public override unsafe int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        bytesTransferred = 0;
        lock (_gate)
        {
            Touched();
            _activity.Io(((Node)fileNode).Id);
            var node = (Node)fileNode;
            var span = new Span<byte>((void*)buffer, (int)Math.Min(length, int.MaxValue));
            if (node.Stream is { } stream)
            {
                if (node.Dropped)
                {
                    // Saklanmayan akış (DropStream): boyu kadar sıfır
                    if (offset >= node.DroppedSize) return ApfsFileSystem.StatusEndOfFile;
                    int n = (int)Math.Min((ulong)span.Length, node.DroppedSize - offset);
                    span[..n].Clear();
                    bytesTransferred = (uint)n;
                    return ApfsFileSystem.StatusSuccess;
                }
                // Ek veri akışı (gömülü ya da macOS'un veri akışındaki xattr'ı)
                var reader = _view.OpenXattrStream(node.Id, stream) ?? throw new ApfsException(ApfsErrorCode.NotFound, stream);
                if (offset >= reader.Length) return ApfsFileSystem.StatusEndOfFile;
                bytesTransferred = (uint)reader.Read(offset, span);
                return ApfsFileSystem.StatusSuccess;
            }
            var ino = _view.GetInode(node.Id);
            if (ino.IsDirectory) return ApfsFileSystem.StatusNotSupported;
            if (ino.IsSymlink)
            {
                var target = System.Text.Encoding.UTF8.GetBytes(_view.ReadSymlinkTarget(ino.Id) ?? "");
                if (offset >= (ulong)target.Length) return ApfsFileSystem.StatusEndOfFile;
                int n = (int)Math.Min((ulong)span.Length, (ulong)target.Length - offset);
                target.AsSpan((int)offset, n).CopyTo(span);
                bytesTransferred = (uint)n;
                return ApfsFileSystem.StatusSuccess;
            }
            if (offset >= _view.GetFileSize(ino)) return ApfsFileSystem.StatusEndOfFile;
            bytesTransferred = (uint)(_vol.ReadsByWindow(ino) ? _vol.Read(node.Id, offset, span) : _view.OpenFile(ino).Read(offset, span));
            return ApfsFileSystem.StatusSuccess;
        }
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker,
        ref object context, out string fileName, out FileInfo fileInfo)
    {
        if (context is not IEnumerator<(string Name, FileInfo Info)> en)
        {
            var h = (OpenHandle)fileDesc;
            // İşaretsiz çağrı baştan taramadır (ilk tarama ya da RestartScan): liste yeniden kurulur — açık tanıtıcıyla yeniden tarayan
            // araç değişiklikleri görsün (1.9.1; önceden tanıtıcı başına bir kez); işaretli çağrı süren taramadır, aynı listeden
            lock (_gate) if (marker is null || h.Listing is null) h.Listing = BuildListing(((Node)fileNode).Id);
            en = ApfsFileSystem.EntriesAfter(h.Listing, marker); // işaret ikili aramayla (liste DirOrder'la sıralı)
            context = en;
        }
        if (en.MoveNext()) { (fileName, fileInfo) = en.Current; return true; }
        fileName = null!;
        fileInfo = default;
        return false;
    }

    private static readonly Comparer<string> DirOrder = Comparer<string>.Create((a, b) =>
    {
        int ra = a == "." ? 0 : a == ".." ? 1 : 2;
        int rb = b == "." ? 0 : b == ".." ? 1 : 2;
        return ra != rb ? ra.CompareTo(rb) : string.CompareOrdinal(a, b);
    });

    private List<(string Name, FileInfo Info)> BuildListing(ulong dirId)
    {
        var dir = _view.GetInode(dirId);
        var list = new List<(string Name, FileInfo Info)>();
        if (dirId != Inode.RootDirId)
        {
            list.Add((".", InfoOf(dir, ".")));
            var parent = _view.TryGetInode(dir.ParentId);
            list.Add(("..", parent is null ? InfoOf(dir, "..") : InfoOf(parent, "..")));
        }
        var index = _view.GetDirectory(dirId);
        bool odd = false;
        foreach (var e in index.Entries)
        {
            try { list.Add((WindowsNameMap.Display(index, e), InfoOf(_view.GetInode(e.FileId), e.Name))); }
            catch (ApfsException ex) when (ex.Code is not ApfsErrorCode.IoError) { Error?.Invoke(CoreText.T("Fs.EntryUnreadable", e.Name, ex.Message)); }
            odd |= WindowsNameMap.IsMapped(index, e);
        }
        if (odd && WindowsPath.SuffixedNotice(index, ref _namesLogged) is { } notice) Log?.Invoke(notice);
        list.Sort((a, b) => DirOrder.Compare(a.Name, b.Name));
        return list;
    }

    public override int GetDirInfoByName(object parentNode, object fileDesc, string fileName, out string normalizedName, out FileInfo fileInfo)
    {
        lock (_gate)
        {
            var index = _view.GetDirectory(((Node)parentNode).Id);
            var entry = WindowsNameMap.Find(index, fileName, out _);
            if (entry is null) { normalizedName = null!; fileInfo = default; return ApfsFileSystem.StatusObjectNameNotFound; }
            normalizedName = ApfsFileSystem.SameLengthOrNull(WindowsPath.Shown(index, entry, fileName), fileName);
            fileInfo = InfoOf(_view.GetInode(entry.FileId), entry.Name);
            return ApfsFileSystem.StatusSuccess;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Değiştirme

    public override unsafe int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, bool writeToEndOfFile,
        bool constrainedIo, out uint bytesTransferred, out FileInfo fileInfo)
    {
        if (fileDesc is OpenHandle { ContentReadOnly: true }) { bytesTransferred = 0; fileInfo = default; return ApfsFileSystem.StatusAccessDenied; }
        lock (_gate)
        {
            if (Refused is var refused and not ApfsFileSystem.StatusSuccess) { bytesTransferred = 0; fileInfo = default; return refused; }
            ulong id = ((Node)fileNode).Id;
            _activity.Io(id);
            if (fileNode is Node { Stream: { } stream } sn)
                return WriteStream(sn, stream, new ReadOnlySpan<byte>((void*)buffer, (int)length), offset, writeToEndOfFile, constrainedIo, out bytesTransferred, out fileInfo);
            ulong size = _vol.GetSize(id);
            if (constrainedIo)
            {
                if (offset >= size) { bytesTransferred = 0; fileInfo = InfoOf(id); return ApfsFileSystem.StatusSuccess; }
                length = (uint)Math.Min(length, size - offset);
            }
            if (writeToEndOfFile) offset = size;
            bool keep = fileDesc is OpenHandle { KeepWriteTime: true };
            WithRoom(() => _vol.Write(id, offset, new ReadOnlySpan<byte>((void*)buffer, (int)length), keep));
            _operations++;
            _bytesWritten += length;
            bytesTransferred = length;
            fileInfo = InfoOf(id);
            Touched();
            return ApfsFileSystem.StatusSuccess;
        }
    }

    /// <summary>
    /// Ek veri akışına yazma (1.9.4): akış kayda gömülüdür → oku-değiştir-yaz (en çok 3 804 bayt; aşan yazımda akış saklanmaz,
    /// <see cref="DropStream"/>). <see cref="_gate"/> altında.
    /// </summary>
    private int WriteStream(Node node, string stream, ReadOnlySpan<byte> data, ulong offset, bool writeToEndOfFile, bool constrainedIo,
        out uint bytesTransferred, out FileInfo fileInfo)
    {
        if (node.Dropped)
        {
            // Saklanmayan akış: yazım yok sayılır, boy izlenir
            if (writeToEndOfFile) offset = node.DroppedSize;
            if (constrainedIo) bytesTransferred = offset >= node.DroppedSize ? 0 : (uint)Math.Min((ulong)data.Length, node.DroppedSize - offset);
            else
            {
                bytesTransferred = (uint)data.Length;
                node.DroppedSize = Math.Max(node.DroppedSize, offset + (ulong)data.Length);
            }
            fileInfo = InfoOf(node);
            return ApfsFileSystem.StatusSuccess;
        }
        var cur = StreamBytes(node.Id, stream);
        ulong size = (ulong)cur.Length;
        if (constrainedIo)
        {
            if (offset >= size) { bytesTransferred = 0; fileInfo = InfoOf(node); return ApfsFileSystem.StatusSuccess; }
            data = data[..(int)Math.Min((ulong)data.Length, size - offset)];
        }
        if (writeToEndOfFile) offset = size;
        if (offset > WindowsStreams.MaxEmbedded || (ulong)data.Length > WindowsStreams.MaxEmbedded - offset)
        {
            DropStream(node, stream, Math.Max(size, offset + (ulong)data.Length));
            bytesTransferred = (uint)data.Length;
            fileInfo = InfoOf(node);
            return ApfsFileSystem.StatusSuccess;
        }
        var next = new byte[Math.Max(size, offset + (ulong)data.Length)];
        cur.CopyTo(next, 0);
        data.CopyTo(next.AsSpan((int)offset));
        if (PutStream(node, stream, next)) _bytesWritten += data.Length;
        bytesTransferred = (uint)data.Length;
        fileInfo = InfoOf(node);
        Touched();
        return ApfsFileSystem.StatusSuccess;
    }

    /// <summary>
    /// Ek veri akışlarının listesi (1.9.4; FileStreamInformation): dosyada önce ana akış (adsız), sonra Windows'a gösterilen xattr'lar
    /// (<see cref="WindowsStreams.IsStream"/>). Akışın tanıtıcısından ana dosyanınkiler.
    /// </summary>
    public override bool GetStreamEntry(object fileNode, object fileDesc, ref object context, out string streamName,
        out ulong streamSize, out ulong streamAllocationSize)
    {
        if (context is not IEnumerator<(string Name, ulong Size)> en)
        {
            var list = new List<(string Name, ulong Size)>();
            lock (_gate)
            {
                var ino = _view.GetInode(((Node)fileNode).Id);
                if (!ino.IsDirectory) list.Add(("", InfoOf(ino, "").FileSize));
                list.AddRange(WindowsPath.Streams(_view, ino.Id));
            }
            en = list.GetEnumerator();
            context = en;
        }
        if (en.MoveNext())
        {
            (streamName, streamSize) = en.Current;
            streamAllocationSize = (streamSize + _bs - 1) / _bs * _bs;
            return true;
        }
        streamName = null!;
        streamSize = streamAllocationSize = 0;
        return false;
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        if (fileDesc is OpenHandle { ContentReadOnly: true }) { fileInfo = default; return ApfsFileSystem.StatusAccessDenied; }
        lock (_gate)
        {
            if (Refused is var refused and not ApfsFileSystem.StatusSuccess) { fileInfo = default; return refused; }
            ulong id = ((Node)fileNode).Id;
            _activity.Io(id);
            if (fileNode is Node { Stream: { } stream } sn)
            {
                // Akış: dosyadan küçükse ya da boy değişikliğiyse akış kısalır/uzar (sıfırla); kayda (3 804 bayt) sığmayacaksa ya da
                // zaten saklanmıyorsa saklanmaz (yalnız boy izlenir)
                // Ayırma boyutu yalnız ipucu: büyükse yok sayılır (yazılan veri sığabilir), küçükse akış kısalır (WinFsp sözleşmesi)
                if (sn.Dropped)
                {
                    if (!setAllocationSize || newSize < sn.DroppedSize) sn.DroppedSize = newSize;
                }
                else if (newSize > WindowsStreams.MaxEmbedded)
                {
                    if (!setAllocationSize) DropStream(sn, stream, newSize);
                }
                else
                {
                    var cur = StreamBytes(id, stream);
                    if (!setAllocationSize || newSize < (ulong)cur.Length)
                    {
                        var next = new byte[newSize];
                        cur.AsSpan(0, (int)Math.Min((ulong)cur.Length, newSize)).CopyTo(next);
                        PutStream(sn, stream, next);
                    }
                }
                fileInfo = InfoOf(sn);
                Touched();
                return ApfsFileSystem.StatusSuccess;
            }
            // Ayırma boyutu yalnızca bir ipucu; dosyadan küçükse dosya kısalır (WinFsp sözleşmesi). Büyükse hiçbir şey ayrılmaz ama
            // o kadar veri şimdi sığmıyorsa "disk dolu" (önceden yer denetlenmeden başarılı dönüyor, kopya sonda kesiliyordu)
            if (!setAllocationSize || newSize < _vol.GetSize(id))
            {
                // Dosya sonunu büyütmek NTFS'teki gibi yer ister (1.9.1): sığmazsa "disk dolu", dosya değişmez; büyüme yine
                // delik olarak yazılır (APFS'te ön ayırma yok) — önceden yer denetlenmeden kabul ediliyor, yazım ortada kesiliyordu
                if (!setAllocationSize && newSize > _vol.GetSize(id)) WithRoom(() => _vol.EnsureAllocationRoom(id, newSize));
                bool keep = fileDesc is OpenHandle { KeepWriteTime: true };
                WithRoom(() => _vol.SetSize(id, newSize, keep));
                _operations++;
            }
            else WithRoom(() => _vol.EnsureAllocationRoom(id, newSize));
            fileInfo = InfoOf(id);
            Touched();
            return ApfsFileSystem.StatusSuccess;
        }
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime, ulong lastAccessTime,
        ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        if (fileDesc is OpenHandle { Locked: true }) { fileInfo = default; return ApfsFileSystem.StatusAccessDenied; }
        lock (_gate)
        {
            if (Refused is var refused and not ApfsFileSystem.StatusSuccess) { fileInfo = default; return refused; }
            var node = (Node)fileNode;
            ulong id = node.Id; // akışın tanıtıcısından da: nitelik ve zamanlar ana dosyanındır
            // Gizli = UF_HIDDEN; salt okunur, sistem nitelik xattr'ında (1.9.4) — ikisi tek işlemde
            if (fileAttributes != uint.MaxValue)
                WithRoom(() => _vol.SetWindowsAttributes(id, (fileAttributes & FileAttributeHidden) != 0, fileAttributes & WindowsStreams.StoredMask));
            long? create = FromFileTime(creationTime), write = FromFileTime(lastWriteTime), change = FromFileTime(changeTime), access = FromFileTime(lastAccessTime);
            // Yalnız 0/−1/−2 geldiyse hiçbir zaman değişmez (değişiklik zamanı da)
            if (create is not null || write is not null || change is not null || access is not null)
                WithRoom(() => _vol.SetTimes(id, create, write, change, access));
            // Açıkça verilen yazma zamanı bu tanıtıcının sonraki yazımlarında korunur. WinFsp "-1" (askıya al) değerini 0 olarak
            // iletiyor (ölçüldü): ayırt edilemez, desteklenmez
            if (write is not null && fileDesc is OpenHandle h) h.KeepWriteTime = true;
            _operations++;
            fileInfo = InfoOf(node);
            return ApfsFileSystem.StatusSuccess;
        }
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        if (fileDesc is OpenHandle { Locked: true }) return ApfsFileSystem.StatusAccessDenied; // tuhaf girdi silinmez
        lock (_gate)
        {
            if (Refused is var refused and not ApfsFileSystem.StatusSuccess) return refused;
            var node = (Node)fileNode;
            var ino = _view.GetInode(node.Id);
            // Windows'ta salt okunur dosya ve klasör (ve dosyanın akışları) silinmez (NTFS gibi; 1.9.4)
            if ((ino.WindowsAttributes & WindowsStreams.ReadOnly) != 0 && (node.Stream is null || !ino.IsDirectory)) return StatusCannotDelete;
            if (node.Stream is not null) return ApfsFileSystem.StatusSuccess;
            return ino.IsDirectory && ino.ChildrenOrLinks > 0 ? StatusDirectoryNotEmpty : ApfsFileSystem.StatusSuccess;
        }
    }

    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists)
    {
        lock (_gate)
        {
            if (Refused is var refused and not ApfsFileSystem.StatusSuccess) return refused;
            // Akışın adı değiştirilmez (1.9.4; NTFS'te de nadir)
            if (fileNode is Node { Stream: not null } || WindowsPath.SplitStream(newFileName, out string? newStream) is var _ && newStream is not null)
                return StatusInvalidParameter;
            // tuhaf girdinin adı değişmez; hedef ad tuhaf bir girdiye gidiyorsa çakışma (üzerine yazma da)
            // Kutu açıkken korunan yollar ne hedef ne kaynak olur (1.9.4): kenara çekilen kullanıcı klasörü sabit yanıtı alır
            if (RecycleBin && (RefusedRenameTarget(newFileName) || RefusedRenameTarget(fileName))) return ApfsFileSystem.StatusAccessDenied;
            var (srcParent, srcName, srcOdd, srcShadowed) = ResolveParent(fileName);
            if (srcOdd || srcShadowed || fileDesc is OpenHandle { Locked: true }) return ApfsFileSystem.StatusAccessDenied;
            var (dstParent, dstName, dstOdd, dstShadowed) = ResolveParent(newFileName);
            if (dstShadowed) return ApfsFileSystem.StatusAccessDenied; // tuhaf adlı klasörün altına taşınmaz
            RefuseOddTarget(dstOdd, newFileName);
            RefuseReservedTarget(newFileName);
            var srcParts = WindowsPath.Split(fileName);
            var source = srcParts.Length == 0 ? null : WindowsNameMap.Find(_view.GetDirectory(srcParent.Id), srcParts[^1], out _);
            RefuseCaseTwinTarget(dstParent, dstName, source, newFileName);
            // Salt okunur klasörün yerine geçilmez (1.9.9; WinFsp'nin kendi denetimi GetSecurityByName'in niteliğine bakar, klasörde o
            // artık verilmiyor). Hedef taşınanın kendisiyse (yalnız harf büyüklüğü) serbest
            if (replaceIfExists && _vol.FindCollision(dstParent.Id, dstName) is { } target && target.FileId != source?.FileId
                && _view.GetInode(target.FileId) is { IsDirectory: true } t && (t.WindowsAttributes & WindowsStreams.ReadOnly) != 0)
                return ApfsFileSystem.StatusAccessDenied;
            WithRoom(() => _vol.Rename(srcParent.Id, srcName, dstParent.Id, dstName, replaceIfExists));
            _operations++;
            Touched();
            return ApfsFileSystem.StatusSuccess;
        }
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        int status = CommitIfDirty();
        lock (_gate) fileInfo = fileNode is Node n ? InfoOf(n) : default;
        return status;
    }

    public override int SetVolumeLabel(string volumeLabel, out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        return ApfsFileSystem.StatusNotSupported;
    }

    public override int ExceptionHandler(Exception ex)
    {
        if (ex is CommitFailedException || ReportFault(ex)) return ApfsFileSystem.StatusDeviceNotConnected;
        if (ex is ApfsException ae)
        {
            // Sıradan, uygulamanın kendi gösterdiği hatalar bildirim olmaz (ad çok uzun: Gezgin "dosya adı çok uzun" der)
            if (ae.Code is not ApfsErrorCode.NotFound and not ApfsErrorCode.AlreadyExists and not ApfsErrorCode.NameTooLong
                and not ApfsErrorCode.InvalidName and not ApfsErrorCode.TooLarge)
                Error?.Invoke(ae.Message);
            return ToNtStatus(ae.Code);
        }
        Error?.Invoke(CoreText.T("Fs.UnexpectedError", ex.Message));
        return ApfsFileSystem.StatusUnexpectedIoError;
    }

    internal static int ToNtStatus(ApfsErrorCode code) => code switch
    {
        ApfsErrorCode.AlreadyExists => StatusObjectNameCollision,
        ApfsErrorCode.DirectoryNotEmpty => StatusDirectoryNotEmpty,
        ApfsErrorCode.DiskFull => StatusDiskFull,
        ApfsErrorCode.InvalidArgument => StatusInvalidParameter,
        ApfsErrorCode.NameTooLong => StatusNameTooLong,
        ApfsErrorCode.InvalidName => StatusObjectNameInvalid,
        ApfsErrorCode.TooLarge => StatusFileTooLarge, // ek veri akışı kayda sığmıyor (1.9.4)
        // Bu sürümde değiştirilemeyen (klon, sıkıştırılmış) dosya: uygulamalar "erişim engellendi" gösterir
        ApfsErrorCode.Unsupported => ApfsFileSystem.StatusAccessDenied,
        _ => ApfsFileSystem.ToNtStatus(code),
    };

    /// <summary>Zamanlayıcıyı durdurur; oturumu KAPATMAZ (bkz. <see cref="ApfsWritableMount"/>).</summary>
    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _commitTimer.Dispose();
    }
}
