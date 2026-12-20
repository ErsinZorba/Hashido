# Hashido

**Windows'ta APFS diskleri okuyun ve yazın** · eski adıyla *APFS for Windows*

<p align="left"><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><b>Windows için indir</b></a> · <a href="https://hashido.zorba.dev/tr/">Web sitesi</a><br><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><img src="https://img.shields.io/github/v/release/ErsinZorba/Hashido?label=release" alt="Son sürüm"></a> <a href="https://github.com/ErsinZorba/Hashido/releases"><img src="https://img.shields.io/github/downloads/ErsinZorba/Hashido/total" alt="Toplam indirme"></a> <a href="LICENSE"><img src="https://img.shields.io/github/license/ErsinZorba/Hashido" alt="Lisans"></a></p>

[English](README.md) | **Türkçe**

Mac'te biçimlendirilmiş **APFS** diskleri Windows 10 ve 11'de normal bir sürücü gibi açmanızı sağlayan açık kaynaklı, hafif bir araç.
Diski takarsınız, birkaç saniye içinde Dosya Gezgini'nde sürücü harfi olarak belirir; dosyaları açar, kopyalarsınız.

> **Önce salt okunur.** Diskler her zaman salt okunur bağlanır; program kendiliğinden diske hiçbir şey yazmaz. Bir diske yazmak
> isterseniz o diskin **Yazmaya izin ver** düğmesiyle ayrıca izin verirsiniz (deneysel; bkz. "Yazma"). Verilerinizin
> güvenliği her şeyden önce gelir.

<p align="center"><img src="docs/images/tr/main.png" width="440" alt="Üç Mac diskiyle Hashido ana penceresi: Fotoğraflar (salt okunur), Arşiv (şifreli, kilitli) ve Projeler (yazılabilir)"></p>

