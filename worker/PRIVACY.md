# Privacy statement / Gizlilik açıklaması

Last updated: 2026-12-24. The English text is binding; the Turkish translation is for information only.
Son güncelleme: 2026-12-24. Bağlayıcı olan İngilizce metindir; Türkçe çeviri bilgi amaçlıdır.

This is the full privacy statement; the README has a short summary ([English](../README.md#privacy), [Türkçe](../README.tr.md#gizlilik)).
Tam gizlilik açıklaması budur; README'de kısa bir özeti var ([English](../README.md#privacy), [Türkçe](../README.tr.md#gizlilik)).

## English

**Automatic reports are off until you say yes.** After you first connect a Mac disk, the program asks whether it may send
anonymous reports; if you close the question without answering, it asks again another time the program runs. Until you answer
"Yes, send", no report is collected or sent automatically. If you answered "No" in version 1.9.8 or earlier, a later version asks
you about automatic reports one more time and then never again. You can change your choice at any time in **Settings**; turning
automatic reports off also deletes those on your computer that have not been sent yet. On a computer with several Windows accounts
each account's choice counts: automatic reports are collected only while no account that used the program in the last 30 days has
answered "No" — one account's "No" stops them for every account.

**When something goes wrong.** If you have not allowed automatic reports, the program may ask about a single problem instead: when
the program or its service crashes; when a disk, a part of it or a disk image cannot be opened, or an open disk image closes by
itself; when a volume cannot be unlocked although the password was right; when writing cannot be enabled because of an error or
damage found on the disk; when the latest changes could not be saved; or when an update could not be installed. If several of these
happen at about the same time, one window asks about them together (at most 5). The window says what happened, and **Show the report** in it shows exactly what would be sent. The report is sent only if you choose **Report the
problem**; if you choose **Don't report** or close the window, it is deleted. Until you answer, the report is kept only in the
memory of the program or its service. If the window has not appeared within 30 minutes, the report is dropped; once the window is
open, the report stays until you answer. A crash is the one exception: because the program has stopped, its
report waits in a single file, `problem.json`, until you answer, for at most 7 days (where: "On your computer" below). A report you
send this way has the fields listed below and a mark that you sent it yourself. It does not turn automatic reports on, and another
account's "No" does not stop it. If it cannot be sent right away, it waits on your computer for at most 14 days, even if you change
your choice about automatic reports. You can turn these questions off in **Settings**.

**What is sent and why.** Reports describe errors, crashes and successful operations (connecting a disk, unlocking, enabling
writing, a writing session, safely ejecting, updating the program), and disk images that could not be opened (only that it was
a disk image and the error code). They help find bugs and show which disks and situations cause problems, especially
with the experimental writing feature. A report contains only: program and Windows version, processor type, interface language,
the operation, its result, its error code and the program's fixed internal error identifier (e.g. `Omap.ObjectNotFound`; never a name or content), a rough duration range, the day; technical disk details: connection type (USB, NVMe…),
sector and block size, partition scheme, number of APFS partitions and volumes, a rough size range (powers of two), APFS format
feature flags, volume roles, encryption type, case sensitivity, whether snapshots exist, the name and version of the software
that last wrote the volume (e.g. `apfs_kext (2313.1)`), a rough file count range; for writing sessions, rough ranges of the
number of saves, bytes and operations and how the session ended; for crashes, the error type and the names of the program's
own functions where it happened; for updates, whether the update installed or a fixed code for why not (for example the
permission was not given, a Mac disk was attached, or GitHub did not answer) and whether you, the program or its service started
it; the version being installed is not sent as a separate
field (like every report, it carries only the program's own version); for a problem you reported yourself, a mark that says so. The exact list of allowed fields is [`worker/schema.json`](schema.json); the program and
the server both reject any report with a field not in that list.

**Never sent:** file, folder, volume or disk names, file contents, serial numbers, UUIDs or other identifiers, exact sizes,
passwords, keys or password hints, computer name, user name, file paths, error messages, or any permanent device identifier.

**Where it goes.** The program sends reports over HTTPS to `hashido-api.zorba.dev`, a Cloudflare Worker run by the developer,
which stores them in a Cloudflare D1 database (Western Europe) together with the day and the hour (not the minute) they
arrived. Your IP address is not stored and the server keeps no request logs; Cloudflare processes the IP address only briefly
to deliver the request (see Cloudflare's privacy policy). Reports are not sold, not used for advertising and not shared with
anyone else. To help understand a problem, the developer may give individual reports to an AI service (Anthropic's Claude);
they contain nothing beyond the fields listed above.

**How long.** Reports are deleted automatically 18 months after they are received.

**On your computer.** Reports waiting to be sent are kept in `%ProgramData%\Hashido\reports\` (at most 200) and, for
the tray program's own reports and the problems you reported yourself, in `%LOCALAPPDATA%\Hashido\reports\`. A crash waiting for
your answer is in `problem.json` in the first folder for the service and in the second for the tray program; like the log below, the
service's file can be read by every account on this computer, and it contains no names. The last 20 reports sent are shown, exactly
as sent, under **Settings › Show what was sent**. The program's log (`%ProgramData%\Hashido\log.txt`, shown by
"Open log") is never sent, but every account on this computer can read it; it contains the names of the disks and volumes that
were connected and, when something goes wrong with a file, that file's name. Up to version 1.9.1 these folders, and the settings
key `HKEY_CURRENT_USER\Software\Hashido`, carried the program's old name, `APFS for Windows`; version 1.9.2 renames them when it
first starts.

**Your rights.** Because reports contain no identifier, nobody (including the developer) can tell which reports came from you,
so individual reports cannot be found or deleted on request. Turning automatic reports off stops all future automatic reports.

**Update check and updates.** Unless you turn it off in Settings › Updates, the program asks GitHub (`api.github.com`) whether
a newer version exists: when it starts, when its window opens, every few hours while it runs, after the computer wakes up, a few
minutes after a check that got no answer, and when you click "Check now". The Hashido service, which installs updates, asks
too, a few times a day and when the program has seen a new version. If GitHub refuses the request because too many were made
from your network, only the address that the project's "latest release" page (`github.com`) leads to is read, to learn the
version number. Nothing about you or your disks is sent; GitHub sees the requests as described in GitHub's privacy statement.
The new setup file is downloaded from the project's GitHub release (`github.com`). It is installed only if it matches the
SHA-256 checksum GitHub publishes for it, carries the developer's signature (given in the release notes and checked with a key
built into the program), and is newer than the installed version; otherwise it is rejected. If "Install updates automatically"
is on (the default), the service installs it in the background, as the local system account and without a permission prompt,
only while no Mac disk is open for writing, no file on a Mac disk is open or has been used in the last 5 minutes (or no Mac disk
is attached), and no Hashido window is in use; **Install update** installs it at once (the disks are then safely ejected first
and reattached if the update does not install). The service keeps the downloaded file in `%ProgramData%\Hashido\updates`, which
only administrators and the system can open, until it is installed. If the service cannot install the update (for example, it
cannot reach GitHub), the program downloads it to `%LOCALAPPDATA%\Hashido\updates` with the same checks and installs it only
after you allow it in Windows' permission prompt (if User Account Control is set to elevate administrators without prompting,
no prompt appears). Automatic installation applies to the whole computer, so only an administrator can turn it off; turning
off the new-version notification on an administrator account stops the service's checks too, while on other accounts it stops
only that account's checks and notifications. If automatic reports are on, the result of an update (installed, or why not)
is sent as a report as described above, once per version and outcome.

**Contact.** Questions and requests: [GitHub Issues](https://github.com/ErsinZorba/Hashido/issues). Changes to this
statement are visible in the repository history.

## Türkçe

**Otomatik raporlar siz "evet" diyene kadar kapalıdır.** Bir Mac diskini ilk kez taktıktan sonra program anonim rapor gönderip
gönderemeyeceğini sorar; soruyu cevaplamadan kapatırsanız programın sonraki bir açılışında yeniden sorar. "Evet, gönder"
demediğiniz sürece hiçbir rapor kendiliğinden toplanmaz ve gönderilmez. 1.9.8 ya da daha eski bir sürümde "Hayır" dediyseniz yeni
sürüm otomatik raporları bir kez daha sorar, sonra bir daha sormaz. Seçiminizi istediğiniz zaman **Ayarlar**'dan
değiştirebilirsiniz; otomatik raporları kapatmak bilgisayarınızda henüz gönderilmemiş olanları da siler. Birden çok Windows hesabı
olan bilgisayarda her hesabın seçimi sayılır: otomatik raporlar yalnız son 30 günde programı kullanan hesaplardan hiçbiri "Hayır"
demediyse toplanır — bir hesabın "Hayır"ı bütün hesaplar için durdurur.

**Bir sorun çıkınca.** Otomatik raporlara izin vermediyseniz program bunun yerine tek bir sorunu sorabilir: program ya da hizmeti
çökünce; bir disk, diskin bir bölümü ya da bir disk görüntüsü açılamayınca ya da açık görüntü kendiliğinden kapanınca; parola doğru
olduğu hâlde bir birimin kilidi açılamayınca; bir hata ya da diskte bulunan bozukluk yüzünden yazmaya açılamayınca; son değişiklikler
kaydedilemeyince ya da güncelleme kurulamayınca. Bunlardan birkaçı aynı sıralarda olursa tek pencerede birlikte sorulur (en çok 5).
Pencere ne olduğunu söyler, içindeki **Raporu göster** gönderilecek olanı aynen
gösterir. Rapor yalnız **Sorunu bildir** derseniz gönderilir; **Bildirme** derseniz ya da pencereyi kapatırsanız silinir. Siz
cevaplayana dek rapor yalnız programın ya da hizmetinin belleğinde durur. Pencere 30 dakika içinde açılmazsa rapor atılır; açılan
pencerede ise cevabınıza kadar bekler. Tek istisna çökmedir: program kapandığı
için raporu tek bir dosyada, `problem.json`'da, siz cevaplayana dek en çok 7 gün bekler (yeri: aşağıda "Bilgisayarınızda"). Böyle
gönderdiğiniz rapor aşağıdaki alanları ve onu sizin gönderdiğinizi söyleyen bir işareti taşır. Otomatik raporları açmaz; başka bir
hesabın "Hayır"ı da onu durdurmaz. Hemen gönderilemezse, otomatik raporlar için seçiminizi değiştirseniz de bilgisayarınızda en çok
14 gün bekler. Bu soruları **Ayarlar**'dan kapatabilirsiniz.

**Ne gönderilir, neden.** Raporlar hataları, çökmeleri ve başarılı işlemleri (disk bağlama, kilit açma, yazmaya açma, yazma
oturumu, güvenle çıkarma, programı güncelleme) ve açılamayan disk görüntülerini (yalnız disk görüntüsü olduğunu ve hata kodunu)
anlatır. Hataları bulmaya ve özellikle deneysel yazma özelliğinde hangi disklerin ve durumların sorun
çıkardığını görmeye yarar. Bir rapor yalnız şunları içerir: program ve Windows sürümü, işlemci türü, arayüz dili, işlem, sonucu,
hata kodu ve programın sabit iç hata tanımlayıcısı (ör. `Omap.ObjectNotFound`; ad ya da içerik asla), kaba süre aralığı, gün; diskin teknik özellikleri: bağlantı türü (USB, NVMe…), sektör ve blok boyutu, bölüm
şeması, APFS bölümü ve birim sayısı, kaba boyut aralığı (2'nin kuvvetleri), APFS biçim özellik bayrakları, birim rolleri,
şifreleme türü, harf duyarlılığı, anlık görüntü (snapshot) olup olmadığı, birime en son yazan yazılımın adı ve sürümü (ör.
`apfs_kext (2313.1)`), kaba dosya sayısı aralığı; yazma oturumlarında kaydetme, bayt ve işlem sayılarının kaba aralıkları ve
oturumun nasıl bittiği; çökmelerde hata türü ve programın kendi işlevlerinden hangisinde olduğu; güncellemelerde güncellemenin
kurulup kurulmadığı ya da neden kurulmadığını söyleyen sabit bir kod (ör. izin verilmedi, Mac diski takılıydı, GitHub yanıt
vermedi) ve güncellemeyi sizin mi, programın mı, hizmetinin mi başlattığı; kurulan sürüm ayrı bir alan olarak gönderilmez (her rapor gibi yalnız programın kendi sürümünü taşır); kendiniz bildirdiğiniz sorunda bunu söyleyen bir işaret. İzin verilen alanların tam
listesi [`worker/schema.json`](schema.json); program da sunucu da bu listede olmayan alan taşıyan raporu reddeder.

**Asla gönderilmez:** dosya, klasör, birim ya da disk adları, dosya içerikleri, seri numaraları, UUID ya da başka kimlikler, tam
boyutlar, parolalar, anahtarlar ya da parola ipuçları, bilgisayar adı, kullanıcı adı, dosya yolları, hata iletileri ya da kalıcı
bir cihaz kimliği.

**Nereye gider.** Program raporları HTTPS ile geliştiricinin işlettiği bir Cloudflare Worker'a (`hashido-api.zorba.dev`)
gönderir; raporlar bir Cloudflare D1 veritabanında (Batı Avrupa), ulaştıkları gün ve saatle (dakika olmadan) saklanır. IP
adresiniz saklanmaz ve sunucu istek günlüğü tutmaz; Cloudflare, isteği iletmek için IP adresini yalnız kısa süre işler
(Cloudflare'in gizlilik politikası). Raporlar satılmaz, reklam için kullanılmaz ve kimseyle paylaşılmaz. Bir sorunu anlamak
için geliştirici tek tek raporları bir yapay zekâ hizmetine (Anthropic'in Claude'u) verebilir; raporlar yukarıda sayılan
alanlardan başka bir şey içermez.

**Ne kadar süre.** Raporlar alındıktan 18 ay sonra kendiliğinden silinir.

**Bilgisayarınızda.** Gönderilmeyi bekleyen raporlar `%ProgramData%\Hashido\reports\` klasöründe (en çok 200), tepsi
programının kendi raporları ile kendiniz bildirdiğiniz sorunlar ise `%LOCALAPPDATA%\Hashido\reports\` klasöründe durur. Cevabınızı
bekleyen çökme, hizmette ilk klasördeki, tepsi programında ikinci klasördeki `problem.json`'dadır; hizmetin dosyasını, aşağıdaki günlük
gibi, bu bilgisayardaki her hesap okuyabilir ve içinde ad yoktur. Gönderilen son 20 rapor, gönderildiği biçimiyle **Ayarlar › Gönderilenleri göster**'de görünür. Programın günlüğü
(`%ProgramData%\Hashido\log.txt`, "Günlüğü aç"ın gösterdiği) hiç gönderilmez ama bu bilgisayardaki her hesap onu
okuyabilir; günlükte bağlanan disklerin ve birimlerin adları ve bir dosyada sorun çıkınca o dosyanın adı bulunur. 1.9.1 sürümüne
kadar bu klasörler ve `HKEY_CURRENT_USER\Software\Hashido` ayar anahtarı programın eski adını (`APFS for Windows`) taşıyordu;
1.9.2 ilk açılışında onları yeni adına taşır.

**Haklarınız.** Raporlar hiçbir kimlik taşımadığı için hiç kimse (geliştirici dahil) hangi raporun sizden geldiğini bilemez; bu
yüzden tek tek raporlar istek üzerine bulunamaz ya da silinemez. Otomatik raporları kapatmak bundan sonraki bütün otomatik raporları
durdurur.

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
