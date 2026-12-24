; Hashido (eski adıyla APFS for Windows) kurulum sihirbazı (Inno Setup 6). Derlemek için: tools\build-installer.ps1
; Kurduğu her şey install.ps1 ile aynıdır: program dosyaları, LocalSystem hizmeti, oturum açılışında tepsi, WinFsp Launcher kaydı.
; WinFsp yoksa (veya 2.1'den eskiyse) içindeki resmi WinFsp kurulum paketini sessizce kurar. 1.9.6: kurulu 2.1 → 2.2.26323 (CVE-2026-3006)
; yükseltmesi YALNIZ hizmetin sessiz güncellemesinde (kip 2) ve başka bir WinFsp birimi bağlı değilken (1.9.6 ölçümü).

#ifndef AppVersion
  #define AppVersion "1.9.9"
#endif
; Görünen ad: src/Apfs.Windows/Branding.cs ProductName ile aynı olmalı (BrandingTests). Metinler adı {#AppName} ile alır.
#define AppName "Hashido"
; Teknik kimlikler: ad değişse de DEĞİŞMEZ (yükseltmede eski değerler bulunsun).
#define ServiceName "APFSforWindows"
#define RunValueName "APFS for Windows"
; Veri klasörleri (ProgramData, LOCALAPPDATA) ve HKCU ayar anahtarı 1.9.2'den beri yeni adla; 1.9.1 ve öncesinin adı LegacyName.
; Taşımayı programın kendisi yapar (hizmet ProgramData'yı, tepsi kendi LOCALAPPDATA'sını ve HKCU'sunu; Apfs.Windows/DataPaths.cs);
; kaldırma İKİ adı da temizler. HKLM'deki tepsi oturumları anahtarı (TrayRestart.cs) eski adla kalır.
#define DataDirName "Hashido"
#define LegacyName "APFS for Windows"
#define SrcDir "..\publish\APFS for Windows"
#define WinFspVersion "2.2.26323"
#define WinFspMsi "winfsp-2.2.26323.msi"
; Bildirimlerin (toast) gönderen kimliği (AUMID, 1.9.4; WindowsToast.AppId, WindowsToastTests denetler). YALNIZ bildirimlerde: ad ve
; simgeyi tepsi kullanıcının HKCU'suna yazar (Classes\AppUserModelId); Başlat kısayolu ve tepsi pencereleri kimlik TAŞIMAZ (taşırsa eski
; sürümde görev çubuğuna sabitlenmiş Hashido'nun yanında ikinci düğme açılıyordu). Kaldırma, kaldıranın kaydını siler ([Registry]).
#define ToastAppId "Hashido.Tray"
; Disk görüntülerinin dosya türü kimliği (1.9.8): .dmg ve .sparseimage "Birlikte aç" listesinde.
#define DiskImageProgId "Hashido.DiskImage"
; Bildirime tıklayınca açılan adres (1.9.4; WindowsToast.LaunchScheme): bildirim MERKEZİNDEN tıklama da ana pencereyi açar (paketsiz
; uygulamada COM etkinleştiricisi yokken tek yol). Komut adresin içeriğini almaz, yalnız --show.
#define ToastScheme "hashido-tray"

[Setup]
AppId={{8C1B6E2F-4A57-4F0E-9D3B-6A2E5C7F1A90}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Ersin Zorba
AppPublisherURL=https://github.com/ErsinZorba/Hashido
AppSupportURL=https://github.com/ErsinZorba/Hashido/issues
VersionInfoVersion={#AppVersion}
; Yeni kurulum Program Files\Hashido; 1.3.0 ve öncesinden yükseltmede Inno önceki klasörü kullanır (UsePreviousAppDir,
; AppId aynı) → "APFS for Windows"ta kalır, taşınmaz. Hizmet ve "apfs register" yolu {app}'tan/kendi klasöründen alır.
DefaultDirName={autopf}\{#AppName}
DisableDirPage=yes
DisableProgramGroupPage=yes
; GPL kullanım için kabul şartı koymaz (madde 9): "kabul ediyorum" sayfası yerine kısa bilgi sayfası (dile göre, [Languages]).
; GPL'in tam metni program klasöründeki LICENSE dosyasıdır (build-release.ps1 kopyalar).
OutputDir=..\publish
OutputBaseFilename=Hashido-Setup-{#AppVersion}
SetupIconFile=..\src\Apfs.Tray\app.ico
UninstallDisplayIcon={app}\apfs-tray.exe
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Tepsiyi ve hizmeti PrepareToInstall kendisi durdurur.
CloseApplications=no
; "Birlikte aç" kaydı (1.9.8) Gezgin'e hemen yansısın.
ChangesAssociations=yes
; Aynı anda tek kurulum (1.8.0: tepsinin başlattığı güncelleme, başka oturumdaki güncelleme ya da elle kurulum üst üste
; binmesin). Global\ öbür oturumları da kapsar. Kaldırıcı bu kilide bakmaz (Inno); güncellemeyi yalnız tepsi başlatır.
SetupMutex=HashidoSetup,Global\HashidoSetup
; Kaldırma, kaldıran kullanıcının rapor onayını (HKCU) ve tepsinin rapor kuyruğunu ({localappdata}) siler. Yönetici kurulumunda
; bunlar UAC'yi onaylayan hesabındır (tek kullanıcılı makinede aynı hesap; başka profiller temizlenmez — bilinen sınır).
UsedUserAreasWarning=no

; İlk dil, Windows dili listede yoksa kullanılır: İngilizce. Inno Setup'ın resmî Çince çevirisi yok → Çince Windows'ta İngilizce sihirbaz.
[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"; InfoBeforeFile: "lisans-bilgisi.en.txt"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"; InfoBeforeFile: "lisans-bilgisi.tr.txt"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"; InfoBeforeFile: "lisans-bilgisi.de.txt"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"; InfoBeforeFile: "lisans-bilgisi.fr.txt"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"; InfoBeforeFile: "lisans-bilgisi.es.txt"
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"; InfoBeforeFile: "lisans-bilgisi.pt-BR.txt"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"; InfoBeforeFile: "lisans-bilgisi.it.txt"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"; InfoBeforeFile: "lisans-bilgisi.ja.txt"
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"; InfoBeforeFile: "lisans-bilgisi.ko.txt"

[CustomMessages]
; Türkçede ada ek getirilmez ("…'u aç" ad değişince yanlış ek olur): "… uygulamasını aç".
en.LaunchApp=Open {#AppName}
tr.LaunchApp={#AppName} uygulamasını aç
de.LaunchApp={#AppName} öffnen
fr.LaunchApp=Ouvrir {#AppName}
es.LaunchApp=Abrir {#AppName}
ptbr.LaunchApp=Abrir o {#AppName}
it.LaunchApp=Apri {#AppName}
ja.LaunchApp={#AppName} を開く
ko.LaunchApp={#AppName} 열기
en.InstallingWinFsp=Installing the WinFsp file system driver...
tr.InstallingWinFsp=WinFsp dosya sistemi sürücüsü kuruluyor...
de.InstallingWinFsp=Der Dateisystemtreiber WinFsp wird installiert...
fr.InstallingWinFsp=Installation du pilote de système de fichiers WinFsp...
es.InstallingWinFsp=Instalando el controlador de sistema de archivos WinFsp...
ptbr.InstallingWinFsp=Instalando o driver de sistema de arquivos WinFsp...
it.InstallingWinFsp=Installazione del driver del file system WinFsp...
ja.InstallingWinFsp=ファイル システム ドライバー WinFsp をインストールしています...
ko.InstallingWinFsp=파일 시스템 드라이버 WinFsp를 설치하는 중...
en.InstallingService=Installing the background service...
tr.InstallingService=Arka plan hizmeti kuruluyor...
de.InstallingService=Der Hintergrunddienst wird installiert...
fr.InstallingService=Installation du service d'arrière-plan...
es.InstallingService=Instalando el servicio en segundo plano...
ptbr.InstallingService=Instalando o serviço em segundo plano...
it.InstallingService=Installazione del servizio in background...
ja.InstallingService=バックグラウンド サービスをインストールしています...
ko.InstallingService=백그라운드 서비스를 설치하는 중...
en.WinFspFailed=WinFsp could not be installed (code %1). Mac disks cannot be mounted. Install WinFsp from https://winfsp.dev and run this setup again.
tr.WinFspFailed=WinFsp kurulamadı (kod %1). Mac diskleri bağlanamaz. WinFsp'i https://winfsp.dev adresinden kurup bu kurulumu yeniden çalıştırın.
de.WinFspFailed=WinFsp konnte nicht installiert werden (Code %1). Mac-Datenträger können nicht eingebunden werden. Installieren Sie WinFsp von https://winfsp.dev und führen Sie dieses Setup erneut aus.
fr.WinFspFailed=Impossible d'installer WinFsp (code %1). Les disques Mac ne peuvent pas être montés. Installez WinFsp depuis https://winfsp.dev, puis relancez cette installation.
es.WinFspFailed=No se pudo instalar WinFsp (código %1). No se pueden montar los discos de Mac. Instale WinFsp desde https://winfsp.dev y vuelva a ejecutar este instalador.
ptbr.WinFspFailed=Não foi possível instalar o WinFsp (código %1). Os discos do Mac não podem ser montados. Instale o WinFsp em https://winfsp.dev e execute esta instalação novamente.
it.WinFspFailed=Impossibile installare WinFsp (codice %1). I dischi Mac non possono essere montati. Installa WinFsp da https://winfsp.dev ed esegui di nuovo questa installazione.
ja.WinFspFailed=WinFsp をインストールできませんでした (コード %1)。Mac のディスクをマウントできません。https://winfsp.dev から WinFsp をインストールしてから、このセットアップをもう一度実行してください。
ko.WinFspFailed=WinFsp를 설치하지 못했습니다(코드 %1). Mac 디스크를 마운트할 수 없습니다. https://winfsp.dev 에서 WinFsp를 설치한 후 이 설치 프로그램을 다시 실행하세요.
en.ServiceFailed=The background service could not be started (code %1). Restart the computer and run this setup again. Details: C:\ProgramData\{#DataDirName}\log.txt
tr.ServiceFailed=Arka plan hizmeti başlatılamadı (kod %1). Bilgisayarı yeniden başlatıp bu kurulumu yeniden çalıştırın. Ayrıntı: C:\ProgramData\{#DataDirName}\log.txt
de.ServiceFailed=Der Hintergrunddienst konnte nicht gestartet werden (Code %1). Starten Sie den Computer neu und führen Sie dieses Setup erneut aus. Details: C:\ProgramData\{#DataDirName}\log.txt
fr.ServiceFailed=Impossible de démarrer le service d'arrière-plan (code %1). Redémarrez l'ordinateur, puis relancez cette installation. Détails : C:\ProgramData\{#DataDirName}\log.txt
es.ServiceFailed=No se pudo iniciar el servicio en segundo plano (código %1). Reinicie el equipo y vuelva a ejecutar este instalador. Detalles: C:\ProgramData\{#DataDirName}\log.txt
ptbr.ServiceFailed=Não foi possível iniciar o serviço em segundo plano (código %1). Reinicie o computador e execute esta instalação novamente. Detalhes: C:\ProgramData\{#DataDirName}\log.txt
it.ServiceFailed=Impossibile avviare il servizio in background (codice %1). Riavvia il computer ed esegui di nuovo questa installazione. Dettagli: C:\ProgramData\{#DataDirName}\log.txt
ja.ServiceFailed=バックグラウンド サービスを開始できませんでした (コード %1)。コンピューターを再起動してから、このセットアップをもう一度実行してください。詳細: C:\ProgramData\{#DataDirName}\log.txt
ko.ServiceFailed=백그라운드 서비스를 시작하지 못했습니다(코드 %1). 컴퓨터를 다시 시작한 후 이 설치 프로그램을 다시 실행하세요. 자세한 내용: C:\ProgramData\{#DataDirName}\log.txt
en.ServiceDescription=Mounts attached Mac (APFS and HFS+) disks as drives in Windows (read-only by default; optional writing).
tr.ServiceDescription=Takılan Mac (APFS ve HFS+) disklerini Windows'ta sürücü olarak bağlar (önce salt okunur; isteğe bağlı yazma).
de.ServiceDescription=Bindet angeschlossene Mac-Datenträger (APFS und HFS+) als Laufwerke in Windows ein (standardmäßig schreibgeschützt; Schreiben optional).
fr.ServiceDescription=Monte les disques Mac (APFS et HFS+) connectés comme lecteurs dans Windows (en lecture seule par défaut ; écriture facultative).
es.ServiceDescription=Monta los discos de Mac (APFS y HFS+) conectados como unidades en Windows (de solo lectura por defecto; escritura opcional).
ptbr.ServiceDescription=Monta os discos do Mac (APFS e HFS+) conectados como unidades no Windows (somente leitura por padrão; gravação opcional).
it.ServiceDescription=Monta i dischi Mac (APFS e HFS+) collegati come unità in Windows (in sola lettura per impostazione predefinita; scrittura facoltativa).
ja.ServiceDescription=接続された Mac (APFS、HFS+) ディスクを Windows のドライブとしてマウントします (既定では読み取り専用、書き込みは任意)。
ko.ServiceDescription=연결된 Mac(APFS, HFS+) 디스크를 Windows 드라이브로 마운트합니다(기본값은 읽기 전용, 쓰기는 선택 사항).
en.DiskImageType=Mac disk image
tr.DiskImageType=Mac disk görüntüsü
de.DiskImageType=Mac-Disk-Image
fr.DiskImageType=Image disque Mac
es.DiskImageType=Imagen de disco de Mac
ptbr.DiskImageType=Imagem de disco do Mac
it.DiskImageType=Immagine disco Mac
ja.DiskImageType=Mac ディスク イメージ
ko.DiskImageType=Mac 디스크 이미지

[Files]
Source: "{#SrcDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "redist\{#WinFspMsi}"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsWinFsp

[InstallDelete]
; 1.3.0 ve öncesinin Başlat menüsü kısayolu (ad değişti; yükseltmede eskisi kalmasın, yenisi [Icons]'ta).
Type: files; Name: "{autoprograms}\APFS for Windows.lnk"
; 1.7.1 ve öncesinin WinForms tepsisinin dosyaları (1.8.0 WPF tepsisi bunları kurmaz; Inno eski dosyayı kendisi silmez, yükseltmede
; klasörde kalıyorlardı). Liste: v1.7.1 etiketinden derlenen klasör eksi bugünkü klasör (1.9.0); yalnız artık kurulmayan adlar
; (SetupFileTests denetler).
Type: files; Name: "{app}\Microsoft.VisualBasic.Forms.dll"
Type: files; Name: "{app}\System.Design.dll"
Type: files; Name: "{app}\System.Drawing.Design.dll"
Type: files; Name: "{app}\System.Windows.Forms.Design.Editors.dll"
Type: files; Name: "{app}\System.Windows.Forms.Design.dll"
Type: files; Name: "{app}\System.Windows.Forms.Primitives.dll"
Type: files; Name: "{app}\System.Windows.Forms.dll"
Type: files; Name: "{app}\cs\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\cs\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\cs\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\cs\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\de\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\de\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\de\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\de\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\es\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\es\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\es\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\es\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\fr\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\fr\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\fr\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\fr\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\it\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\it\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\it\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\it\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\ja\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\ja\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\ja\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\ja\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\ko\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\ko\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\ko\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\ko\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\pl\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\pl\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\pl\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\pl\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\pt-BR\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\pt-BR\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\pt-BR\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\pt-BR\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\ru\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\ru\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\ru\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\ru\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\tr\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\tr\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\tr\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\tr\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\zh-Hans\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\zh-Hans\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\zh-Hans\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\zh-Hans\System.Windows.Forms.resources.dll"
Type: files; Name: "{app}\zh-Hant\Microsoft.VisualBasic.Forms.resources.dll"
Type: files; Name: "{app}\zh-Hant\System.Windows.Forms.Design.resources.dll"
Type: files; Name: "{app}\zh-Hant\System.Windows.Forms.Primitives.resources.dll"
Type: files; Name: "{app}\zh-Hant\System.Windows.Forms.resources.dll"

[UninstallDelete]
; Hizmetin rapor kuyruğu ve rapor ayarı (config.json): kaldırılıp yeniden kurulunca hizmet eski "açık" ayarıyla başlamasın.
; Günlük (log.txt) incelemek için kalır.
; İki ad da (1.9.2): taşınmamış ya da "ikisi de var" durumunda kalmış eski klasör.
Type: filesandordirs; Name: "{commonappdata}\{#DataDirName}\reports"
Type: filesandordirs; Name: "{commonappdata}\{#LegacyName}\reports"
; Hizmetin sessiz güncellemesi (1.9.5): indirilen setup, setup.log, config.json (yönetici seçimi) ve state.json; yeniden kurulumda
; hizmet varsayılanla başlasın, bekleyen setup klasörde kalmasın.
Type: filesandordirs; Name: "{commonappdata}\{#DataDirName}\updates"
Type: filesandordirs; Name: "{commonappdata}\{#LegacyName}\updates"
; Tepsinin gönderilmemiş raporları ve gönderilenler listesi (sent.jsonl). Aynı klasördeki tepsi günlüğü kalır.
Type: filesandordirs; Name: "{localappdata}\{#DataDirName}\reports"
Type: filesandordirs; Name: "{localappdata}\{#LegacyName}\reports"
; Tepsinin indirdiği güncelleme setup'ları (1.8.0).
Type: filesandordirs; Name: "{localappdata}\{#DataDirName}\updates"
Type: filesandordirs; Name: "{localappdata}\{#LegacyName}\updates"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\apfs-tray.exe"; Parameters: "--show"; Comment: "{cm:ServiceDescription}"

[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#RunValueName}"; \
  ValueData: """{app}\apfs-tray.exe"""; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SOFTWARE\Classes\{#ToastScheme}"; ValueType: string; ValueName: ""; ValueData: "URL:{#AppName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\Classes\{#ToastScheme}"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\Classes\{#ToastScheme}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\apfs-tray.exe"",0"
Root: HKLM; Subkey: "SOFTWARE\Classes\{#ToastScheme}\shell\open\command"; ValueType: string; ValueName: ""; \
  ValueData: """{app}\apfs-tray.exe"" --show"
; Disk görüntüleri (1.9.8): yalnız "Birlikte aç" listesine kayıt; dosya türünün var olan varsayılan programı (ör. 7-Zip) DEĞİŞMEZ. Başka program
; seçilmemişse Windows çift tıklamada bunu kullanır. .sparsebundle Windows'ta klasördür, kayıt almaz. Kaldırma yalnız kendi değerlerini siler.
Root: HKLM; Subkey: "SOFTWARE\Classes\{#DiskImageProgId}"; ValueType: string; ValueName: ""; ValueData: "{cm:DiskImageType}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\Classes\{#DiskImageProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\apfs-tray.exe"",0"
Root: HKLM; Subkey: "SOFTWARE\Classes\{#DiskImageProgId}\shell\open\command"; ValueType: string; ValueName: ""; \
  ValueData: """{app}\apfs-tray.exe"" --open-image ""%1"""
Root: HKLM; Subkey: "SOFTWARE\Classes\.dmg\OpenWithProgids"; ValueType: string; ValueName: "{#DiskImageProgId}"; ValueData: ""; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\.sparseimage\OpenWithProgids"; ValueType: string; ValueName: "{#DiskImageProgId}"; ValueData: ""; Flags: uninsdeletevalue uninsdeletekeyifempty
; Bildirimlerin adı/simgesi (tepsi yazar; kaldırmada kaldıranınki silinir, kurulum oluşturmaz)
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\{#ToastAppId}"; Flags: uninsdeletekey dontcreatekey

[Run]
Filename: "{app}\apfs-tray.exe"; Parameters: "--show"; Description: "{cm:LaunchApp}"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM apfs-tray.exe"; Flags: runhidden; RunOnceId: "KillTray"
; "Bu bilgisayarda hatırla" kayıtları (Windows Kimlik Bilgileri Yöneticisi, kaldıran kullanıcınınki; parolaPlan 2.4)
Filename: "{app}\apfs-tray.exe"; Parameters: "--forget-passwords"; Flags: runhidden; RunOnceId: "ForgetPasswords"
Filename: "{sys}\net.exe"; Parameters: "stop {#ServiceName}"; Flags: runhidden; RunOnceId: "StopService"
Filename: "{sys}\sc.exe"; Parameters: "delete {#ServiceName}"; Flags: runhidden; RunOnceId: "DeleteService"
Filename: "{app}\apfs.exe"; Parameters: "unregister"; Flags: runhidden; RunOnceId: "Unregister"
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKLM\SOFTWARE\WOW6432Node\WinFsp\Services\apfs"" /f"; Flags: runhidden; RunOnceId: "DeleteLauncher"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM apfs.exe"; Flags: runhidden; RunOnceId: "KillCli"

[Code]
var
  NeedWinFsp: Boolean;
  WinFspState: Integer;
  WinFspDir: String;
  RestartNeeded: Boolean;
  TrayStopped: Boolean;
  HandoverAt: String;

{ Tepsinin başlattığı güncelleme (1.8.0): Hashido-Setup-<sürüm>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /HASHIDOUPDATE=1 }
function UpdateMode: Boolean;
begin
  Result := ExpandConstant('{param:HASHIDOUPDATE|0}') = '1';
end;

{ Hizmetin başlattığı sessiz güncelleme (1.9.5, surum195Plan P3.7): /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /HASHIDOUPDATE=2, SYSTEM
  olarak oturum 0'da. Tepsileri hizmet açar (kayıtlı oturumlar, "--updated=service"); setup tepsi AÇMAZ. Eski setup (1.9.4 ve öncesi) bu
  değeri tanımaz: düz sessiz kurulum gibi davranır (bütün oturumları kaydeder, hizmet tepsileri açar). }
function ServiceUpdateMode: Boolean;
begin
  Result := ExpandConstant('{param:HASHIDOUPDATE|0}') = '2';
end;

{ Kurulu WinFsp (kayıtta sürüm değeri yok, yalnızca InstallDir; sürüm bin\winfsp-x64.dll'den): 0 = yok ya da 2.1'den eski (her yolda
  kurulur; hata kutusu); 1 = 2.1 ≤ sürüm < {#WinFspVersion} (1.9.6: yalnız kip 2'de yükseltilir — yönetici oturumunda Windows Installer'ın
  Restart Manager'ı DLL'i tutan kullanıcı programlarını kapatıyor, oturum 0'da kapatmıyor: 1.9.6 ölçümü); 2 = güncel.
  Hashido 2.1'de de çalışır (winfsp.net 2.1 paketi 2.2 sürücüsünü de kabul eder). }
function DetectWinFspState: Integer;
var
  Dir: String;
  MS, LS: Cardinal;
begin
  Result := 0;
  if not RegQueryStringValue(HKLM32, 'SOFTWARE\WinFsp', 'InstallDir', Dir) then Exit;
  if not GetVersionNumbers(AddBackslash(Dir) + 'bin\winfsp-x64.dll', MS, LS) then Exit;
  WinFspDir := Dir;
  if MS < $00020001 then Exit;
  { 2.2.26323: MS = 2.2, LS üst yarısı = 26323 ($66D3) }
  if (MS > $00020002) or ((MS = $00020002) and (LS >= $66D30000)) then Result := 2 else Result := 1;
end;

{ Başka bir programın bağlı WinFsp birimi var mı (fsptool lsvol; sürücünün bütün birimleri, oturumdan bağımsız). Yükseltme eski sürücüyü
  durdurur, o birim düşer (B2 ölçümü, tur 5/7). Hashido'nun kendi birimleri PrepareToInstall'da hizmetle birlikte kalkmıştır. fsptool
  çalıştırılamazsa "var" sayılır (yükseltme atlanır: güvenli yön). }
function OtherWinFspVolumeMounted: Boolean;
var
  Output: TExecOutput;
  Lines: TArrayOfString;
  I, Code: Integer;
begin
  Result := True;
  if not ExecAndCaptureOutput(AddBackslash(WinFspDir) + 'bin\fsptool-x64.exe', 'lsvol', '', SW_HIDE, ewWaitUntilTerminated, Code, Output) then Exit;
  if Code <> 0 then Exit;
  Lines := Output.StdOut;
  for I := 0 to GetArrayLength(Lines) - 1 do
    if Pos('\Device\', Lines[I]) > 0 then Exit;
  Result := False;
end;

{ Sessiz güncellemenin izinden (hizmetin yazdığı HKLM 64 bit "UpdatePending" = "from=…;to=…;at=<ticks>[;session=N]") at= alanının ham
  dizesi (1.9.6); yoksa ya da yalnız rakam değilse ''. }
function PendingHandoverAt: String;
var
  Value: String;
  P, I: Integer;
begin
  Result := '';
  if not RegQueryStringValue(HKLM64, 'SOFTWARE\{#LegacyName}', 'UpdatePending', Value) then Exit;
  if Length(Value) > 200 then Exit; { hizmetin ayrıştırıcısıyla aynı sınır (ServiceUpdatePolicy.RawAt): o da işaret yazmaz }
  Value := ';' + Value + ';';
  P := Pos(';at=', Value);
  if P = 0 then Exit;
  Value := Copy(Value, P + 4, Length(Value));
  P := Pos(';', Value);
  if (P <= 1) or (P > 20) then Exit;
  Value := Copy(Value, 1, P - 1);
  for I := 1 to Length(Value) do
    if (Value[I] < '0') or (Value[I] > '9') then Exit;
  Result := Value;
end;

function InitializeSetup: Boolean;
begin
  WinFspState := DetectWinFspState;
  NeedWinFsp := (WinFspState = 0) or ((WinFspState = 1) and ServiceUpdateMode);
  if WinFspState = 1 then
    Log(Format('WinFsp older than {#WinFspVersion} is installed; upgrade only in the silent service update (this run: %d).', [Ord(ServiceUpdateMode)]));
  if ServiceUpdateMode then HandoverAt := PendingHandoverAt else HandoverAt := '';
  Result := True;
end;

function NeedsWinFsp: Boolean;
begin
  Result := NeedWinFsp;
end;

function Run(const FileName, Params: String): Integer;
begin
  if not Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then Result := -1;
end;

function GetCurrentProcessId: DWORD; external 'GetCurrentProcessId@kernel32.dll stdcall';
function ProcessIdToSessionId(ProcessId: DWORD; var SessionId: DWORD): BOOL; external 'ProcessIdToSessionId@kernel32.dll stdcall';

{ "a","b","c" biçimli CSV satırının Index'inci (0'dan) alanı; yoksa ''. }
function CsvField(Line: String; Index: Integer): String;
var
  P: Integer;
begin
  Result := '';
  if (Length(Line) < 2) or (Line[1] <> '"') then Exit;
  Line := Copy(Line, 2, Length(Line) - 1);
  while Index > 0 do
  begin
    P := Pos('","', Line);
    if P = 0 then Exit;
    Line := Copy(Line, P + 3, Length(Line));
    Index := Index - 1;
  end;
  P := Pos('"', Line);
  if P > 0 then Result := Copy(Line, 1, P - 1);
end;

{ 1.9.0: tepsiler kapatılmadan önce, tepsisi açık olan ÖBÜR oturumlar HKLM'ye yazılır (ProgramData'ya değil: o klasörü hizmet
  güvenceye alır). Kurulu hizmet açılışta değeri okur, siler ve yalnız bu oturumlarda tepsiyi o kullanıcı olarak yeniden açar
  (Apfs.Windows/TrayRestart.cs; değer "1,3", yazıldığı an anahtarın UTC son yazma zamanı). Setup'ın kendi oturumu yazılmaz: onun
  tepsisini sihirbazın son sayfası ya da güncellemede DeinitializeSetup açar (güncellemede hizmet önce açarsa "--updated" örneği
  tek örnek kilidine takılır, "güncellendi" balonu kaybolurdu). Güncelleme olmayan SESSİZ kurulumda ([Run] skipifsilent,
  DeinitializeSetup açmaz) kendi oturumu da yazılır. Tepsisini kendi kapatanın oturumu listede olmaz.
  1.9.1: tasklist'in çıktısı doğrudan alınır (ExecAndCaptureOutput); önceden cmd ile geçici klasördeki bir dosyaya
  yönlendiriliyordu, kullanıcı adında yüzde işareti olan hesapta cmd o yolu ortam değişkeni sanıp bozabiliyordu. }
procedure RememberTraySessions;
var
  List, Field: String;
  Lines: TArrayOfString;
  Output: TExecOutput;
  I, Code, Session, OwnSession: Integer;
  Own: DWORD;
begin
  RegDeleteValue(HKLM, 'SOFTWARE\{#LegacyName}', 'RestartTraySessions');
  if ProcessIdToSessionId(GetCurrentProcessId, Own) then OwnSession := Own else OwnSession := -1;
  { Oturum numarası CSV'nin dördüncü alanı: "apfs-tray.exe","PID","Oturum adı","Oturum#","Bellek" }
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\tasklist.exe'), '/FI "IMAGENAME eq apfs-tray.exe" /FO CSV /NH', '', SW_HIDE,
    ewWaitUntilTerminated, Code, Output) then Exit;
  Lines := Output.StdOut;
  List := '';
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    if CompareText(CsvField(Lines[I], 0), 'apfs-tray.exe') <> 0 then Continue;
    Session := StrToIntDef(CsvField(Lines[I], 3), -1);
    if (Session <= 0) or ((Session = OwnSession) and not (WizardSilent and not UpdateMode)) then Continue;
    Field := IntToStr(Session);
    if Pos(',' + Field + ',', ',' + List + ',') > 0 then Continue;
    if List <> '' then List := List + ',';
    List := List + Field;
  end;
  if List <> '' then
    RegWriteStringValue(HKLM, 'SOFTWARE\{#LegacyName}', 'RestartTraySessions', List);
end;

{ Eski sürüm (veya install.ps1 kurulumu) çalışıyorsa dosyalar kilitli olmasın: tepsiyi kapat, hizmeti durdur (net stop bekler). }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  TrayStopped := True;
  RememberTraySessions;
  Run(ExpandConstant('{sys}\taskkill.exe'), '/F /IM apfs-tray.exe');
  Run(ExpandConstant('{sys}\net.exe'), 'stop {#ServiceName}');
  Run(ExpandConstant('{sys}\taskkill.exe'), '/F /IM apfs.exe');
  Result := '';
end;

{ Kip 2'de (1.9.6) setup, eski hizmetin bellekte devrettiği anahtar nesnesinin TEK tutucusudur (Apfs.Windows/KeyHandover.cs):
  setup çıkınca nesne yok olur. Yeni hizmet devri OnStart'ta okuyup "HandoverDone" = izdeki at= yazar; setup onu 250 ms'de bir, en çok
  30 sn bekler (1.9.5'te setup yeni hizmet okumadan çıkıyordu, parola yeniden soruluyordu). İşaret hiç gelmezse (yarıda kalan kurulumda
  açılan ESKİ hizmet yazmaz) 30 sn sonra çıkılır. Süre setup günlüğüne. }
procedure WaitForHandover;
var
  Value: String;
  Waited: Integer;
begin
  Waited := 0;
  while Waited < 30000 do
  begin
    if RegQueryStringValue(HKLM64, 'SOFTWARE\{#LegacyName}', 'HandoverDone', Value) and (Value = HandoverAt) then
    begin
      Log(Format('Key handover read by the new service after %d ms.', [Waited]));
      Exit;
    end;
    Sleep(250);
    Waited := Waited + 250;
  end;
  Log('Key handover not confirmed by the new service within 30 s; exiting.');
end;

{ Güncelleme kipinde, kurulum başarılı da olsa yarıda da kalsa: hizmet yeniden başlar (zaten çalışıyorsa net start zararsız,
  kod 2) ve tepsi kullanıcının kendi oturumunda (yükseltilmemiş) --updated ile yeniden açılır. Tepsi PrepareToInstall'da
  kapatılmadıysa (kurulum oraya varmadı) hiçbir şey yapılmaz: tepsi zaten açık.
  Kip 2 (1.9.5, hizmetin sessiz kurulumu): hizmet yine yeniden başlar (yarıda kalan kurulum onu kapalı bırakmasın; açılınca izden
  sürümün uygulanmadığını görüp bekletir), tepsi AÇILMAZ (SYSTEM oturumunda tepsi olmaz; tepsileri hizmet açar); izde at= varsa yeni
  hizmetin devri okuması beklenir (WaitForHandover). }
procedure DeinitializeSetup;
var
  Code: Integer;
begin
  if not ((UpdateMode or ServiceUpdateMode) and TrayStopped) then Exit;
  Run(ExpandConstant('{sys}\net.exe'), 'start {#ServiceName}');
  if ServiceUpdateMode and (HandoverAt <> '') then WaitForHandover;
  if UpdateMode then
    ExecAsOriginalUser(ExpandConstant('{app}\apfs-tray.exe'), '--updated', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

procedure InstallService;
var
  Sc, Bin: String;
  Code: Integer;
begin
  Sc := ExpandConstant('{sys}\sc.exe');
  Bin := '"\"' + ExpandConstant('{app}') + '\apfs-service.exe\""';
  if Run(Sc, 'query {#ServiceName}') = 0 then
    { Yükseltmede görünen ad da güncellenir (hizmet adı teknik kimlik, değişmez) }
    Run(Sc, 'config {#ServiceName} binPath= ' + Bin + ' start= auto DisplayName= "{#AppName}"')
  else
    Run(Sc, 'create {#ServiceName} binPath= ' + Bin + ' start= auto DisplayName= "{#AppName}"');
  Run(Sc, 'description {#ServiceName} "' + CustomMessage('ServiceDescription') + '"');
  { Beklenmedik çökmede 5 sn sonra yeniden başlat (install.ps1 ile aynı) }
  Run(Sc, 'failure {#ServiceName} reset= 86400 actions= restart/5000/restart/5000/restart/30000');
  Code := Run(ExpandConstant('{sys}\net.exe'), 'start {#ServiceName}');
  if (Code <> 0) and (Code <> 2) then
    SuppressibleMsgBox(FmtMessage(CustomMessage('ServiceFailed'), [IntToStr(Code)]), mbError, MB_OK, IDOK);
  Run(ExpandConstant('{app}\apfs.exe'), 'register');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep <> ssPostInstall then Exit;
  if NeedWinFsp and (WinFspState = 1) then
  begin
    { Yükseltme (yalnız kip 2): tutmazsa kutu YOK — ≥ 2.1 yerinde, Hashido çalışır; sonraki sessiz güncellemede yeniden denenir }
    if OtherWinFspVolumeMounted then
      Log('WinFsp upgrade skipped: another WinFsp volume is mounted (or fsptool failed); retried at the next update.')
    else
    begin
      Code := Run(ExpandConstant('{sys}\msiexec.exe'), '/i "' + ExpandConstant('{tmp}\{#WinFspMsi}') + '" /qn /norestart');
      Log(Format('WinFsp upgrade to {#WinFspVersion}: msiexec exit code %d.', [Code]));
      if Code = 3010 then RestartNeeded := True;
    end;
  end
  else if NeedWinFsp then
  begin
    WizardForm.StatusLabel.Caption := CustomMessage('InstallingWinFsp');
    Code := Run(ExpandConstant('{sys}\msiexec.exe'), '/i "' + ExpandConstant('{tmp}\{#WinFspMsi}') + '" /qn /norestart');
    if Code = 3010 then RestartNeeded := True
    else if Code <> 0 then
      SuppressibleMsgBox(FmtMessage(CustomMessage('WinFspFailed'), [IntToStr(Code)]), mbError, MB_OK, IDOK);
  end;
  WizardForm.StatusLabel.Caption := CustomMessage('InstallingService');
  InstallService;
end;

function NeedRestart: Boolean;
begin
  Result := RestartNeeded;
end;

// Rapor onayı (UserSettings.ReportsConsent): kalırsa yeniden kurulumda eski "evet" sorulmadan hizmete iletilirdi. Dil ve
// güncelleme bildirimi ayarları kalır; anahtar ancak boşaldıysa silinir.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  { İki ad da (1.9.2): taşıma yapılmadıysa onay eski anahtardadır }
  RegDeleteValue(HKCU, 'Software\{#DataDirName}', 'Reports');
  RegDeleteValue(HKCU, 'Software\{#DataDirName}', 'ReportsAsked');
  RegDeleteKeyIfEmpty(HKCU, 'Software\{#DataDirName}');
  RegDeleteValue(HKCU, 'Software\{#LegacyName}', 'Reports');
  RegDeleteKeyIfEmpty(HKCU, 'Software\{#LegacyName}');
  { Yarıda kalmış anahtar taşımasının geçici kopyası (Apfs.Windows/DataPaths.cs StagingSuffix) }
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\{#DataDirName}.tasiniyor');
  { Kurulumda yazılıp hizmetin okumadığı (yarıda kalmış kurulum) tepsi oturumları kaydı ve (1.9.5) sessiz güncellemenin izi }
  RegDeleteValue(HKLM, 'SOFTWARE\{#LegacyName}', 'UpdatePending');
  RegDeleteValue(HKLM64, 'SOFTWARE\{#LegacyName}', 'HandoverDone');
  RegDeleteValue(HKLM, 'SOFTWARE\{#LegacyName}', 'RestartTraySessions');
  RegDeleteKeyIfEmpty(HKLM, 'SOFTWARE\{#LegacyName}');
end;
