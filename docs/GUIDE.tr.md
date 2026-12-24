# Hashido

**Windows'ta APFS diskleri okuyun ve yazın** · eski adıyla *APFS for Windows*

<p align="left"><b>Ayrıntılı kılavuz</b> · <a href="../README.tr.md">README</a> · <a href="https://hashido.zorba.dev/tr/guide/">Web sitesindeki kılavuz</a> · <a href="../worker/PRIVACY.md#türkçe">Gizlilik açıklaması</a> · <a href="https://github.com/ErsinZorba/Hashido/releases/latest">İndir</a></p>

[English](GUIDE.md) | **Türkçe**

Mac'te biçimlendirilmiş **APFS** ve **HFS+** diskleri Windows 10 ve 11'de normal bir sürücü gibi açmanızı sağlayan açık kaynaklı, hafif bir araç.
Diski takarsınız, birkaç saniye içinde Dosya Gezgini'nde sürücü harfi olarak belirir; dosyaları açar, kopyalarsınız.

> **Önce salt okunur.** Diskler her zaman salt okunur bağlanır; program kendiliğinden diske hiçbir şey yazmaz. Bir diske yazmak
> isterseniz o diskin **Yazmaya izin ver** düğmesiyle ayrıca izin verirsiniz (deneysel; bkz. "Yazma"). Verilerinizin
> güvenliği her şeyden önce gelir.

<p align="center"><img src="images/tr/main.png" width="440" alt="Üç Mac diskiyle Hashido ana penceresi: Fotoğraflar (salt okunur), Arşiv (şifreli, kilitli) ve Projeler (yazılabilir)"></p>

