<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/tr/banner-dark.png">
  <img src="docs/images/tr/banner-light.png" width="100%" alt="Hashido: Windows'ta APFS diskleri okuyun ve yazın. Hashido penceresi E: sürücüsü olarak bağlanan bir Mac diskini gösteriyor, Dosya Gezgini onu yerel diskin yanında listeliyor">
</picture>

<p align="center"><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><b>Windows için indir</b></a> · <a href="https://hashido.zorba.dev/tr/">Web sitesi</a><br><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><img src="https://img.shields.io/github/v/release/ErsinZorba/Hashido?label=s%C3%BCr%C3%BCm" alt="Son sürüm"></a> <a href="https://github.com/ErsinZorba/Hashido/releases"><img src="https://img.shields.io/github/downloads/ErsinZorba/Hashido/total?label=indirme" alt="Toplam indirme"></a> <a href="LICENSE"><img src="https://img.shields.io/github/license/ErsinZorba/Hashido?label=lisans" alt="Lisans"></a></p>

[English](README.md) | **Türkçe**

Hashido, Mac'te biçimlendirilmiş **APFS** ve **HFS+** diskleri Windows 10 ve 11'de normal bir sürücü gibi açmanızı sağlayan açık
kaynaklı, hafif bir araç. Diski takarsınız, birkaç saniye içinde Dosya Gezgini'nde sürücü harfi olarak belirir; dosyaları açar, kopyalarsınız.

> [!NOTE]
> **Önce salt okunur.** Diskler her zaman salt okunur bağlanır; program kendiliğinden diske hiçbir şey yazmaz. Yazma deneyseldir
> ve her disk için o diskin **Yazmaya izin ver** düğmesiyle ayrıca izin verirsiniz.

<p align="center"><img src="docs/images/tr/main.png" width="211" alt="Üç Mac diskiyle Hashido ana penceresi: Fotoğraflar (salt okunur), Arşiv (şifreli, kilitli) ve Projeler (yazılabilir)"> <img src="docs/images/tr/write.png" width="289" alt="Bu diske yazmaya izin verilsin mi? onayı ve deneysel özellik uyarıları"> <img src="docs/images/tr/password.png" width="314" alt="Şifreli Arşiv birimi için ipuçlu parola penceresi"></p>

## Özellikler
- **Takınca kendiliğinden bağlanma:** arka planda çalışan hizmet Mac disklerini bulur; her kullanıcı birimi ayrı sürücü harfi alır,
  macOS'un iç birimleri (Önyükleme, Kurtarma…) gizlenir.
- **Eski Mac diskleri de:** Mac'in önceki biçimi HFS+ (Mac OS Genişletilmiş) ile biçimlendirilmiş diskler salt okunur açılır.
- **Time Machine:** APFS yedek diskinde "Time Machine" klasörü görünür, her yedek kendi tarihiyle durur; bir dosyanın eski hâlini oradan kopyalayın.
- **Mac disk görüntüleri:** `.dmg`, `.sparseimage` ve `.sparsebundle` dosyaları salt okunur sürücü olarak açılır; parolalıysa parolasıyla.
- **Şifreli birimler (deneysel):** **Kilidi aç** parolayı ipucuyla sorar; parola yalnız **Bu bilgisayarda hatırla** seçilirse
  kaydedilir (Windows Kimlik Bilgileri Yöneticisi; Windows Hello kuruluysa onun onayıyla).
- **Mac dosyaları olduğu gibi:** macOS'un sıkıştırdığı dosyalar (zlib, LZVN, LZFSE, LZBITMAP), Türkçe ve Unicode adlar, Windows'ta yasak
  karakterler, 4 GB üstü dosyalar, bir diskte birden çok birim.
- **APFS'e yazma (deneysel):** disk baştan sona denetlendikten sonra Gezgin'de dosya kopyalayabilir, oluşturabilir, adlandırabilir,
  silebilir ve düzenleyebilirsiniz; silinenler Geri Dönüşüm Kutusu'na gider.
- **Bozuk diskler:** program çökmez; ne olduğunu anlaşılır bir dille söyler, sağlam birimler açılmaya devam eder.
  **Dosyaları kurtar…** hâlâ okunabilenleri başka bir diske kopyalar ve rapor verir.
- **Sessiz güncellemeler:** yeni sürümler arka planda kurulur; yalnız geliştiricinin imzasını taşıyorsa ve hiçbir zaman bir disk
  yazmaya açıkken ya da Mac diskindeki bir dosya kullanılırken değil.
- **Windows'a yakışır:** Windows 11'in kendi görünümü, açık ve koyu, 10 dilde.

