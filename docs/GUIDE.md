# Hashido

**Read & write APFS drives on Windows** · formerly *APFS for Windows*

<p align="left"><b>Full guide</b> · <a href="../README.md">README</a> · <a href="https://hashido.zorba.dev/guide/">Guide on the website</a> · <a href="../worker/PRIVACY.md">Privacy statement</a> · <a href="https://github.com/ErsinZorba/Hashido/releases/latest">Download</a></p>

**English** | [Türkçe](GUIDE.tr.md)

A lightweight, open-source tool that lets you open Mac-formatted **APFS** and **HFS+** disks on Windows 10 and 11 like any other drive.
Plug the disk in and within a few seconds it shows up in File Explorer with a drive letter; open and copy your files.

> **Read-only first.** Disks are always mounted read-only; the program never writes to a disk on its own. If you want to write to
> a disk, you allow it separately for that disk with its **Allow writing** button (experimental; see "Writing").
> The safety of your data comes first.

<p align="center"><img src="images/en/main.png" width="440" alt="Hashido main window with three Mac disks: Photos (read-only), Archive (encrypted, locked) and Projects (writable)"></p>

## What is supported
| | |
|---|---|
| Automatic mounting | A background service finds APFS and HFS+ disks and mounts them |
| Simple interface | A main window and a small panel in the notification area: disks, "Open", "Unlock", "Safely eject" |
| Multiple volumes | Each user volume gets its own drive letter; macOS internal volumes (Preboot, Recovery…) are hidden |
| HFS+ disks (read-only) | Disks in the Mac's earlier format, Mac OS Extended: journaled or not, case-sensitive or not (1.9.7) |
| Time Machine and snapshots (read-only) | Every backup under its date in a "Time Machine" folder on the drive (1.9.8) |
| Mac disk images (read-only) | `.dmg`, `.sparseimage` and `.sparsebundle` files, also password-protected, open as a drive (1.9.8) |
| Encrypted volumes (experimental) | The tray icon asks for the password (with its hint); it is saved only if you choose "Remember on this computer" |
| Compressed files | zlib, LZVN, LZFSE, LZBITMAP (macOS transparent compression) |
| Unicode names | Accented and non-Latin names; the Mac's NFD form; characters forbidden on Windows (`: ? *` …) |
| Large files | Over 4 GB, fragmented and sparse files |
| Damaged disks | The program does not crash; it tells you what happened in plain words; intact volumes still open |
| Recovering files | Copies the files that can still be read from a damaged disk to another disk, with a report (1.9.8) |
| 10 interface languages | English, Türkçe, Deutsch, Français, Español, Português (Brasil), Italiano, 日本語, 简体中文, 한국어 |