## Neler destekleniyor
| | |
|---|---|
| Takınca kendiliğinden bağlanma | Arka planda çalışan hizmet APFS ve HFS+ disklerini bulur ve bağlar |
| Sade arayüz | Ana pencere ve tepside küçük bir panel: diskler, "Aç", "Kilidi aç", "Güvenle çıkar" |
| Birden çok birim | Her kullanıcı birimi ayrı sürücü harfi alır; macOS'un iç birimleri (Önyükleme, Kurtarma…) gizlenir |
| HFS+ diskler (salt okunur) | Mac'in önceki biçimi Mac OS Genişletilmiş: günlüklü ya da günlüksüz, harf duyarlı ya da duyarsız (1.9.7) |
| Time Machine ve anlık görüntüler (salt okunur) | Her yedek, sürücüdeki "Time Machine" klasöründe kendi tarihiyle (1.9.8) |
| Mac disk görüntüleri (salt okunur) | `.dmg`, `.sparseimage` ve `.sparsebundle` dosyaları, parolalıları da, sürücü olarak açılır (1.9.8) |
| Şifreli birimler (deneysel) | Tepsi simgesi parolayı sorar (ipucuyla); parola yalnız "Bu bilgisayarda hatırla" seçilirse kaydedilir |
| Sıkıştırılmış dosyalar | zlib, LZVN, LZFSE, LZBITMAP (macOS'un şeffaf sıkıştırması) |
| Türkçe ve Unicode adlar | ç, ğ, ı, İ, ö, ş, ü; Mac'in NFD biçimi; Windows'ta yasak karakterler (`: ? *` …) |
| Büyük dosyalar | 4 GB üstü, çok parçalı ve seyrek dosyalar |
| Bozuk diskler | Program çökmez; ne olduğunu anlaşılır bir dille bildirir; sağlam birimler açılmaya devam eder |
| Dosya kurtarma | Bozuk diskten hâlâ okunabilen dosyaları başka bir diske kopyalar, rapor verir (1.9.8) |
| 10 arayüz dili | Türkçe, English, Deutsch, Français, Español, Português (Brasil), Italiano, 日本語, 简体中文, 한국어 |

## Kurulum
`Hashido-Setup-1.9.9.exe` dosyasını çalıştırın ve sihirbazı izleyin (İleri › Kur › Son). Windows 10/11 (64 bit) yeter;
başka bir şey kurmanız gerekmez: .NET programla birlikte gelir, [WinFsp](https://winfsp.dev) sürücüsü yoksa sihirbaz onu da kurar.
Kurulumdan sonra Başlat menüsünde **Hashido** bulunur ve tepsi simgesi her oturumda kendiliğinden açılır.
Kurulum, `.dmg` ve `.sparseimage` dosyalarının "Birlikte aç" listesine de Hashido'yu ekler; bu dosyaları bugün açan program değişmez.

- **İşlemci:** x64 (Intel/AMD). ARM tabanlı Windows 11'de (ARM64) program Windows'un yerleşik x64 öykünmesiyle çalışır;
  ayrı bir ARM64 paketi yoktur.
- **Program klasörü:** yeni kurulumlar `C:\Program Files\Hashido` klasörüne yapılır. 1.3.0 ya da daha eski bir sürümden
  (o zamanki adıyla APFS for Windows) yükseltirseniz program eski klasöründe, `C:\Program Files\APFS for Windows`'ta kalır.

Kaldırmak için: **Ayarlar › Uygulamalar › Yüklü uygulamalar › Hashido › Kaldır**. Kaldırma disklerinize hiçbir şey yazmaz;
günlük (`C:\ProgramData\Hashido\log.txt`) incelemeniz için bırakılır, WinFsp kaldırılmaz. Gönderilmemiş
raporlar ile gönderilenlerin listesi (`C:\ProgramData\Hashido\reports`, `%LOCALAPPDATA%\Hashido\reports`; 1.9.1'e dek bu klasörlerin
adı `APFS for Windows`'tu, iki ad da temizlenir) ve otomatik raporlar
sorusuna verdiğiniz cevap silinir, yeniden kurulumda yeniden sorulur; "Bu bilgisayarda hatırla" ile kaydedilen parolalar
kaldıran hesap için silinir; indirilmiş güncellemeler (`C:\ProgramData\Hashido\updates`,
`%LOCALAPPDATA%\Hashido\updates`) de silinir; dil, görünüm, bildirim ve güncelleme ayarlarınız kalır.

## Kullanım
- **Ana pencere** (Başlat menüsü veya tepsi menüsünden "Ana pencereyi aç"): takılı her Mac diski adıyla ve yanında **Güvenle
  çıkar** ile listelenir; altında her birim için bir satır: sürücü harfi, boş alanı gösteren ince çubuk ("465 GB içinde 153 GB boş";
  %10'dan az boşsa kırmızı) ve tek düğme: **Aç** (Gezgin'de açar), şifreliyse **Kilidi aç**, açılamadıysa **Ayrıntı**. "Disk görüntüsü aç…",
  "Yeniden tara" ve "Ayarlar" üstteki simge düğmeleridir. Pencereyi kapatmak programı kapatmaz; diskler bağlı kalır ve program tepside çalışmaya
  devam eder. HFS+ (Mac OS Genişletilmiş) biçimli bir Mac diski de aynı şekilde açılır (1.9.7); satırında "Salt okunur · HFS+"
  yazar ve **Yazmaya izin ver** düğmesi yoktur. Arka plandaki hizmet çalışmıyorsa pencere bunu söyler ve hizmet devre dışı değilse **Hizmeti başlat** düğmesini gösterir (Windows
  izin ister).
- **Tepsi paneli**: saatin yanındaki Hashido simgesine (kırmızı mühür) sol tıklayın; aynı işlemler küçük bir panelde. Sağ tık
  menüsünde "Ana pencereyi aç", disk başına "güvenle çıkar", "Yeniden tara", "Disk görüntüsü aç…", "Dosyaları kurtar…",
  "Günlüğü aç" ve "Çıkış" bulunur.
- **Görünüm:** iki tasarım, Windows 11 (Windows'un kendi görünümü ve vurgu rengi; varsayılan) ve Hashido (kâğıt ve mürekkep);
  ikisi de açık ya da koyu. Ayarlar (çark simgesi) › Görünüm'den seçilir; tasarım değişince program yeniden açılır, açık/koyu hemen değişir.
  Tema "Windows'a uy" iken (varsayılan) program Windows'un uygulama modunu izler (Ayarlar › Kişiselleştirme › Renkler) ve modu
  değiştirdiğinizde hemen ona geçer.
- **Şifreli birimler:** **Kilidi aç**, diski Mac'te şifrelerken belirlediğiniz parolayı ipucuyla birlikte sorar. Parola yalnız bilgisayardaki hizmete
  gönderilir ve yalnız **Bu bilgisayarda hatırla** işaretlenirse kaydedilir: o zaman bu bilgisayarda Windows hesabınıza ait
  Windows Kimlik Bilgileri Yöneticisi'nde durur ve disk takılınca birim kendiliğinden açılır — Windows Hello kuruluysa önce Windows
  Hello onayıyla; Windows Hello yoksa hesabınızla oturum açan herkes açabilir ve birim kendiliğinden yalnız oturumunuz o an
  ekranda kullanılıyorsa açılır. Kayıtlı parola artık tutmazsa (ör. Mac'te değiştiyse) silinmez ve disk takılı kaldıkça yeniden
  denenmez; parola sorulur, yenisiyle **Bu bilgisayarda hatırla** işaretlenirse kaydın yerini alır. Kayıtlı parola yazma
  iznini hiçbir zaman açmaz. **Ayarlar › Hatırlanan parolalar › Unut** kaydı siler.
  Kaydedilmeyen parola yeniden başlatmadan sonra yeniden sorulur.
  Mac'in kendi güvenlik çipiyle şifrelenmiş birim (T2'li ya da Apple çipli Mac'in iç diski) açılamaz, çünkü anahtarı diskte değil:
  parola sorulmaz, satırı nedenini söyler (1.9.4).
- **Güncellemeler:** program açılınca, penceresi açılınca ve birkaç saatte bir yeni sürüm olup olmadığına bakar. Yeni sürüm
  varsa ana pencerenin üstünde **Güncellemeyi yükle** düğmesi belirir; yoksa dil düğmesinin yanında "Hashido güncel" yazar
  (1.9.5). Güncellemeler arka planda, izin penceresi olmadan kendiliğinden kurulur: Hashido hizmeti yeni kurulum dosyasını
  indirir, yalnız geliştiricinin imzasını taşıyorsa kurar ve işinizi asla kesmez (yazmaya açık disk, Mac diskinde açık dosya,
  açık disk görüntüsü, süren kurtarma, çalışan `apfs extract` ya da `apfs mount` veya kullanılan bir Hashido penceresi varken
  kurmaz). **Güncellemeyi yükle** hemen kurar: önce güncelleme indirilir, sonra diskler güvenle çıkarılır; kurulmazsa diskler
  yeniden bağlanır. Dosya kurtarılırken, `apfs extract` ya da `apfs mount` çalışırken veya başka bir kullanıcının açtığı disk
  görüntüsü varken düğme de kurmaz, nedenini söyler (1.9.9). Kurulum bitince harici diski yeniden takın (Windows çıkarılan
  diski kendiliğinden geri getirmez). Hizmet kuramazsa (ör. GitHub'a ulaşamıyorsa) güncellemeyi
  program kendisi indirir ve eski sürümlerdeki gibi Windows bir kez izninizi ister. Ayarlar › Güncellemeler'den kendiliğinden
  kurulum kapatılır (o zaman yalnız haber verilir; bütün bilgisayarı ilgilendirdiği için bunu yalnız yönetici değiştirebilir).
- **Bildirimler:** Ayarlar › Bildirimler (seçenekler tıklayınca görünür) saatin yanında hangi iletilerin çıkacağını belirler:
  **Tüm bildirimler** (varsayılan); **Yalnız önemli bildirimler** (uyarılar ve sizin başlattığınız işlerin sonucu, ör. **Güvenle
  çıkar**'dan sonra "Kabloyu şimdi çekebilirsiniz"; disk takılınca gelen "E: sürücüsü olarak bağlandı" değil) ya da **Bildirimleri
  tamamen kapat** (uyarılar ve sizin başlattığınız işlerin sonucu da çıkmaz; yalnız Windows kurulum için izin isteyecekse ondan hemen önceki
  haber kalır). Olanlar
  her durumda günlüğe yazılır. Pencereler (parola, onay ve hata pencereleri)
  bildirim değildir, her zaman açılır.
- **Bir sorun çıkınca:** otomatik raporlara izin vermediyseniz bir pencere o sorunu bildirmek isteyip istemediğinizi sorabilir; ör.
  bir disk açılamadığında, son değişiklikler kaydedilemediğinde ya da Hashido çöktüğünde (1.9.9). **Raporu göster** gönderilecek olanı
  aynen gösterir; rapor yalnız **Sorunu bildir** derseniz gönderilir. Aynı sıralarda çıkan sorunlar tek pencerede sorulur. Aynı sorun sürüm başına bir kez sorulur, kendiliğinden açılan
  pencere günde en çok bir kez gelir (çökme ve kaydedilemeyen değişiklik hariç). Soru Ayarlar › Otomatik raporlar'dan kapatılır. Saatin
  yanındaki Hashido programı çökerse kendini yeniden açar (10 dakikada en çok bir kez); diskleriniz bağlı kalır, açık disk görüntüsü ise
  kapanır, yeniden açmanız gerekir.

<p align="center"><img src="images/tr/designs.png" width="720" alt="Ana pencere Windows 11 tasarımında (üstte) ve Hashido tasarımında (altta), açık ve koyu"></p>
<p align="center"><img src="images/tr/password.png" width="400" alt="Şifreli Arşiv birimi için ipuçlu parola penceresi"></p>

## Time Machine ve anlık görüntüler
APFS biçimli bir Time Machine diski takınca sürücüsünde `Time Machine` adlı bir klasör olur; içinde her yedek için, tarihini ve saatini taşıyan
bir klasör vardır (ör. `2026-12-21 10.30`; 1.9.8). Bir tarihi açın, Mac'in o günkü hâlini görün ve gereken dosyaları kopyalayın. Birimin satırında kaç
yedek olduğu yazar ("Salt okunur · 24 yedek"); sayıya tıklayınca klasör açılır.

- Şifreli yedek diskinde önce, öbür şifreli birimlerdeki gibi, parola girilir (**Kilidi aç**).
- Başka birimlerde de anlık görüntü olabilir; ör. macOS'un Mac'in kendi başlangıç diskinde tuttukları. Orada klasör (`Time Machine` ya da hiçbiri Time
  Machine'e ait değilse `Snapshots`) sürücüde listelenmez; böylece sürücünün tamamını kopyalarken aynı dosyalar defalarca kopyalanmaz. Satırdaki sayı klasörü açar.
- Yedek sürücüsünün tamamını kopyalamak her tarihi baştan sona kopyalar ve diskte kaplanan yerin katlarını isteyebilir. Bunun yerine gereken
  klasörleri kopyalayın.
- HFS+ biçimli eski Time Machine diskleri yedeklerini `Backups.backupdb` altında sıradan klasörler olarak tutar; onlar eskisi gibi açılır.

## Disk görüntüleri (.dmg, .sparseimage, .sparsebundle)
Hashido, Mac'in disk görüntüsü dosyalarını salt okunur sürücü olarak açar (1.9.8). Açmanın birkaç yolu var:
- ana pencerenin üstündeki **Disk görüntüsü aç…** simgesi: `.dmg` ve `.sparseimage` için "Görüntü dosyası", `.sparsebundle` için "Paket klasörü"
  (paket Windows'ta sıradan bir klasördür),
- dosyayı ya da paket klasörünü ana pencereye sürüklemek,
- tepsi menüsünde **Disk görüntüsü aç…**,
- `.dmg` ve `.sparseimage` dosyaları için Gezgin'de **Birlikte aç › Hashido**.

Görüntü, birimleriyle disklerin altında görünür ve bir sürücü harfi alır (boşsa M:); **Çıkar** onu kapatır. Görüntü parolayla korunuyorsa
Hashido parolasını sorar; bu parola hiçbir zaman kaydedilmez. Görüntü dosyasının kendisi hiç değişmez.

- Görüntü arka plandaki hizmette değil, sizin Windows hesabınızda açılır; sürücüsüne yalnız siz, yöneticiler ve Windows'un kendisi erişebilir. Hashido'dan
  çıkınca kapanır.
- Görüntü internetten indirildiyse içinden kopyaladığınız dosyalar da aynı işareti taşır; Windows onları çalıştırmadan önce uyarır.
- Görüntü bir ağ sürücüsünde durabilir; ör. orada `.sparsebundle` olarak tutulan bir Time Machine yedeği. Açıkken Mac onu değiştirirse sürücüsü kapanır,
  değişiklikler bitince yeni içeriğiyle yeniden açılır.
- Görüntü bir Mac diskindeyse o diskte **Güvenle çıkar** önce görüntüyü kapatır.

## Bozuk diskten dosya kurtarma
Bir Mac diski açılmıyorsa ya da bazı dosyaları okunamıyorsa **Dosyaları kurtar…** hâlâ okunabilenleri başka bir diske kopyalar (1.9.8). Hashido bozuk
diske hiçbir şey yazmaz. Düğme, hasarlı olduğu için açılamayan birimin **Ayrıntı**'sında, birimleri bulunamayan diskin altında, **Ayarlar › Bozuk disk**'te ve tepsi
menüsünde bulunur.

1. Bozuk diski ve **başka** bir diskteki bir klasörü seçin, sonra **Başlat**'a tıklayın. Hashido bozuk diskin kendisindeki bir klasörü kabul etmez:
   oraya yazmak, geri almak istediğiniz dosyaların üzerine yazardı.
2. Diskin bazı kayıtları okunamadıysa Hashido **diskin tamamını taramayı** önerir ve yaklaşık ne kadar süreceğini söyler. Tarama daha çok dosya
   bulabilir.
3. Dosyalar, adı `Hashido kurtarma` ve tarih olan yeni bir klasöre kopyalanır. Bitince sayıları görür, klasörü ve raporu (`Hashido kurtarma
   raporu.txt`) açabilirsiniz.

Rapor dosyaları ayrı ayrı sayar:
- **Tamamı okunan:** dosyanın her yeri, diskin en yeni kayıtlarından okundu.
- **Eksik:** bazı yerleri okunamadı; oralar sıfırla dolduruldu ve dosyanın adına "(eksik)" eklendi.
- **Eski kayıtlardan:** dosyanın en yeni kaydı kaybolmuş, daha eski bir kaydı kullanıldı. Bu dosyalar "Eski kayıtlar" klasöründedir; güncel olmayabilir
  ya da başka dosyaların parçalarını içerebilir.
- Hiç okunamayan dosyalar kopyalanmaz; raporda yazar.
- Mac'te bir dosyanın yalnız Mac'e özgü ikinci bir parçası (resource fork) da olabilir. İçeriği yalnız bu parçada olan dosyalarda (eski yazı tipleri gibi)
  parça, dosyanın yanına adı "._" ile başlayan ayrı bir dosya olarak kaydedilir. Mac'te kullanmak için iki dosyayı birlikte exFAT ya da FAT32 biçimli bir
  diske (ör. USB belleğe) kopyalayıp Mac'e oradan alın; NTFS diskte Mac ikisini birleştirmez. Öbür dosyaların bu ek verisi kopyalanmaz; rapor adlarını yazar.

"Tamamı okunan" içeriğin doğru olduğu anlamına gelmez: Mac diskleri dosya içeriğini doğrulayan bir işaret tutmaz. Önemli dosyalarınızı açıp bakın.

- Kurtarma silinmiş dosyaları **geri getirmez** ve diskin bugünkü hâlini kopyalar, Time Machine'deki eski tarihleri değil.
- Disk tıkırdıyor ya da sık sık kopuyorsa durun: her okuma diski daha çok yıpratabilir. Diski bir veri kurtarma uzmanına götürün.
- Şifreli birimin kilidi açık değilse parolası burada da gerekir.
- Dosyalar kurtarılırken okunabilen birimler geçici sürücü harfleri alır, bilgisayar kendiliğinden uyumaz ve güncellemeler bekler. Pencereyi
  kapatıp işi arka planda sürdürebilirsiniz; bitince bildirim gelir.

## Dil
Program Windows'un görüntü dilinde açılır (Türkçe, İngilizce, Almanca, Fransızca, İspanyolca, Brezilya Portekizcesi, İtalyanca,
Japonca, Basitleştirilmiş Çince, Korece; listede olmayan dillerde İngilizce). Dili değiştirmek için ana pencerenin altındaki dil
düğmesine tıklayın (geçerli dilin adı yazar) ve listeden seçin; program o dilde yeniden açılır. "Windows dili" yeniden Windows'un
diline bağlar. Günlük ayrıntıları ve komut satırı yalnızca Türkçe ve İngilizcedir (öbür dillerde İngilizce).

Türkçe ve İngilizce dışındaki çeviriler anadili konuşan biri tarafından gözden geçirilmedi. Yanlış ya da anlaşılmaz bir çeviri
görürseniz lütfen [Issues](https://github.com/ErsinZorba/Hashido/issues) üzerinden bildirin (dil, ekrandaki metin ve
doğrusu).

## Yazma (deneysel)
Diskin **Yazmaya izin ver** düğmesine tıklayın ve uyarıyı onaylayın. Program diski önce baştan sona denetler; her şey yolundaysa
sürücü **yazılabilir** olarak yeniden bağlanır (birimin altında "yazılabilir (deneysel)"). Artık Gezgin'de dosya kopyalayabilir,
klasör açabilir, adlandırabilir, silebilir ve dosyaları düzenleyip kaydedebilirsiniz. **Salt okunura dön** değişiklikleri kaydedip
diski yeniden salt okunur bağlar.

<p align="center"><img src="images/tr/write.png" width="440" alt="Bu diske yazmaya izin verilsin mi? onayı ve deneysel özellik uyarıları"></p>

- **Önce yedek alın.** Yazma özelliği yenidir; önemli dosyalarınızın bir kopyası olsun.
- **Diski çıkarmadan veya Mac'e takmadan önce mutlaka "Güvenle çıkar"ı kullanın.** Değişiklikler birkaç saniyede bir kaydedilir;
  Güvenle çıkar son değişiklikleri de kaydeder ve diski "düzgün kapatıldı" olarak işaretler.
- Yazma yarıda kesilirse (kablo çekilmesi, elektrik kesintisi) disk bir önceki kaydedilmiş hâliyle açılır; Mac diskiniz bozulmaz.
  Son birkaç saniyenin değişiklikleri kaybolabilir. (Bazı USB kutuları "diske boşalt" komutuna uymaz; o durumda kaybolan süre
  biraz uzayabilir, disk yine bir önceki sağlam hâliyle açılır.)
- Hangi diskler yazmaya açılır (HFS+ diskler şimdilik yalnız okunabilir): APFS bölümleri, **şifresiz** ya da Mac'te **parolayla şifrelenmiş** (Disk İzlencesi'nde
  "APFS (Şifreli)"; 1.2.0). Şifreli birimde önce **Kilidi aç**, sonra **Yazmaya izin ver**: dosyalar diske yine şifreli yazılır.
  Parola yazmaya açarken yeniden sorulmaz, "Salt okunura dön"de de sorulmaz (anahtar yalnızca bellekte tutulur; disk çıkarılınca
  ya da hizmet durunca silinir, hiçbir yere kaydedilmez; hizmet bir güncellemeyi kurarken anahtar yeni sürüme bellekte devredilir,
  diske yazılmaz, böylece kilidi açık birim açık kalır).
- Birden çok APFS bölümü olan bir diskte (ör. Mac'te bölümlenmiş bir bellek) her bölümün birimleri bir arada durur; bölümün kendi
  **Yazmaya izin ver** düğmesi birimlerinin altındadır ve düğmenin üstünde birim adları soluk yazılır. Bir bölümü yazmaya açmak
  öbürlerine dokunmaz.
- Birden çok birimli bir bölüm (ör. yan yana şifresiz ve şifreli birim; 1.7.0) bütün olarak yazmaya açılır: açık olan her birim
  yazılır. İçindeki kilitli şifreli birim kilitli ve dokunulmadan kalır; ona da yazmak için önce **Kilidi aç**, sonra **Yazmaya izin
  ver**. Yazma açıkken kilitli birimin kilidi açılamaz: önce **Salt okunura dön**.
- Şunlar salt okunur kalır ve nedeni birimin altında yazar: macOS'un şifreleme işlemi bitmemiş ya da şifrelemesi sonradan değiştirilmiş
  birimler, donanımla (T2/Apple Silicon) veya dosya başına anahtarla şifrelenmiş birimler, anlık görüntüsü olan (ör. Time Machine;
  okunabilirler) diskler, macOS sistem/yedek birimleri, Fusion Drive, kotası olan birimler (birden çok birimli bölümde ayrılmış boyutu olanlar da)
  ve iç yapısında tutarsızlık görülen diskler. Böyle bir birim bulunduğu bölümün tamamını salt okunur bırakır.
- Mac'te "Çoğalt" ile oluşturulmuş (klon) dosyalar ve macOS'un sıkıştırarak sakladığı dosyalar (çoğunlukla uygulama ve sistem
  dosyaları) 1.9.4'ten beri düzenlenebilir: ilk değişiklikte klon kendi kopyasını alır (öbür kopya olduğu gibi kalır), sıkıştırılmış
  dosya o andan sonra sıkıştırmasız saklanır. LZBITMAP ile ya da desteklenmeyen bir yöntemle sıkıştırılmış, açılmış hâli
  4 GiB'tan büyük ya da içeriği yalnız bulutta olan dosya salt okunur kalır: üzerine kaydedilmek istendiğinde Windows "erişim engellendi" der
  (kopyasını düzenleyin).
- Gezgin'de silinen dosyalar Windows'un Geri Dönüşüm Kutusu'na gider (1.9.4); kutu onları diskte gizli bir klasörde tutar. Bunu
  **Ayarlar › Yazılabilir diskler**'den kapatabilirsiniz; o zaman silme kalıcıdır ve Windows "kalıcı olarak silinsin mi?" diye
  sorar (USB bellekteki gibi). Kutunun boyutundan büyük dosya, her sürücüde olduğu gibi kalıcı olarak silinir.
- Windows'tan oluşturulan dosyalar Mac'te "bilinmeyen" sahipli (her kullanıcı açabilir), dosyalar 0644, klasörler 0755 izinlidir.
  Küçük ek veri akışları (3 804 bayta kadar; ör. "internetten indirildi" işareti `Zone.Identifier`) ile salt okunur ve sistem
  nitelikleri genişletilmiş öznitelik olarak saklanır (1.9.4); Mac'te sıradan genişletilmiş özniteliktirler. Windows erişim
  listeleri (ACL), arşiv niteliği ve daha büyük akışlar saklanmaz. Adı macOS'a ayrılmış olan (`com.apple.…`; Mac'in ağ üzerinden
  PC'ye kopyaladığı dosyalarda bulunur) ya da Mac diskinde akış adı olamayan akışlar da saklanmaz. Dosya yine kopyalanır, o akış olmadan.
  Salt okunur sürücüde Mac uygulamalarının genişletilmiş öznitelikleri (`com.dropbox.attrs` gibi) akış olarak gösterilmez.

## Diski çıkarma
Ana pencerede diskin adının yanındaki **Güvenle çıkar**'a tıklayın (tepsi panelinde: çıkarma simgesi). Birimler ayrılır, Windows diski çıkarır ve
"Kabloyu şimdi çekebilirsiniz" bildirimi gelir. O anda diskten bir dosya okunuyor, yazılıyor veya kopyalanıyorsa program önce sorar:
"Kopyalama sürüyor gibi görünüyor" → **Vazgeç** (kopyalama sürer) veya **Yine de çıkar** (kopyalama yarıda kalır). Yalnız salt okunur
açık bırakılmış (ör. bir belge penceresinde ya da duraklatılmış bir oynatıcıda) ve yaklaşık 10 saniyedir okunmayan dosya çıkarmayı
durdurmaz. Windows diski, başka bir program hâlâ açık tuttuğu için (ör. aynı diskin başka bir bölümündeki dosya) çıkarmayı reddederse
program kısa bir süre yeniden dener, sonra bunu söyler ve birimleri yeniden bağlar.
Gezgin'de sürücünün sağ tık menüsünde "Çıkar" görünmez (WinFsp sürücüleri Windows'a sanal sürücü olarak görünür). Salt okunur
bir diski doğrudan çekmek diske zarar vermez; yalnızca o anda süren bir kopyalama yarıda kalır. Yazılabilir bir diski de doğrudan
çekmek diski bozmaz (bir önceki kayıtlı hâliyle açılır), ama son değişiklikler kaybolabilir: önce Güvenle çıkar.

Disk takılıyken başka bir programla (Rufus, Disk Yönetimi…) biçimlendirilirse sürücüsü en geç 15 saniye içinde kaldırılır.
Disk yazmaya açıksa kaydedilmemiş son değişiklikler, yeni içeriği bozmamak için diske yazılmaz.

## Nasıl çalışır
- **WinFsp** üzerinde çalışan kullanıcı modu bir dosya sistemi. Çekirdek sürücüsü yazılmadı; bir hata olsa bile sistem çökmez.
- APFS okuyucusu, Apple'ın *Apple File System Reference* belgesi temel alınarak C# ile sıfırdan yazıldı; HFS+ okuyucusu da aynı
  şekilde, Apple'ın TN1150 teknik notu (*HFS Plus Volume Format*) temel alınarak.
- Salt okunur bağlamada disk işletim sistemi seviyesinde **yalnızca okuma izniyle** açılır; ayrıca birim Windows'a salt okunur
  olarak bildirilir ve değiştiren her işlem reddedilir. Diske yazabilen kod yalnızca yazma kapısının (tam denetim) verdiği izinle
  çalışabilir.
- Yazma, APFS'in kendi güvenlik düzenine uyar: hiçbir kayıtlı yapı yerinde değiştirilmez; değişiklikler yeni bloklara yazılır ve en
  sonda tek bir "kontrol noktası" işareti ilerletilir (iki ayrı "diske boşalt" adımıyla). Yazma yarıda kesilirse disk bir önceki
  kontrol noktasıyla açılır.
- Diskteki her APFS yapısı sağlama toplamıyla doğrulanır (HFS+ yapılarında sağlama toplamı yoktur; tutarlılıkları denetlenir).
  Bozuk bir yapı bulunduğunda program çökmez; ne olduğunu anlaşılır bir dille söyler.
- HFS+ bir disk Mac'ten çıkarılmadan çekildiyse son değişiklikleri diskin günlüğünde bekliyor olabilir. Hashido bunları okurken
  yalnız bellekte uygular; diske hiçbir şey yazılmaz.
- Disk görüntülerini sizin hesabınızda çalışan ayrı bir `apfs` süreci açar, her görüntü için bir tane; arka plandaki hizmet
  görüntü dosyalarını hiç okumaz. Kurtarma diski yalnız okuma izniyle okur, kopyalama sizin hesabınızla yapılır.
- Bileşenler: `apfs-service` (LocalSystem hizmeti: diskleri bulur ve bağlar), `apfs-tray` (ana pencere, tepsi simgesi ve paneli,
  parola penceresi, bildirimler), `apfs` (komut satırı aracı; tepsi programı için disk görüntülerini de açar).
- WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos — <https://github.com/winfsp/winfsp>. Kurulum sihirbazı
  WinFsp'in değiştirilmemiş resmi kurulum paketini içerir (GPLv3 + FLOSS istisnası; bkz. `THIRD_PARTY_NOTICES.md`).

## Komut satırı
```
apfs info <kaynak> [--fingerprint]     Disk ve birim bilgisi
apfs ls <kaynak> [yol] [-r] [--hash]   Klasör içeriği
apfs extract <kaynak> <yol> <hedef>    Bir dosyayı Windows'a kopyala
apfs check <kaynak>                    Salt okunur öz denetim: tüm ağacı gezer, her dosyanın başını ve sonunu okur, sayaçları karşılaştırır
apfs check <kaynak> --full [--gizle]   Yapısal tam denetim: her bloğun sahibi, boş alan kayıtları, başvuru sayıları (salt okunur)
apfs check <kaynak> --gate             Yazma kapısının bu disk için kararı ve nedenleri (salt okunur)
apfs dump <kaynak> [yol]               Geliştirme: iç yapı dökümü (yol verilirse o dosyanın ham kayıtları)
apfs mount <kaynak> [X:]               Elle bağlama (Ctrl+C ile ayır); iç birimler için --all
apfs recover <kaynak> <klasör>         Bozuk diskin okunabilen dosyalarını başka bir diskteki klasöre kopyalar; --deep bölümün tamamını tarar
```
`<kaynak>`: disk görüntüsü (`.dmg`, `.sparseimage`, `.sparsebundle` ya da ham görüntü) veya `\\.\PhysicalDriveN` (yönetici gerekir). Şifreli
birimler ve görüntüler için `--password-prompt`. `--partition N` ve `--volume N` tek bir bölümü ya da birimi seçer (`info` her zaman bütün birimleri gösterir). `info` birimin
anlık görüntülerini (Time Machine yedekleri) de listeler; `ls`, `extract` ve `mount` birini `--snapshot <ad ya da sıra>` ile açar.
`check` ve `dump` yalnız APFS'te çalışır; öbür komutlar HFS+'ı da okur.
Kurulumdan sonra araç PATH'e eklenmez; tam yoluyla çalıştırın: `& "C:\Program Files\Hashido\apfs.exe" info \\.\PhysicalDrive2`
(1.3.0 ya da daha eski sürümden yükselttiyseniz: `C:\Program Files\APFS for Windows\apfs.exe`).

## Dosya adları
- Türkçe karakterler dahil tüm Unicode adlar desteklenir. Mac'in adları farklı Unicode biçiminde (NFD) saklaması sorun değildir.
- Mac'te büyük/küçük harf duyarsız birimlerde (varsayılan) Windows'taki gibi davranılır. "ı" ile "i" Mac'teki gibi farklı harflerdir.
- Harf duyarlı Mac biriminde yalnız harf büyüklüğüyle ayrılan iki ad (`Rapor.txt`, `rapor.txt`) Windows'ta yan yana olamaz: biri
  adını korur, öbürü `~2` ekiyle (`rapor~2.txt`) görünür ve yazılabilir sürücüde salt okunurdur; Mac'teki adlar değişmez.
  Yazılabilir sürücüde `Rapor.txt` varken `rapor.txt` oluşturmak, Windows'taki gibi reddedilir.
- Mac'te geçerli olup Windows'ta yasak olan karakterler (`: * ? " < > | \`, sondaki nokta ve boşluk) Windows'un ve macOS'un
  dosya paylaşımında kullandığı standart eşlemeyle (SFM) özel karakterlere çevrilir. Gezgin'de görünür, açılır ve kopyalanabilir.
- Windows'a ayrılmış adlar Mac'te sıradan dosya adıdır: `NUL` her Windows'ta, eski sürümlerde `CON`, `AUX`, `COM1`, `aux.txt` ve
  benzerleri de. Windows'unuzun açamadığı ad, ayrılmış adın ardına alt çizgi eklenerek gösterilir (`NUL_`, `aux_.txt`); böylece dosya
  açılır ve kopyalanabilir. Yazılabilir sürücüde böyle bir dosya salt okunurdur (böyle adlı klasörde klasör ve
  içindeki her şey).

## Sıkıştırılmış dosyalar
macOS birçok dosyayı şeffaf biçimde sıkıştırarak saklar. Bu dosyalar Windows'ta da normal görünür ve açılır; boyutları açılmış
halleriyle gösterilir. Bilinmeyen bir yöntemle sıkıştırılmış dosya listede görünür, açılmak istendiğinde "İstek
desteklenmiyor" hatası verir ve nedeni günlüğe yazılır. İçeriği diskte değil, yalnız bulutta olan dosyada da (ör. iCloud
Drive) aynısı olur: önce Mac'te indirin.

## Desteklenmeyenler
Kilitli şifreli birime yazma; şifreli birimin parolasını değiştirme, şifreleme/şifre çözme; onarım, biçimlendirme; silinmiş
dosyaları geri getirme; Fusion Drive; mühürlü macOS sistem birimi; HFS+ disklere yazma, şifreli HFS+ birimleri, 1998 öncesinin eski HFS biçimi;
Apple Silicon/T2 dahili disk donanım şifrelemesi. Disk görüntülerinde: onlara yazma, ASIF görüntüleri (macOS 26 ile geldi), daha yeni `.sparsebundle` biçimi, birden çok dosyaya
bölünmüş (`.dmgpart`), sertifikayla açılan ve çok eski Mac OS X sürümlerinden kalma görüntüler.

## Kod imzalama
Sürümler henüz kod imzalı değil; bu yüzden kurulumu çalıştırdığınızda Windows bir SmartScreen uyarısı ("Windows kişisel bilgisayarınızı korudu") gösterir.
[SignPath Foundation](https://signpath.org/)'ın açık kaynak projelere yönelik ücretsiz kod imzalama programına başvurmak planlanıyor. O zamana
dek indirdiğiniz dosyayı [Releases](https://github.com/ErsinZorba/Hashido/releases) sayfasında her sürümle yayımlanan SHA-256 özetiyle karşılaştırabilirsiniz.

## Kaynaktan derleme
```
powershell -File tools\build-installer.ps1   # kurulum sihirbazı: publish\Hashido-Setup-<sürüm>.exe
```
.NET 10 SDK, Inno Setup 6 (`winget install --id JRSoftware.InnoSetup -e`) ve `installer\redist\` altında WinFsp'in resmi
`winfsp-2.2.26323.msi` paketi gerekir (git'e eklenmez; betik imzasını denetler). Yalnızca program klasörü için
(`publish\APFS for Windows\`) `tools\build-release.ps1`. Programlar `src` altında (`Apfs.Core` okuyucu, `Apfs.Mount` WinFsp
sürücüsü, `Apfs.Windows`, `Apfs.Service`, `Apfs.Tray`, `Apfs.Cli`); arayüz metinleri `src/Apfs.Core/Resources` ve
`src/Apfs.Windows/Resources` içinde (`User.<dil>.resx`; teknik metinler `Tech.resx` yalnız İngilizce ve Türkçe).
Okuma ve yazma bağımsız hakemlerle sınanır (7-Zip, Linux'un APFS araçları apfsprogs ve linux-apfs-rw, macOS'un kendi İlk Yardım'ı),
HFS+ okuma da macOS'un ve Linux'un yazdığı disklerle; testler ve geliştirme araçları bu depoda yer almaz.

## Ad
Hashido (橋戸) Japoncada "köprü kapısı" demektir; gerçek bir soyadı ve yer adıdır: Mac diskinizle Windows arasında bir kapı.
İçinde "hash" de var: APFS diskteki her yapının bir denetim toplamı vardır; program bu denetim toplamlarını ve ad karmalarını
doğrular, böylece her bayt bozulmadan ulaşır. Program 1.3.0 sürümüne kadar APFS for Windows adını taşıyordu; yükseltmeler
sorunsuz olsun diye hiç görmediğiniz bazı teknik adlar (hizmet, yükseltilen kurulumların program klasörü) eski adla kalır. Veri
klasörleri ve ayar anahtarı 1.9.2'de yeni adı aldı.

## Projeyi desteklemek
Hashido ücretsizdir ve reklam içermez. İşinize yarıyorsa gelişimine [GitHub Sponsors](https://github.com/sponsors/ErsinZorba)
üzerinden destek olabilirsiniz: **Ayarlar › Geliştiriciyi destekle › Sponsor ol** o sayfayı tarayıcınızda açar (programın
kendisi hiçbir şey göndermez). Programı bir süre kullandıktan sonra ana pencere bunu disklerin altında sakin bir satırla bir
kez gösterir; kapatınca ya da tıklayınca bir daha çıkmaz.

## Lisans
Copyright (C) 2026 Ersin Zorba. GNU Genel Kamu Lisansı sürüm 3 (yalnız sürüm 3; `GPL-3.0-only`), metni [LICENSE](../LICENSE).
Üçüncü taraf bileşenler için [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).

Proje tek geliştiricilidir; dış katkı (pull request) kabul edilmiyor. Hata bildirimleri için Issues kullanılabilir.