Henüz desteklemedikleri (HFS+'a yazma, disk onarma ve biçimlendirme, dahası):
[Desteklenmeyenler](https://github.com/ErsinZorba/Hashido/blob/main/docs/GUIDE.tr.md#desteklenmeyenler).

## İndirme ve kurulum
Kurulum dosyasını (`Hashido-Setup-<sürüm>.exe`) [son sürümden](https://github.com/ErsinZorba/Hashido/releases/latest) indirin ve
sihirbazı izleyin. Windows 10/11 (64 bit) yeter: .NET programla birlikte gelir, [WinFsp](https://winfsp.dev) sürücüsü yoksa sihirbaz
onu da kurar. ARM tabanlı Windows 11'de program Windows'un yerleşik x64 öykünmesiyle çalışır.

Sürümler henüz kod imzalı değil; bu yüzden kurulumu çalıştırdığınızda Windows bir SmartScreen uyarısı ("Windows kişisel
bilgisayarınızı korudu") gösterir. İndirdiğiniz dosyayı her sürümle yayımlanan SHA-256 özetiyle karşılaştırabilirsiniz.

## Hızlı başlangıç
1. **Mac diskinizi takın.** Birkaç saniye içinde her birim Dosya Gezgini'nde kendi sürücü harfiyle belirir.
2. **Dosyalarınızı açın:** Dosya Gezgini'nden ya da Hashido penceresindeki **Aç** ile (Başlat menüsü › Hashido ya da saatin
   yanındaki kırmızı mühür).
3. Diski çekmeden önce **Güvenle çıkar**'a tıklayın.

APFS bir diske yazmak için **Yazmaya izin ver** düğmesine tıklayın: program önce diski baştan sona denetler, sonra yazılabilir bağlar;
**Salt okunura dön** değişiklikleri kaydeder. Önce önemli dosyalarınızı yedekleyin.

## Belgeler
- **[Ayrıntılı kılavuz](https://github.com/ErsinZorba/Hashido/blob/main/docs/GUIDE.tr.md):** kurulum ve kaldırma, kullanım,
  şifreli birimler, yazma, diski çıkarma, dosya adları, komut satırı, kaynaktan derleme. Ayrıca
  [web sitesinde](https://hashido.zorba.dev/tr/guide/).
- **[Sık sorulan sorular](https://hashido.zorba.dev/tr/#faq)** web sitesinde.
- **Neler değişti:** [Releases](https://github.com/ErsinZorba/Hashido/releases) ve web sitesindeki
  [değişiklik günlüğü](https://hashido.zorba.dev/tr/changelog/).

## Gizlilik
- **Siz evet demeden hiçbir rapor gönderilmez.** Bir Mac diskini ilk kez taktıktan sonra program kendiliğinden anonim rapor
  gönderip gönderemeyeceğini sorar. Seçiminizi istediğiniz zaman **Ayarlar**'dan değiştirebilirsiniz; otomatik raporları kapatmak
  bilgisayarınızda henüz gönderilmemiş olanları da siler. Birden çok Windows hesabı olan bilgisayarda son 30 günde programı
  kullanan herhangi bir hesabın "Hayır"ı otomatik raporları bütün hesaplar için durdurur.
- **Otomatik raporlar kapalıyken bir sorun çıkarsa** (program çöker, disk açılamaz, değişiklikler kaydedilemez…) bir pencere o
  sorunu bildirmek isteyip istemediğinizi sorabilir. Raporu gösterir; **Sorunu bildir** demedikçe hiçbir şey gönderilmez. Bu soruyu
  **Ayarlar**'dan kapatabilirsiniz.
- **Ne gönderilir:** hatalar, çökmeler ve başarılı işlemler, yalnız teknik ayrıntılarla (program ve Windows sürümü, işlem, sonucu ve
  hata kodu, kaba disk bilgileri). **Asla gönderilmez:** dosya, klasör, birim ya da disk adları, dosya içerikleri, tanımlayıcılar,
  parolalar, anahtarlar ya da parola ipuçları, bilgisayar ya da kullanıcı adı, dosya yolları. Raporlar 18 ay sonra silinir.
  Geliştirici bir sorunu anlamak için tek tek raporları bir yapay zekâ hizmetine (Anthropic'in Claude'u) verebilir.
- **Tam metin:** [gizlilik açıklaması](https://github.com/ErsinZorba/Hashido/blob/main/worker/PRIVACY.md#türkçe) güncelleme
  denetimini (GitHub'a yeni sürüm olup olmadığını sorar, sizinle ya da disklerinizle ilgili hiçbir şey göndermez), raporların
  nerede saklandığını ve haklarınızı da anlatır. Bağlayıcı olan
  [İngilizce metindir](https://github.com/ErsinZorba/Hashido/blob/main/worker/PRIVACY.md#english); bu bölüm bir özettir.

## Projeyi destekleyin
Hashido ücretsizdir ve reklam içermez. İşinize yarıyorsa [sponsor olabilir](https://github.com/sponsors/ErsinZorba) (programda
**Ayarlar › Geliştiriciyi destekle**'den de) ya da depoya yıldız verebilirsiniz.

## Katkı, güvenlik, lisans
- **Katkı:** hata bildirimleri ve çeviri düzeltmeleri [Issues](https://github.com/ErsinZorba/Hashido/issues/new/choose)'da
  memnuniyetle karşılanır. Proje tek geliştiricilidir, bu yüzden pull request kabul edilmez; bkz. [CONTRIBUTING](https://github.com/ErsinZorba/Hashido/blob/main/.github/CONTRIBUTING.md).
- **Güvenlik:** açıkları lütfen gizli olarak, [SECURITY](https://github.com/ErsinZorba/Hashido/security/policy)'de anlatıldığı gibi bildirin.
- **Lisans:** Copyright (C) 2026 Ersin Zorba. GNU Genel Kamu Lisansı yalnız sürüm 3 (`GPL-3.0-only`), metni [LICENSE](LICENSE);
  üçüncü taraf bileşenler [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)'de.