## Installation
Run `Hashido-Setup-1.9.9.exe` and follow the wizard (Next › Install › Finish). Windows 10/11 (64-bit) is all you need;
nothing else has to be installed: .NET comes with the program, and if the [WinFsp](https://winfsp.dev) driver is missing the wizard
installs it too. After installation, **Hashido** is in the Start menu and the tray icon starts automatically at every sign-in.
Setup also adds Hashido to the "Open with" list of `.dmg` and `.sparseimage` files; the program that opens them now does not change.

- **Processor:** x64 (Intel/AMD). On Windows 11 on ARM (ARM64) the program runs through Windows' built-in x64 emulation;
  there is no separate ARM64 package.
- **Program folder:** new installations go to `C:\Program Files\Hashido`. If you upgrade from version 1.3.0 or earlier
  (then called APFS for Windows), the program stays in its old folder, `C:\Program Files\APFS for Windows`.

To uninstall: **Settings › Apps › Installed apps › Hashido › Uninstall**. Uninstalling writes nothing to your disks;
the log (`C:\ProgramData\Hashido\log.txt`) is kept for you to inspect, and WinFsp is not removed. Unsent reports and
the list of sent ones (`C:\ProgramData\Hashido\reports`, `%LOCALAPPDATA%\Hashido\reports`; up to 1.9.1 these folders were named
`APFS for Windows`, and both names are cleaned) and your answer to the
automatic-reports question are deleted, so a reinstall asks again; passwords saved with "Remember on this computer" are
deleted for the account that uninstalls; downloaded updates (`C:\ProgramData\Hashido\updates`,
`%LOCALAPPDATA%\Hashido\updates`) are deleted too; your language, appearance, notification and update settings are kept.

## Usage
- **Main window** (Start menu, or "Open main window" in the tray menu): each attached Mac disk is listed with its name and
  **Safely eject** next to it; below it, one row per volume with its drive letter, a thin bar with the free space ("153 GB free of
  465 GB"; red when less than 10% is free) and one button: **Open** (opens it in File Explorer), **Unlock** if it is encrypted,
  **Details** if it could not be opened. "Open disk image…", "Scan again" and "Settings" are the icon buttons at the top. Closing the window does not
  close the program; the disks stay mounted and the program keeps running in the notification area. A Mac disk formatted as
  HFS+ (Mac OS Extended) opens the same way (1.9.7); its row says "Read-only · HFS+" and there is no **Allow writing** button for
  it. If the background service is not running, the window says so and, unless the service is disabled, offers **Start the service** (Windows asks for permission).
- **Tray panel**: left-click the Hashido icon (the red seal) next to the clock; the same actions in a small panel. The right-click
  menu has "Open main window", "safely eject" for each disk, "Scan again", "Open disk image…", "Recover files…", "Open log" and "Exit".
- **Appearance:** two designs, Windows 11 (Windows' own look and accent color; the default) and Hashido (paper and ink), each light
  or dark. Choose them under Settings (the gear icon) › Appearance; changing the design restarts the program, light and dark switch at once. With the
  theme set to "Match Windows" (the default), the program follows Windows' app mode (Settings › Personalization › Colors) and
  switches as soon as you change it.
- **Encrypted volumes:** **Unlock** asks, with its hint, for the password you set when you encrypted the disk on the Mac. The password is sent only to the
  local service and is saved only if you tick **Remember on this computer**: it is then kept in Windows Credential Manager for
  your Windows account on this computer, and the volume opens by itself when the disk is connected — after a Windows Hello check
  if Windows Hello is set up; without Windows Hello, anyone who signs in with your account can open it, and it opens by itself
  only while your session is the one in use on the screen. If the saved password no longer works (for example, it was changed on
  the Mac), it is not deleted and not tried again while the disk stays connected; you are asked for the password, and ticking
  **Remember on this computer** with the new one replaces it. A saved password never allows writing.
  **Settings › Remembered passwords › Forget** deletes it. Without it, the password is asked again after a restart.
  A volume encrypted by its Mac's own security chip (the internal disk of a Mac with T2 or Apple silicon) cannot be opened, because
  its key is not on the disk: no password is asked, and its row says why (1.9.4).
- **Updates:** the program checks for a new version when it starts, when its window opens and every few hours. When one is out,
  an **Install update** button appears at the top of the main window; otherwise "Hashido is up to date" is shown next to the
  language button (1.9.5). Updates install by themselves in the background, without a permission prompt: the Hashido service
  downloads the new setup, installs it only if it carries the developer's signature, and never interrupts you (not while a
  disk is open for writing, a file on a Mac disk is open, a disk image is open, files are being recovered, `apfs extract` or
  `apfs mount` is running, or a Hashido window is in use). **Install update** installs it right away: the update is downloaded
  first, then the disks are safely ejected, and if it is not installed they are mounted again. While files are being recovered,
  `apfs extract` or `apfs mount` is running or another user has a disk image open, the button does not install it either and
  says why (1.9.9).
  When setup finishes, plug the external disk back in (Windows does not bring back an ejected disk by itself).
  If the service cannot install it (for example, it cannot reach GitHub), the program downloads the update itself and Windows
  asks for your permission once, as in earlier versions. Settings › Updates turns automatic installation off (then you are
  only notified; only an administrator can change this, because it applies to the whole computer).
- **Notifications:** Settings › Notifications (click it to see the choices) decides which messages appear next to the clock:
  **All notifications** (the default); **Only important notifications** (warnings and the results of what you start yourself,
  such as "You can unplug the cable now" after **Safely eject**; not "mounted as E:" when a disk is connected); or **Turn off
  notifications completely** (not even warnings or the results of what you start; only if Windows is going to ask permission
  to install an update, the notice just before it remains). Everything is still written to the log. Windows (password, confirmation and
  error windows) are not notifications and always open.
- **When something goes wrong:** if you have not allowed automatic reports, a window can ask whether to report the problem, for
  example when a disk could not be opened, the latest changes could not be saved, or Hashido crashed (1.9.9). **Show the report** shows
  exactly what would be sent; it is sent only if you choose **Report the problem**. Problems that happen at about the same time are asked about in one window. The same problem is asked about once per version,
  and a window that opens by itself comes at most once a day (except after a crash or when changes could not be saved). Settings ›
  Automatic reports turns the question off. If the Hashido program in the notification area crashes, it starts again by itself (at most
  once in 10 minutes); your disks stay mounted, but an open disk image closes and has to be opened again.

<p align="center"><img src="images/en/designs.png" width="720" alt="The main window in the Windows 11 design (top) and the Hashido design (bottom), light and dark"></p>
<p align="center"><img src="images/en/password.png" width="400" alt="Password window for the encrypted volume Archive, with its hint"></p>

## Time Machine and snapshots
When you connect an APFS Time Machine disk, its drive has a folder named `Time Machine` with one folder per backup, named by its date and time
(for example `2026-12-21 10.30`; 1.9.8). Open a date to see the Mac as it was then, and copy the files you need. The row
of the volume shows how many backups there are ("Read-only · 24 backups"); clicking the number opens the folder.

- An encrypted backup disk is opened with its password first (**Unlock**), like any other encrypted volume.
- Other volumes can have snapshots too, for example the ones macOS keeps on a Mac's own startup disk. There the folder (`Time Machine`, or
  `Snapshots` if none of them belongs to Time Machine) is not listed on the drive, so that copying the whole drive does not copy the same
  files many times; the number in the row opens it.
- Copying a whole backup drive copies every date in full and can need many times the space the disk uses. Copy the folders you need instead.
- Older Time Machine disks in HFS+ format keep their backups as ordinary folders under `Backups.backupdb`; those open as before.

## Disk images (.dmg, .sparseimage, .sparsebundle)
Hashido opens the Mac's disk image files as a read-only drive (1.9.8). There are several ways to open one:
- the **Open disk image…** icon at the top of the main window: "Image file" for `.dmg` and `.sparseimage`, "Bundle folder" for
  `.sparsebundle` (on Windows a bundle is an ordinary folder),
- dragging the file or the bundle folder onto the main window,
- **Open disk image…** in the tray menu,
- **Open with › Hashido** in File Explorer, for `.dmg` and `.sparseimage` files.

The image appears under the disks with its volumes and a drive letter (M: if it is free); **Eject** closes it. If the image is protected with a
password, Hashido asks for it; this password is never saved. The image file itself is never changed.

- An image opens under your own Windows account, not in the background service, and only you, administrators and Windows itself can reach its
  drive. It closes when you exit Hashido.
- If the image was downloaded from the internet, the files you copy out of it carry the same mark, so Windows warns you before running them.
- The image can be on a network drive, for example a Time Machine backup kept there as a `.sparsebundle`. If the Mac changes it while it is open, its drive closes and opens
  again with the new contents once the changes stop.
- If the image is on a Mac disk, **Safely eject** for that disk closes the image first.

## Recovering files from a damaged disk
If a Mac disk does not open or some of its files cannot be read, **Recover files…** copies what can still be read to another disk (1.9.8). Hashido
never writes to the damaged disk. You find it in the **Details** of a damaged volume that could not be opened, under a disk whose volumes
could not be found, in **Settings › Damaged disk** and in the tray menu.

1. Choose the damaged disk and a folder on **another** disk, then click **Start**. Hashido refuses a folder on the damaged disk itself, because
   writing there would overwrite the files you want back.
2. If some records of the disk could not be read, Hashido offers to **scan the whole disk** and says about how long it takes. The scan can find
   more files.
3. The files are copied to a new folder named `Hashido recovery` with the date. When it is done you see the totals and can open the folder and
   the report (`Hashido recovery report.txt`).

The report counts the files separately:
- **Read completely:** every part of the file was read, from the disk's newest records.
- **Incomplete:** some parts could not be read; they are filled with zeros and "(incomplete)" is added to the file's name.
- **From old records:** the newest record of the file is lost and an earlier one was used. These files are in the "Old records" folder; they may
  be outdated or contain parts of other files.
- Files that could not be read at all are not copied; the report lists them.
- A Mac file can also have a second, Mac-specific part (resource fork). When the content of a file is only in that part (old fonts, for example), it is
  saved next to the file as a separate file whose name starts with "._". To use them on a Mac, copy both files together to a drive formatted as exFAT or
  FAT32 and open that drive on the Mac; from an NTFS disk the Mac does not join them. For other files this extra data is not copied; the report names them.

"Read completely" does not mean the content is correct: Mac disks keep no mark that verifies file content. Open and check your important files.

- Recovery does **not** bring back deleted files, and it copies the current state of the disk, not the earlier dates in Time Machine.
- If the disk clicks or keeps disconnecting, stop: every further read can damage it more. Take it to a data recovery specialist.
- An encrypted volume needs its password here too, unless it is already unlocked.
- While files are being recovered the volumes that could be read have temporary drive letters, the computer does not go to sleep by itself and updates wait. You can close the window
  and let it go on in the background; a notification tells you when it is finished.

## Language
The program starts in the Windows display language (English, Turkish, German, French, Spanish, Brazilian Portuguese, Italian,
Japanese, Simplified Chinese, Korean; English for any other language). To change it, click the language button at the bottom of
the main window (it shows the name of the current language) and pick one from the list; the program restarts in that language.
"Windows language" follows the Windows language again. Log details and the command line are in English and Turkish only (English
for the other languages).

The translations other than English and Turkish have not been reviewed by native speakers. If you see a wrong or unclear
translation, please report it in [Issues](https://github.com/ErsinZorba/Hashido/issues) (language, the text on screen and
the correct wording).

## Writing (experimental)
Click the disk's **Allow writing** button and confirm the warning. The program first checks the whole disk; if everything is in
order, the drive is mounted again as **writable** ("writable (experimental)" under the volume). You can now copy files, create
folders, rename, delete, and edit and save files in File Explorer. **Back to read-only** saves the changes and mounts the disk
read-only again.

<p align="center"><img src="images/en/write.png" width="440" alt="Allow writing to this disk? confirmation with the experimental-feature warnings"></p>

- **Make a backup first.** Writing is new; keep a copy of your important files.
- **Always use "Safely eject" before unplugging the disk or connecting it to a Mac.** Changes are saved every few seconds;
  Safely eject saves the latest changes too and marks the disk as "cleanly unmounted".
- If writing is interrupted (cable pulled, power cut), the disk opens in its previously saved state; your Mac disk is not damaged.
  The changes of the last few seconds may be lost. (Some USB enclosures ignore the "flush to disk" command; then the lost period
  can be a little longer, and the disk still opens in its previous intact state.)
- Which disks can be opened for writing (HFS+ disks can only be read for now): APFS partitions, **unencrypted** or **password-encrypted** on the Mac
  ("APFS (Encrypted)" in Disk Utility; 1.2.0). On an encrypted volume first **Unlock**, then **Allow writing**: files are written to
  the disk encrypted. The password is not asked again when allowing writing or on "Back to read-only" (the key is kept only in
  memory; it is erased when the disk is removed or the service stops, and is never saved anywhere; when the service installs
  an update, the key is handed to the new version in memory, without being written to disk, so an unlocked volume stays open).
- On a disk with more than one APFS partition (e.g. a USB stick partitioned on a Mac) the volumes of each partition are grouped
  together, with that partition's own **Allow writing** button below them and the volume names shown faintly above the button;
  allowing writing on one partition does not touch the others.
- A partition with several volumes (e.g. an unencrypted and an encrypted volume side by side; 1.7.0) is opened for writing as a
  whole: every volume that is open is written. A locked encrypted volume in it stays locked and untouched; to write to it too,
  first **Unlock** it, then **Allow writing**. While writing is allowed, a locked volume cannot be unlocked: first choose
  **Back to read-only**.
- These stay read-only, and the reason is shown under the volume: volumes whose macOS encryption has not finished or was changed later, volumes encrypted
  by hardware (T2/Apple Silicon) or with per-file keys, disks with snapshots (e.g. Time Machine; they can be read), macOS system/backup volumes, Fusion
  Drive, volumes with a quota (and, in a partition with several volumes, a reserved size), and disks whose internal structure shows
  an inconsistency. One such volume keeps its whole partition read-only.
- Files created with "Duplicate" on the Mac (clones) and files macOS stores compressed (mostly application and system files) can
  be edited since 1.9.4: on the first change a clone gets its own copy (the other copy stays as it was), and a compressed file is
  stored uncompressed from then on. A file compressed with LZBITMAP or an unsupported method, one larger than 4 GiB uncompressed, and one
  whose content is only in the cloud stay read-only: when you try to save over such a file, Windows says "access denied" (edit a copy).
- Files deleted in File Explorer go to the Windows Recycle Bin (1.9.4), which keeps them in a hidden folder on the disk. You can
  turn this off in **Settings › Writable disks**; then deleting is permanent and Windows asks "permanently delete?" (as on a USB
  stick). A file larger than the Recycle Bin's size is deleted permanently, as on any drive.
- Files created from Windows have an "unknown" owner on the Mac (every user can open them); files are 0644, folders 0755.
  Small alternate data streams (up to 3,804 bytes, such as the "downloaded from the internet" mark `Zone.Identifier`) and the
  read-only and system attributes are stored as extended attributes (1.9.4); on the Mac they are ordinary extended attributes.
  Windows access lists (ACLs), the archive attribute and larger streams are not stored, nor are streams whose name
  is reserved for macOS (`com.apple.…`, found on files a Mac copied to the PC over the network) or cannot be a stream name on the
  Mac disk: the file is still copied, without that stream. On a read-only drive, extended attributes of Mac apps (such as
  `com.dropbox.attrs`) are not shown as streams.

## Ejecting a disk
Click **Safely eject** next to the disk's name in the main window (in the tray panel: the eject icon). The volumes are unmounted, Windows ejects the disk and
the notification "You can unplug the cable now" appears. If a file on the disk is being read, written or copied at that moment, the program asks
first: "A copy seems to be in progress" → **Cancel** (the copy goes on) or **Eject anyway** (the copy is cut short). A file that is
only left open read-only (for example in a document window or a paused player) and has not been read for about 10 seconds does not stop
ejecting. If Windows refuses to eject the disk because another program still has it open (for example a file on another partition of the
same disk), the program tries again for a moment, then says so and mounts the volumes again.
File Explorer does not show "Eject" in the drive's right-click menu (WinFsp drives appear to Windows as virtual drives). Unplugging a
read-only disk directly does not harm it; only a copy in progress is cut short. Unplugging a writable disk directly does not corrupt
it either (it opens in its previously saved state), but the latest changes may be lost: use Safely eject first.

If the disk is reformatted by another program (Rufus, Disk Management…) while it is attached, its drive is removed within
15 seconds at most. If the disk was open for writing, the latest unsaved changes are not written, so as not to damage the new content.

## How it works
- A user-mode file system running on **WinFsp**. No kernel driver was written; even if something goes wrong, the system does not crash.
- The APFS reader was written from scratch in C#, based on Apple's *Apple File System Reference*; the HFS+ reader likewise, based on
  Apple's Technical Note TN1150, *HFS Plus Volume Format*.
- When mounted read-only, the disk is opened at the operating system level **with read permission only**; in addition the volume is
  reported to Windows as read-only and every modifying operation is refused. Code that can write to a disk can only run with the
  permission granted by the write gate (a full check).
- Writing follows APFS's own safety scheme: no saved structure is changed in place; changes are written to new blocks and at the
  very end a single "checkpoint" marker is advanced (with two separate "flush to disk" steps). If writing is interrupted, the disk
  opens with the previous checkpoint.
- Every APFS structure on the disk is verified with its checksum (HFS+ structures carry no checksums; they are checked for
  consistency). When a damaged structure is found, the program does not crash; it tells you what happened in plain words.
- If an HFS+ disk was unplugged from the Mac without ejecting, its last changes may still be waiting in the disk's journal. Hashido
  applies them in memory only, while reading; nothing is written to the disk.
- Disk images are opened by a separate `apfs` process under your own account, one for each image; the background service
  never reads image files. Recovery reads the disk with read permission only, and the copying is done under your account.
- Components: `apfs-service` (LocalSystem service: finds and mounts disks), `apfs-tray` (main window, tray icon and panel, password
  window, notifications), `apfs` (command-line tool; also opens disk images for the tray program).
- WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos — <https://github.com/winfsp/winfsp>. The setup wizard
  contains WinFsp's unmodified official installer package (GPLv3 + FLOSS exception; see `THIRD_PARTY_NOTICES.md`).

## Command line
```
apfs info <source> [--fingerprint]     Disk and volume information
apfs ls <source> [path] [-r] [--hash]  Folder contents
apfs extract <source> <path> <target>  Copy a file to Windows
apfs check <source>                    Read-only self-check: walks the whole tree, reads the start and end of every file, compares counters
apfs check <source> --full [--gizle]   Full structural check: owner of every block, free-space records, reference counts (read-only); --gizle hides names
apfs check <source> --gate             The write gate's decision for this disk and its reasons (read-only)
apfs dump <source> [path]              Development: internal structure dump (with a path, that file's raw records)
apfs mount <source> [X:]               Manual mount (Ctrl+C unmounts); --all for internal volumes
apfs recover <source> <folder>         Copies the readable files of a damaged disk to a folder on another disk; --deep scans the whole partition
```
`<source>`: a disk image (`.dmg`, `.sparseimage`, `.sparsebundle` or a raw image) or `\\.\PhysicalDriveN` (requires administrator). For
encrypted volumes and images `--password-prompt`. `--partition N` and `--volume N` choose one partition or volume (`info` always shows all volumes). `info` also lists the snapshots
(Time Machine backups) of a volume; `ls`, `extract` and `mount` open one with `--snapshot <name or number>`.
`check` and `dump` work on APFS only; the other commands also read HFS+.
After installation the tool is not added to PATH; run it with its full path: `& "C:\Program Files\Hashido\apfs.exe" info \\.\PhysicalDrive2`
(after an upgrade from 1.3.0 or earlier: `C:\Program Files\APFS for Windows\apfs.exe`).

## File names
- All Unicode names are supported. The Mac storing names in a different Unicode form (NFD) is not a problem.
- On case-insensitive Mac volumes (the default) behaviour is the same as on Windows. Turkish "ı" and "i" are different letters, as on the Mac.
- On a case-sensitive Mac volume two names that differ only in case (`Report.txt`, `report.txt`) cannot both exist on Windows:
  one keeps its name, the other is shown with `~2` added (`report~2.txt`) and is read-only on a writable drive; the names on the
  Mac do not change. On a writable drive, creating `report.txt` next to `Report.txt` is refused, as on Windows.
- Characters valid on the Mac but forbidden on Windows (`: * ? " < > | \`, trailing dot and space) are mapped to special characters
  with the standard mapping (SFM) used by Windows and macOS file sharing. They appear in File Explorer, open and can be copied.
- Names reserved by Windows are ordinary file names on the Mac: `NUL` on every Windows, and on older versions also `CON`, `AUX`,
  `COM1`, `aux.txt` and the like. A name your Windows cannot open is shown with an underscore after the reserved name (`NUL_`,
  `aux_.txt`) so that the file opens and can be copied; on a writable drive such a file is read-only (a folder with such a name:
  the folder and everything in it).

## Compressed files
macOS stores many files transparently compressed. These files look and open normally on Windows too; their sizes are shown
uncompressed. A file compressed with an unknown method appears in the list, gives a "The request is not supported" error when opened,
and the reason is written to the log. The same goes for a file whose content is not on the disk, only in the cloud (for example iCloud
Drive): download it on the Mac first.

## Not supported
Writing to a locked encrypted volume; changing the password of an encrypted volume, encrypting/decrypting;
repair, formatting; bringing back deleted files; Fusion Drive; the sealed macOS system volume; writing to HFS+ disks, encrypted HFS+
volumes, the older HFS format used before 1998; hardware encryption of Apple Silicon/T2 internal disks. Disk images: writing to them, ASIF images
(new in macOS 26), the newer `.sparsebundle` format, images split into several files (`.dmgpart`), images that open with a certificate and
images from very old Mac OS X versions.

## Code signing
Releases are not code-signed yet, so Windows shows a SmartScreen warning ("Windows protected your PC") when you run the setup. An application to
[SignPath Foundation](https://signpath.org/)'s free code signing program for open-source projects is planned. Until then you can check your
download against the SHA-256 published with each release on the [Releases](https://github.com/ErsinZorba/Hashido/releases) page.

## Building from source
```
powershell -File tools\build-installer.ps1   # setup wizard: publish\Hashido-Setup-<version>.exe
```
Needs the .NET 10 SDK, Inno Setup 6 (`winget install --id JRSoftware.InnoSetup -e`) and WinFsp's official
`winfsp-2.2.26323.msi` package under `installer\redist\` (not added to git; the script checks its signature). For the program folder
only (`publish\APFS for Windows\`), `tools\build-release.ps1`. The programs are in `src` (`Apfs.Core` reader, `Apfs.Mount`
WinFsp drive, `Apfs.Windows`, `Apfs.Service`, `Apfs.Tray`, `Apfs.Cli`); interface texts are in `src/Apfs.Core/Resources` and
`src/Apfs.Windows/Resources` (`User.<language>.resx`; technical texts `Tech.resx` in English and Turkish only).
Reading and writing are tested against independent referees (7-Zip, Linux's APFS tools apfsprogs and linux-apfs-rw, and macOS's
own First Aid), and HFS+ reading against disks written by macOS and by Linux; the tests and development tools are not part of this repository.

## The name
Hashido (橋戸) is Japanese for "bridge gate", a real family and place name: a gate between your Mac disk and Windows.
It also carries "hash": every structure on an APFS disk has a checksum, and the program verifies these checksums and the
name hashes so that every byte arrives intact. Up to version 1.3.0 the program was called APFS for Windows; some technical
names that you never see (the service, the program folder of upgraded installations) keep the old name so that upgrades work.
The data folders and the settings key took the new name in version 1.9.2.

## Supporting the project
Hashido is free and has no ads. If it helps you, you can support its development through
[GitHub Sponsors](https://github.com/sponsors/ErsinZorba): **Settings › Support the developer › Become a sponsor** opens that page
in your browser (the program itself sends nothing). After you have used the program for a while, the main window shows this
once as a quiet line under the disks; closing it or clicking it hides it for good.

## License
Copyright (C) 2026 Ersin Zorba. GNU General Public License version 3 (version 3 only; `GPL-3.0-only`), text in [LICENSE](../LICENSE).
For third-party components see [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).

This is a single-developer project; outside contributions (pull requests) are not accepted. Issues can be used for bug reports.
