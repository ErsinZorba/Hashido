# Privacy statement / Gizlilik açıklaması

Last updated: 2026-12-06. The English text is binding; the Turkish translation is for information only.
Son güncelleme: 2026-12-06. Bağlayıcı olan İngilizce metindir; Türkçe çeviri bilgi amaçlıdır.

The same text is in the README ([English](../README.md#privacy), [Türkçe](../README.tr.md#gizlilik)).

## English

**Automatic reports are off until you say yes.** The first time the program starts it asks once whether it may send anonymous
reports. Until you answer "Yes, send", nothing is collected or sent. You can change your choice at any time in **Settings**;
turning reports off also deletes the reports on your computer that have not been sent yet. On a computer with several Windows
accounts each account's choice counts: reports are collected only while no account that used the program in the last 30 days
has answered "No" — one account's "No" stops them for every account.

**What is sent and why.** Reports describe errors, crashes and successful operations (connecting a disk, unlocking, enabling
writing, a writing session, safely ejecting, updating the program). They help find bugs and show which disks and situations cause problems, especially
with the experimental writing feature. A report contains only: program and Windows version, processor type, interface language,
the operation, its result, its error code and the program's fixed internal error identifier (e.g. `Omap.ObjectNotFound`; never a name or content), a rough duration range, the day; technical disk details: connection type (USB, NVMe…),
sector and block size, partition scheme, number of APFS partitions and volumes, a rough size range (powers of two), APFS format
feature flags, volume roles, encryption type, case sensitivity, whether snapshots exist, the name and version of the software
that last wrote the volume (e.g. `apfs_kext (2313.1)`), a rough file count range; for writing sessions, rough ranges of the
number of saves, bytes and operations and how the session ended; for crashes, the error type and the names of the program's
own functions where it happened; for updates, whether the update installed or a fixed code for why not (for example the
permission was not given, a Mac disk was attached, or GitHub did not answer); the version being installed is not sent as a separate
field (like every report, it carries only the program's own version). The exact list of allowed fields is [`worker/schema.json`](schema.json); the program and
the server both reject any report with a field not in that list.

**Never sent:** file, folder, volume or disk names, file contents, serial numbers, UUIDs or other identifiers, exact sizes,
passwords, keys or password hints, computer name, user name, file paths, error messages, or any permanent device identifier.

**Where it goes.** The program sends reports over HTTPS to `hashido-api.zorba.dev`, a Cloudflare Worker run by the developer,
which stores them in a Cloudflare D1 database (Western Europe). Your IP address is not stored and the server keeps no request
logs; Cloudflare processes the IP address only briefly to deliver the request (see Cloudflare's privacy policy). Reports are
not sold, not used for advertising and not shared with anyone else. To help understand a problem, the developer may give
individual reports to an AI service (Anthropic's Claude); they contain nothing beyond the fields listed above.

**How long.** Reports are deleted automatically 18 months after they are received.

**On your computer.** Reports waiting to be sent are kept in `%ProgramData%\Hashido\reports\` (at most 200) and, for
the tray program's own crash reports, in `%LOCALAPPDATA%\Hashido\reports\`. The last 20 reports sent are shown, exactly
as sent, under **Settings › Show what was sent**. The program's log (`%ProgramData%\Hashido\log.txt`, shown by
"Open log") is never sent, but every account on this computer can read it; it contains the names of the disks and volumes that
were connected and, when something goes wrong with a file, that file's name. Up to version 1.9.1 these folders, and the settings
key `HKEY_CURRENT_USER\Software\Hashido`, carried the program's old name, `APFS for Windows`; version 1.9.2 renames them when it
first starts.

**Your rights.** Because reports contain no identifier, nobody (including the developer) can tell which reports came from you,
so individual reports cannot be found or deleted on request. Turning reports off stops all future reports.

**Update check and updates.** Unless you turn it off in Settings › Updates, the program asks GitHub (`api.github.com`) whether
a newer version exists: when it starts or its window opens (usually at most once an hour), once a day while it runs, an hour
after a check that got no answer, and when you click "Check now".
Nothing about you or your disks is sent; GitHub sees the request as described in GitHub's privacy statement. If
"Download and install updates automatically" is on (the default), the new setup file is downloaded from the project's
GitHub release (`github.com`), checked against the SHA-256 checksum GitHub publishes for that file and rejected if it does not
match, and installed only while no Mac disk is attached (or, right after you sign in to Windows, while every attached Mac disk is
read-only and no file on it is open: the disks are then safely ejected first and reattached if the update does not install) and
only after you allow it in Windows' permission prompt (if User Account Control is set to elevate administrators
without prompting, no prompt appears and the update installs on its own). The downloaded file is kept in `%LOCALAPPDATA%\Hashido\updates` until the update is installed. Turning the option off
leaves only the notification. If automatic reports are on, the result of an update (installed, or why not) is sent as a report
as described above, once per version and outcome.

**Contact.** Questions and requests: [GitHub Issues](https://github.com/ErsinZorba/Hashido/issues). Changes to this
statement are visible in the repository history.

## Türkçe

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
vermedi); kurulan sürüm ayrı bir alan olarak gönderilmez (her rapor gibi yalnız programın kendi sürümünü taşır). İzin verilen alanların tam
listesi [`worker/schema.json`](schema.json); program da sunucu da bu listede olmayan alan taşıyan raporu reddeder.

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
(`api.github.com`) yeni sürüm olup olmadığını sorar: açılınca ya da penceresi açılınca (genellikle en fazla saatte bir),
çalışırken günde bir kez, yanıt alamayan bir denetimden bir saat sonra ve "Şimdi denetle"ye tıkladığınızda. Size ya da disklerinize dair hiçbir şey gönderilmez; GitHub isteği kendi gizlilik açıklamasındaki
gibi görür. "Güncellemeleri kendiliğinden indir ve kur" açıksa (varsayılan), yeni kurulum dosyası projenin GitHub
sürümünden (`github.com`) indirilir, GitHub'ın o dosya için yayımladığı SHA-256 sağlama değeriyle karşılaştırılır, tutmazsa
reddedilir; yalnız takılı Mac diski yokken (ya da Windows'ta oturum açtığınız anda takılı bütün Mac diskleri salt okunurken ve
üzerlerinde açık dosya yokken: diskler önce güvenle çıkarılır, güncelleme kurulmazsa yeniden bağlanır) ve Windows'un izin
penceresinde siz onaylayınca kurulur (Kullanıcı Hesabı Denetimi yöneticileri
sormadan yükseltecek biçimde ayarlıysa izin penceresi çıkmaz, güncelleme kendiliğinden kurulur). İndirilen dosya
güncelleme kurulana dek `%LOCALAPPDATA%\Hashido\updates` klasöründe durur. Seçeneği kapatırsanız yalnız bildirim kalır.
Otomatik raporlar açıksa güncellemenin sonucu (kuruldu ya da neden kurulmadı) yukarıda anlatıldığı gibi, sürüm ve sonuç başına
bir kez rapor olarak gönderilir.

**İletişim.** Sorular ve istekler: [GitHub Issues](https://github.com/ErsinZorba/Hashido/issues). Bu açıklamadaki
değişiklikler depo geçmişinde görünür.