## Neler destekleniyor
| | |
|---|---|
| Takınca kendiliğinden bağlanma | Arka planda çalışan hizmet APFS disklerini bulur ve bağlar |
| Sade arayüz | Ana pencere ve tepside küçük bir panel: diskler, "Aç", "Kilidi aç", "Güvenle çıkar" |
| Birden çok birim | Her kullanıcı birimi ayrı sürücü harfi alır; macOS'un iç birimleri (Önyükleme, Kurtarma…) gizlenir |
| Şifreli birimler (deneysel) | Tepsi simgesi parolayı sorar (ipucuyla); parola yalnız "Bu bilgisayarda hatırla" seçilirse kaydedilir |
| Sıkıştırılmış dosyalar | zlib, LZVN, LZFSE (macOS'un şeffaf sıkıştırması) |
| Türkçe ve Unicode adlar | ç, ğ, ı, İ, ö, ş, ü; Mac'in NFD biçimi; Windows'ta yasak karakterler (`: ? *` …) |
| Büyük dosyalar | 4 GB üstü, çok parçalı ve seyrek dosyalar |
| Bozuk diskler | Program çökmez; ne olduğunu anlaşılır bir dille bildirir; sağlam birimler açılmaya devam eder |
| 10 arayüz dili | Türkçe, English, Deutsch, Français, Español, Português (Brasil), Italiano, 日本語, 简体中文, 한국어 |

## Kurulum
`Hashido-Setup-1.9.6.exe` dosyasını çalıştırın ve sihirbazı izleyin (İleri › Kur › Son). Windows 10/11 (64 bit) yeter;
başka bir şey kurmanız gerekmez: .NET programla birlikte gelir, [WinFsp](https://winfsp.dev) sürücüsü yoksa sihirbaz onu da kurar.
Kurulumdan sonra Başlat menüsünde **Hashido** bulunur ve tepsi simgesi her oturumda kendiliğinden açılır.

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
  %10'dan az boşsa kırmızı) ve tek düğme: **Aç** (Gezgin'de açar), şifreliyse **Kilidi aç**, açılamadıysa **Ayrıntı**. "Yeniden tara"
  ve "Ayarlar" üstteki simge düğmeleridir. Pencereyi kapatmak programı kapatmaz; diskler bağlı kalır ve program tepside çalışmaya
  devam eder. HFS+ (Mac OS Genişletilmiş) biçimli bir Mac diski, APFS olmadığını söyleyen bir satırla listelenir; açılmaz. Arka
  plandaki hizmet çalışmıyorsa pencere bunu söyler ve hizmet devre dışı değilse **Hizmeti başlat** düğmesini gösterir (Windows
  izin ister).
- **Tepsi paneli**: saatin yanındaki Hashido simgesine (kırmızı mühür) sol tıklayın; aynı işlemler küçük bir panelde. Sağ tık
  menüsünde "Ana pencereyi aç", disk başına "güvenle çıkar", "Yeniden tara", "Günlüğü aç" ve "Çıkış" bulunur.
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
  indirir, yalnız geliştiricinin imzasını taşıyorsa kurar ve işinizi asla kesmez (yazmaya açık disk, Mac diskinde açık dosya ya
  da kullanılan bir Hashido penceresi varken kurmaz). **Güncellemeyi yükle** hemen kurar: önce güncelleme indirilir, sonra
  diskler güvenle çıkarılır; kurulmazsa diskler yeniden bağlanır. Kurulum bitince harici diski yeniden takın (Windows çıkarılan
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

<p align="center"><img src="docs/images/tr/designs.png" width="720" alt="Ana pencere Windows 11 tasarımında (üstte) ve Hashido tasarımında (altta), açık ve koyu"></p>
<p align="center"><img src="docs/images/tr/password.png" width="400" alt="Şifreli Arşiv birimi için ipuçlu parola penceresi"></p>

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

<p align="center"><img src="docs/images/tr/write.png" width="440" alt="Bu diske yazmaya izin verilsin mi? onayı ve deneysel özellik uyarıları"></p>

- **Önce yedek alın.** Yazma özelliği yenidir; önemli dosyalarınızın bir kopyası olsun.
- **Diski çıkarmadan veya Mac'e takmadan önce mutlaka "Güvenle çıkar"ı kullanın.** Değişiklikler birkaç saniyede bir kaydedilir;
  Güvenle çıkar son değişiklikleri de kaydeder ve diski "düzgün kapatıldı" olarak işaretler.
- Yazma yarıda kesilirse (kablo çekilmesi, elektrik kesintisi) disk bir önceki kaydedilmiş hâliyle açılır; Mac diskiniz bozulmaz.
  Son birkaç saniyenin değişiklikleri kaybolabilir. (Bazı USB kutuları "diske boşalt" komutuna uymaz; o durumda kaybolan süre
  biraz uzayabilir, disk yine bir önceki sağlam hâliyle açılır.)
- Hangi diskler yazmaya açılır: APFS bölümleri, **şifresiz** ya da Mac'te **parolayla şifrelenmiş** (Disk İzlencesi'nde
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
  birimler, donanımla (T2/Apple Silicon) veya dosya başına anahtarla şifrelenmiş birimler, anlık görüntüsü olan (ör. Time Machine)
  diskler, macOS sistem/yedek birimleri, Fusion Drive, kotası olan birimler (birden çok birimli bölümde ayrılmış boyutu olanlar da)
  ve iç yapısında tutarsızlık görülen diskler. Böyle bir birim bulunduğu bölümün tamamını salt okunur bırakır.
- Mac'te çok uzun bir ad verilmiş dosya ya da klasör (Mac'in sakladığı biçimde 255 bayttan uzun: 255'ten çok Latin harfi ya da
  85'ten çok Çince karakter) açılır ve kopyalanır, ama yazılabilir sürücüde salt okunur kalır (klasörse içindeki her şeyle); diskin geri kalanına yazılabilir.
- Mac'te "Çoğalt" ile oluşturulmuş (klon) dosyalar ve macOS'un sıkıştırarak sakladığı dosyalar (çoğunlukla uygulama ve sistem
  dosyaları) 1.9.4'ten beri düzenlenebilir: ilk değişiklikte klon kendi kopyasını alır (öbür kopya olduğu gibi kalır), sıkıştırılmış
  dosya o andan sonra sıkıştırmasız saklanır. Desteklenmeyen bir yöntemle sıkıştırılmış ya da açılmış hâli 4 GiB'tan büyük dosya
  salt okunur kalır: üzerine kaydedilmek istendiğinde Windows "erişim engellendi" der (kopyasını düzenleyin).
- Gezgin'de silinen dosyalar Windows'un Geri Dönüşüm Kutusu'na gider (1.9.4); kutu onları diskte gizli bir klasörde tutar. Bunu
  **Ayarlar › Yazılabilir diskler**'den kapatabilirsiniz; o zaman silme kalıcıdır ve Windows "kalıcı olarak silinsin mi?" diye
  sorar (USB bellekteki gibi). Kutunun boyutundan büyük dosya, her sürücüde olduğu gibi kalıcı olarak silinir.
- Windows'tan oluşturulan dosyalar Mac'te "bilinmeyen" sahipli (her kullanıcı açabilir), dosyalar 0644, klasörler 0755 izinlidir.
  Küçük ek veri akışları (3 804 bayta kadar; ör. "internetten indirildi" işareti `Zone.Identifier`) ile salt okunur ve sistem
  nitelikleri genişletilmiş öznitelik olarak saklanır (1.9.4); Mac'te sıradan genişletilmiş özniteliktirler. Windows erişim
  listeleri (ACL), arşiv niteliği ve daha büyük akışlar saklanmaz: daha büyük akışı olan dosya yine kopyalanır, o akış olmadan.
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

Disk takılıyken başka bir programla (Rufus, Disk Yönetimi…) biçimlendirilirse APFS sürücüsü en geç 15 saniye içinde kaldırılır.
Disk yazmaya açıksa kaydedilmemiş son değişiklikler, yeni içeriği bozmamak için diske yazılmaz.

## Nasıl çalışır
- **WinFsp** üzerinde çalışan kullanıcı modu bir dosya sistemi. Çekirdek sürücüsü yazılmadı; bir hata olsa bile sistem çökmez.
- APFS okuyucusu, Apple'ın *Apple File System Reference* belgesi temel alınarak C# ile sıfırdan yazıldı.
- Salt okunur bağlamada disk işletim sistemi seviyesinde **yalnızca okuma izniyle** açılır; ayrıca birim Windows'a salt okunur
  olarak bildirilir ve değiştiren her işlem reddedilir. Diske yazabilen kod yalnızca yazma kapısının (tam denetim) verdiği izinle
  çalışabilir.
- Yazma, APFS'in kendi güvenlik düzenine uyar: hiçbir kayıtlı yapı yerinde değiştirilmez; değişiklikler yeni bloklara yazılır ve en
  sonda tek bir "kontrol noktası" işareti ilerletilir (iki ayrı "diske boşalt" adımıyla). Yazma yarıda kesilirse disk bir önceki
  kontrol noktasıyla açılır.
- Diskteki her yapı sağlama toplamıyla doğrulanır. Bozuk bir yapı bulunduğunda program çökmez; ne olduğunu anlaşılır bir dille söyler.
- Bileşenler: `apfs-service` (LocalSystem hizmeti: diskleri bulur ve bağlar), `apfs-tray` (ana pencere, tepsi simgesi ve paneli,
  parola penceresi, bildirimler), `apfs` (komut satırı aracı).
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
```
`<kaynak>`: disk görüntüsü dosyası veya `\\.\PhysicalDriveN` (yönetici gerekir). Şifreli birimler için `--password-prompt`.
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
halleriyle gösterilir. Desteklenmeyen bir yöntemle (ör. LZBITMAP) sıkıştırılmış bir dosya listede görünür, açılmak istendiğinde
"İstek desteklenmiyor" hatası verir ve nedeni günlüğe yazılır.

## Desteklenmeyenler
Kilitli şifreli birime yazma; şifreli birimin parolasını değiştirme, şifreleme/şifre çözme; onarım, biçimlendirme; anlık görüntüler (snapshot) ve Time Machine yapısı;
Fusion Drive; mühürlü macOS sistem birimi; DMG/sparsebundle dosyaları; HFS+ (böyle bir disk listelenir ama açılmaz); Apple Silicon/T2 dahili disk donanım şifrelemesi.

## Gizlilik
Son güncelleme: 2026-12-11. Bağlayıcı olan [İngilizce metindir](README.md#privacy); bu çeviri bilgi amaçlıdır. Aynı metin [worker/PRIVACY.md](worker/PRIVACY.md) dosyasında ve [web sitesinde](https://hashido.zorba.dev/tr/privacy/) de var.

**Otomatik raporlar siz "evet" diyene kadar kapalıdır.** Program ilk açılışta bir kez anonim rapor gönderip gönderemeyeceğini
sorar. "Evet, gönder" demediğiniz sürece hiçbir şey toplanmaz ve gönderilmez. Seçiminizi istediğiniz zaman **Ayarlar**'dan
değiştirebilirsiniz; raporları kapatmak bilgisayarınızda henüz gönderilmemiş raporları da siler. Birden çok Windows hesabı olan
bilgisayarda her hesabın seçimi sayılır: raporlar yalnız son 30 günde programı kullanan hesaplardan hiçbiri "Hayır" demediyse
toplanır — bir hesabın "Hayır"ı bütün hesaplar için durdurur.

**Ne gönderilir, neden.** Raporlar hataları, çökmeleri ve başarılı işlemleri (disk bağlama, kilit açma, yazmaya açma, yazma
oturumu, güvenle çıkarma, programı güncelleme) anlatır. Hataları bulmaya ve özellikle deneysel yazma özelliğinde hangi disklerin ve durumların sorun
çıkardığını görmeye yarar. Bir rapor yalnız şunları içerir: program ve Windows sürümü, işlemci türü, arayüz dili, işlem, sonucu,
hata kodu ve programın sabit iç hata tanımlayıcısı (ör. `Omap.ObjectNotFound`; ad ya da içerik asla), kaba süre aralığı, gün; diskin teknik özellikleri: bağlantı türü (USB, NVMe…), sektör ve blok boyutu, bölüm
şeması, APFS bölümü ve birim sayısı, kaba boyut aralığı (2'nin kuvvetleri), APFS biçim özellik bayrakları, birim rolleri,
şifreleme türü, harf duyarlılığı, anlık görüntü (snapshot) olup olmadığı, birime en son yazan yazılımın adı ve sürümü (ör.
`apfs_kext (2313.1)`), kaba dosya sayısı aralığı; yazma oturumlarında kaydetme, bayt ve işlem sayılarının kaba aralıkları ve
oturumun nasıl bittiği; çökmelerde hata türü ve programın kendi işlevlerinden hangisinde olduğu; güncellemelerde güncellemenin
kurulup kurulmadığı ya da neden kurulmadığını söyleyen sabit bir kod (ör. izin verilmedi, Mac diski takılıydı, GitHub yanıt
vermedi) ve güncellemeyi sizin mi, programın mı, hizmetinin mi başlattığı; kurulan sürüm ayrı bir alan olarak gönderilmez (her rapor gibi yalnız programın kendi sürümünü taşır). İzin verilen alanların tam
listesi [`worker/schema.json`](worker/schema.json); program da sunucu da bu listede olmayan alan taşıyan raporu reddeder.

**Asla gönderilmez:** dosya, klasör, birim ya da disk adları, dosya içerikleri, seri numaraları, UUID ya da başka kimlikler, tam
boyutlar, parolalar, anahtarlar ya da parola ipuçları, bilgisayar adı, kullanıcı adı, dosya yolları, hata iletileri ya da kalıcı
bir cihaz kimliği.

**Nereye gider.** Program raporları HTTPS ile geliştiricinin işlettiği bir Cloudflare Worker'a (`hashido-api.zorba.dev`)
gönderir; raporlar bir Cloudflare D1 veritabanında (Batı Avrupa) saklanır. IP adresiniz saklanmaz ve sunucu istek günlüğü
tutmaz; Cloudflare, isteği iletmek için IP adresini yalnız kısa süre işler (Cloudflare'in gizlilik politikası). Raporlar
satılmaz, reklam için kullanılmaz ve kimseyle paylaşılmaz. Bir sorunu anlamak için geliştirici tek tek raporları bir yapay zekâ
hizmetine (Anthropic'in Claude'u) verebilir; raporlar yukarıda sayılan alanlardan başka bir şey içermez.

**Ne kadar süre.** Raporlar alındıktan 18 ay sonra kendiliğinden silinir.

**Bilgisayarınızda.** Gönderilmeyi bekleyen raporlar `%ProgramData%\Hashido\reports\` klasöründe (en çok 200), tepsi
programının kendi çökme raporları ise `%LOCALAPPDATA%\Hashido\reports\` klasöründe durur. Gönderilen son 20 rapor, gönderildiği biçimiyle **Ayarlar › Gönderilenleri göster**'de görünür. Programın günlüğü
(`%ProgramData%\Hashido\log.txt`, "Günlüğü aç"ın gösterdiği) hiç gönderilmez ama bu bilgisayardaki her hesap onu
okuyabilir; günlükte bağlanan disklerin ve birimlerin adları ve bir dosyada sorun çıkınca o dosyanın adı bulunur. 1.9.1 sürümüne
kadar bu klasörler ve `HKEY_CURRENT_USER\Software\Hashido` ayar anahtarı programın eski adını (`APFS for Windows`) taşıyordu;
1.9.2 ilk açılışında onları yeni adına taşır.

**Haklarınız.** Raporlar hiçbir kimlik taşımadığı için hiç kimse (geliştirici dahil) hangi raporun sizden geldiğini bilemez; bu
yüzden tek tek raporlar istek üzerine bulunamaz ya da silinemez. Raporları kapatmak bundan sonraki bütün raporları durdurur.

**Güncelleme denetimi ve güncellemeler.** Ayarlar › Güncellemeler'den kapatmadığınız sürece program GitHub'a
(`api.github.com`) yeni sürüm olup olmadığını sorar: açılınca, penceresi açılınca, çalışırken birkaç saatte bir, bilgisayar
uykudan uyanınca, yanıt alamayan bir denetimden birkaç dakika sonra ve "Şimdi denetle"ye tıkladığınızda. Güncellemeleri kuran
Hashido hizmeti de sorar: günde birkaç kez ve program yeni bir sürüm gördüğünde. GitHub ağınızdan çok istek geldiği için isteği
reddederse, sürüm numarasını öğrenmek için yalnız projenin "son sürüm" sayfasının (`github.com`) yönlendirdiği adres okunur.
Size ya da disklerinize dair hiçbir şey gönderilmez; GitHub istekleri kendi gizlilik açıklamasındaki gibi görür. Yeni kurulum
dosyası projenin GitHub sürümünden (`github.com`) indirilir. Yalnız GitHub'ın onun için yayımladığı SHA-256 sağlama değeriyle
tutuyorsa, geliştiricinin imzasını taşıyorsa (imza sürüm notundadır; programa gömülü bir anahtarla denetlenir) ve kurulu
sürümden yeniyse kurulur; değilse reddedilir. "Güncellemeleri kendiliğinden kur" açıksa (varsayılan) hizmet onu arka planda,
yerel sistem hesabıyla ve izin penceresi olmadan kurar; yalnız yazmaya açık Mac diski yokken, Mac diskinde açık ya da son 5
dakikada kullanılmış dosya yokken (ya da takılı Mac diski yokken) ve kullanılan bir Hashido penceresi yokken. **Güncellemeyi
yükle** onu hemen kurar (diskler önce güvenle çıkarılır, güncelleme kurulmazsa yeniden bağlanır). Hizmet indirilen dosyayı
kurulana dek `%ProgramData%\Hashido\updates` klasöründe tutar; bu klasörü yalnız yöneticiler ve sistem açabilir. Hizmet
güncellemeyi kuramazsa (ör. GitHub'a ulaşamıyorsa) program onu aynı denetimlerle `%LOCALAPPDATA%\Hashido\updates` klasörüne
indirir ve yalnız Windows'un izin penceresinde siz onaylayınca kurar (Kullanıcı Hesabı Denetimi yöneticileri sormadan
yükseltecek biçimde ayarlıysa izin penceresi çıkmaz). Kendiliğinden kurulum bütün bilgisayarı ilgilendirdiği için onu yalnız
yönetici kapatabilir; yönetici hesabında yeni sürüm bildirimini kapatmak hizmetin denetimlerini de durdurur, öbür hesaplarda
ise yalnız o hesabın denetimlerini ve bildirimlerini durdurur. Otomatik raporlar açıksa güncellemenin sonucu (kuruldu ya da
neden kurulmadı) yukarıda anlatıldığı gibi, sürüm ve sonuç başına bir kez rapor olarak gönderilir.

**İletişim.** Sorular ve istekler: [GitHub Issues](https://github.com/ErsinZorba/Hashido/issues). Bu açıklamadaki
değişiklikler depo geçmişinde görünür.

## Kod imzalama
Sürümler henüz kod imzalı değil; bu yüzden kurulumu çalıştırdığınızda Windows bir SmartScreen uyarısı ("Windows kişisel bilgisayarınızı korudu") gösterir.
[SignPath Foundation](https://signpath.org/)'ın açık kaynak projelere yönelik ücretsiz kod imzalama programına başvurmak planlanıyor. O zamana
dek indirdiğiniz dosyayı [Releases](https://github.com/ErsinZorba/Hashido/releases) sayfasında her sürümle yayımlanan SHA-256 özetiyle karşılaştırabilirsiniz.

## Kaynaktan derleme
```
powershell -File tools\build-installer.ps1   # kurulum sihirbazı: publish\Hashido-Setup-<sürüm>.exe
```
.NET 10 SDK, Inno Setup 6 (`winget install --id JRSoftware.InnoSetup -e`) ve `installer\redist\` altında WinFsp'in resmi
`winfsp-2.1.25156.msi` paketi gerekir (git'e eklenmez; betik imzasını denetler). Yalnızca program klasörü için
(`publish\APFS for Windows\`) `tools\build-release.ps1`. Programlar `src` altında (`Apfs.Core` okuyucu, `Apfs.Mount` WinFsp
sürücüsü, `Apfs.Windows`, `Apfs.Service`, `Apfs.Tray`, `Apfs.Cli`); arayüz metinleri `src/Apfs.Core/Resources` ve
`src/Apfs.Windows/Resources` içinde (`User.<dil>.resx`; teknik metinler `Tech.resx` yalnız İngilizce ve Türkçe).
Okuma ve yazma bağımsız hakemlerle sınanır (7-Zip, Linux'un APFS araçları apfsprogs ve linux-apfs-rw, macOS'un kendi İlk Yardım'ı);
testler ve geliştirme araçları bu depoda yer almaz.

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
Copyright (C) 2026 Ersin Zorba. GNU Genel Kamu Lisansı sürüm 3 (yalnız sürüm 3; `GPL-3.0-only`), metni [LICENSE](LICENSE).
Üçüncü taraf bileşenler için [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

Proje tek geliştiricilidir; dış katkı (pull request) kabul edilmiyor. Hata bildirimleri için Issues kullanılabilir.
