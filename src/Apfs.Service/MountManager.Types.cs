using System.Diagnostics;
using Apfs.Container;
using Apfs.Crypto;
using Apfs.Diagnostics;
using Apfs.IO;
using Apfs.Mount;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;
using Apfs.Write;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    /// <summary>
    /// Takılı bir disk. <see cref="Device"/> diskin tamamını salt okunur açar (bütün salt okunur kapsayıcılar ve kimlik denetimi
    /// bunu kullanır). Yazmaya açılan her APFS bölümünün kendi oturumu ve yazma tanıtıcısı vardır (<see cref="Writes"/>).
    /// </summary>
    private sealed class TrackedDisk(string key, IBlockDevice device)
    {
        public string Key { get; } = key;
        public IBlockDevice Device { get; } = device;
        /// <summary>Takıldığındaki APFS kimliği (<see cref="PartitionLocator.Fingerprint"/>); değişirse disk başka bir programca değiştirilmiştir.</summary>
        public string Fingerprint { get; set; } = "";
        /// <summary>Takıldığındaki boyut (aygıt bırakıldıktan sonra da başlık yazılabilsin).</summary>
        private readonly long _length = device.Length;
        public long Length => _length;
        /// <summary>Aygıtın anlamlı adı (<see cref="DiskName.Meaningful"/>; 1.9.6): izlenmeye başlarken BİR kez okunur (ara sıra
        /// okunamayan ad başlığı iki metin arasında gezdirmesin); yoksa null.</summary>
        public string? Model { get; init; }
        /// <summary>Takılı başka bir diskle aynı ad + boyut: ikisi de numaralı başlığa döner (<see cref="RefreshNameClashes"/>).</summary>
        public volatile bool NameClash;
        /// <summary>
        /// Disk başlığı ("KIOXIA EXCERIA PLUS G2 (931 GB)" ya da "Disk 2 (1,81 TB)"; tepsi, menü, bildirimler, yanıtlar). Kullanıldığı ANDA
        /// üretilir (1.8.2): o anki arayüz dili ve sayı biçimiyle — istek sürerken isteyeninki, kendiliğinden işte varsayılan
        /// (<see cref="ServiceLanguage"/>). Raporlara GİRMEZ.
        /// </summary>
        public string Description => DescribeDisk(Key, _length, NameClash ? null : Model);
        /// <summary>APFS bölüm sırası → salt okunur açılmış kapsayıcı (yazmaya açık bölümde yok; onu oturum tutar).</summary>
        public Dictionary<int, ApfsContainer> Containers { get; } = [];
        public List<TrackedVolume> Volumes { get; } = [];
        /// <summary>Takılırken bulunan APFS bölümü sayısı; HFS+ bölümlerinin sırası bundan sonra gelir (<see cref="HfsPart.Container"/>).</summary>
        public int ApfsCount { get; init; }
        /// <summary>Diskin HFS+ bölümleri (1.9.7; <see cref="_gate"/> altında değişir, yalnız tarama değiştirir).</summary>
        public List<HfsPart> Hfs { get; } = [];
        /// <summary>Sıradaki HFS+ bölümünün sırası: kalkan bölümün sırası yeniden kullanılmaz (tepsinin elindeki istek başka bölüme gitmesin).</summary>
        public int NextHfsContainer { get; set; }
        public DeviceNotifications.Registration? RemovalWatch { get; set; }
        /// <summary>Disk bırakılınca (çıkarma, içerik değişimi, hizmet durması) iptal edilir: süren kilit açma kayıtlar arasında durur.</summary>
        public CancellationTokenSource Released { get; } = new();
        /// <summary>
        /// Son kullanım anı (<see cref="Environment.TickCount64"/>; 1.9.5, sessiz kurulumun "5 dk boşta" koşulu): izlemeye alındığı an
        /// (yeni takılan disk de "kullanıldı" sayılır) ve bir bölümün sürücüleri yeniden bağlanmak üzere kaldırıldığı an (yazmaya
        /// açma, "Salt okunura dön"). Yeni sürücünün kendi geçmişi yok: damga olmasa az önce kopyalanıp salt okunura döndürülen disk
        /// hemen "boşta" sayılırdı.
        /// </summary>
        private long _lastActivity = Environment.TickCount64;
        public long LastActivity => Interlocked.Read(ref _lastActivity);
        public void NoteActivity() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);
        /// <summary>Yalnız geliştirme modu: son kullanımı <paramref name="ms"/> geriye alır (eski takılmış diski taklit eder).</summary>
        public void AgeActivity(long ms) => Interlocked.Add(ref _lastActivity, -ms);
        /// <summary>APFS bölüm sırası → yazma oturumu (o bölüm yazmaya açıksa).</summary>
        public Dictionary<int, ContainerWrite> Writes { get; } = [];
        /// <summary>APFS bölüm sırası → son "yazmaya izin ver" denemesinin ret nedeni.</summary>
        public Dictionary<int, string> WriteBlockReasons { get; } = [];
        /// <summary>Şu anda yazma durumu değişen bölümler (aynı bölüme ikinci istek reddedilir).</summary>
        public HashSet<int> Switching { get; } = [];
        /// <summary>
        /// Disk kimliğini değiştiren tek iş (oturumun Close'u blok 0'ı yazar) ile kimlik denetimi bu kilitle sıralanır: bir bölüm
        /// kapanırken araya giren tarama kimliği "değişmiş" görüp ÖBÜR bölümün oturumunu terk etmesin. Kimlik kilit içinde tazelenir.
        /// </summary>
        public object IdentityLock { get; } = new();
        /// <summary>
        /// Yazma oturumlu diskte kimlik bir kez okunamadı (1.9.1; <see cref="IdentityLock"/> altında): oturumlar bekletildi, sonraki
        /// denetim karar verir (doğrulanırsa bekletme kalkar; yine hata ya da farklı kimlik → kaydedilmeden bırakılır).
        /// </summary>
        public bool IdentityUnreadOnce { get; set; }
        /// <summary>Bu diskin son uyku bildiriminin güç dönemi ve sonucu (<see cref="_gate"/> altında; dönem başına tek bildirim).</summary>
        public long SleepNoticeEpoch { get; set; } = -1;
        public int SleepNoticeOutcome { get; set; }
        /// <summary>
        /// Kilidi açılmış şifreli birimlerin anahtarları (birim UUID'si → VEK kopyası; <see cref="_gate"/> altında). Bölüm yeniden
        /// bağlanırken (yazmaya açma/kapama, ret) parola yeniden sorulmaz; disk bırakılınca sıfırlanır. Günlüğe yazılmaz.
        /// </summary>
        public Dictionary<Guid, VolumeKey> Keys { get; } = [];
        /// <summary>Raporlama: aygıt düzeyi bilgiler (takılırken bir kez).</summary>
        public DiskFacts? Facts { get; set; }
        /// <summary>Raporlama: APFS bölüm sırası → kapsayıcının yapı bilgileri (bağlanırken; <see cref="_gate"/> altında).</summary>
        public Dictionary<int, ContainerFacts> ContainerFacts { get; } = [];
    }

    /// <summary>
    /// Takılı diskteki bir HFS+ bölümü (1.9.7). Kimliği diskinkinden (<see cref="TrackedDisk.Fingerprint"/>) BİLEREK ayrıdır: bu bölümdeki
    /// okuma hatası ya da değişiklik APFS bölümünün yazma oturumunu düşürmesin.
    /// </summary>
    private sealed class HfsPart(HfsPartition partition, int container)
    {
        public HfsPartition Partition { get; } = partition;
        /// <summary>Protokoldeki bölüm sırası: APFS bölümlerinden sonra.</summary>
        public int Container { get; } = container;
        /// <summary>Son açma denemesindeki kimlik (<see cref="PartitionLocator.HfsFingerprint"/>); null: başı okunamadı ya da içeriği değişti,
        /// okunabilince yeniden denenir. Yalnız tarama okur ve yazar.</summary>
        public string? Fingerprint { get; set; }
        /// <summary>Bu bölümün sorunu kullanıcıya bir kez bildirildi; sonrakiler yalnız günlüğe.</summary>
        public bool Notified { get; set; }
        /// <summary>Art arda okunamama sayısı ve sıradaki denemenin anı (<see cref="Environment.TickCount64"/>): okunamayan bölüm her taramada bir
        /// okuma süresi (30 sn) harcatmasın. "Yeniden tara" sıfırlar.</summary>
        public int Failures;
        public long NextTry;
        /// <summary>Bölüm tabloda bir kez görünmedi; ikinci taramada da yoksa silinmiştir (geçici okuma hatası "değişti" sayılmasın).</summary>
        public bool MissingOnce;
    }

    /// <summary>Bir APFS bölümünün yazma oturumu ve onu kapatınca bırakılacak yazılabilir aygıtlar.</summary>
    private sealed class ContainerWrite(WriteSession session, IReadOnlyList<IDisposable> resources)
    {
        public WriteSession Session { get; } = session;
        /// <summary>Oturumun başlangıcı (raporda süre aralığı).</summary>
        public Stopwatch Age { get; } = Stopwatch.StartNew();
        public IReadOnlyList<IDisposable> Resources { get; } = resources;
        /// <summary>Yazma tanıtıcısının güvenli kaldırma kaydı (her açık tanıtıcı izlenir; hepsi aynı ReleaseDisk'e gider).</summary>
        public DeviceNotifications.Registration? RemovalWatch { get; set; }
        /// <summary>
        /// Oturumun bir commit'i ya da (1.8.1) değiştiren bir işlemi yarıda kaldı (<see cref="WriteSession.IsFaulted"/>; sürücünün
        /// <c>Faulted</c> olayı, oturum başına bir kez): hatanın iletisi. Doluysa oturum kaydedilmeden bırakılmalı (<see cref="HandleFault"/>).
        /// </summary>
        public volatile string? FaultMessage;
        /// <summary>Uyku kapısı (1.9.1): uykudan önce dondurulur, oturumdan aygıta tek bayt gitmez.</summary>
        public PowerGateDevice? Gate { get; init; }
        /// <summary>
        /// Uyku işareti (1.9.1; <see cref="_gate"/> altında): <see cref="SleepNone"/>, uykudan önce <see cref="SleepNotSaved"/>
        /// (kayıt tutmadı / sürüyor) ya da <see cref="SleepSaved"/>. Oturum bırakılana dek kalır: işaretli oturum yalnız kaydedilmeden
        /// bırakılır (uyanışta, çıkarmada, "Salt okunura dön"de) ve karar bildirimi tek.
        /// </summary>
        public int Sleep;
        /// <summary>Disk kimliği bir kez okunamadığı için bekletildi (1.9.1; <see cref="TrackedDisk.IdentityLock"/> altında).</summary>
        public volatile bool IdentityHold;
    }

    private const int SleepNone = 0, SleepNotSaved = 1, SleepSaved = 2;

    private sealed class TrackedVolume(ApfsContainer? container, int containerIndex, int index, ulong oid, string name)
    {
        /// <summary>Birimin APFS kapsayıcısı; HFS+ biriminde null (<see cref="Format"/>).</summary>
        public ApfsContainer? Container { get; } = container;
        /// <summary>APFS dışındaki biçim (<see cref="VolumeStatus.HfsPlus"/>); APFS'te null.</summary>
        public string? Format { get; init; }
        public int ContainerIndex { get; } = containerIndex;
        public int Index { get; } = index;
        public ulong Oid { get; } = oid;
        public string Name { get; set; } = name;
        public string State { get; set; } = VolumeStatus.Failed;
        public string? Hint { get; set; }
        public string? Message { get; set; }
        /// <summary>Kilitli birimin UUID'si (parola olmadan, kilit bilgisiyle öğrenilir; tepsi kayıtlı parolayı buna bağlar).</summary>
        public Guid? Uuid { get; set; }
        /// <summary>Raporlama: hata durumunun kodu (<see cref="ApfsErrorCode"/> adı; ileti değil).</summary>
        public string? FailureCode { get; set; }
        /// <summary>Raporlama: hatanın kaynak anahtarı (<see cref="ApfsException.DetailKey"/>; 1.9.2), yoksa null.</summary>
        public string? FailureDetail { get; set; }
        public ApfsMount? Mount { get; set; }
        public ApfsWritableMount? WritableMount { get; set; }
    }
}
