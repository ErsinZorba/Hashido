# Hashido

**Read & write APFS drives on Windows** · formerly *APFS for Windows*

<p align="left"><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><b>Download for Windows</b></a> · <a href="https://hashido.zorba.dev">Website</a><br><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><img src="https://img.shields.io/github/v/release/ErsinZorba/Hashido?label=release" alt="Latest release"></a> <a href="https://github.com/ErsinZorba/Hashido/releases"><img src="https://img.shields.io/github/downloads/ErsinZorba/Hashido/total" alt="Total downloads"></a> <a href="LICENSE"><img src="https://img.shields.io/github/license/ErsinZorba/Hashido" alt="License"></a></p>

**English** | [Türkçe](README.tr.md)

A lightweight, open-source tool that lets you open Mac-formatted **APFS** disks on Windows 10 and 11 like any other drive.
Plug the disk in and within a few seconds it shows up in File Explorer with a drive letter; open and copy your files.

> **Read-only first.** Disks are always mounted read-only; the program never writes to a disk on its own. If you want to write to
> a disk, you allow it separately for that disk with its **Allow writing** button (experimental; see "Writing").
> The safety of your data comes first.

<p align="center"><img src="docs/images/en/main.png" width="440" alt="Hashido main window with three Mac disks: Photos (read-only), Archive (encrypted, locked) and Projects (writable)"></p>

## What is supported
| | |
|---|---|
| Automatic mounting | A background service finds APFS disks and mounts them |
| Simple interface | A main window and a small panel in the notification area: disks, "Open", "Unlock", "Safely eject" |
| Multiple volumes | Each user volume gets its own drive letter; macOS internal volumes (Preboot, Recovery…) are hidden |
| Encrypted volumes (experimental) | The tray icon asks for the password (with its hint); it is saved only if you choose "Remember on this computer" |
| Compressed files | zlib, LZVN, LZFSE (macOS transparent compression) |
| Unicode names | Accented and non-Latin names; the Mac's NFD form; characters forbidden on Windows (`: ? *` …) |
| Large files | Over 4 GB, fragmented and sparse files |
| Damaged disks | The program does not crash; it tells you what happened in plain words; intact volumes still open |
| 10 interface languages | English, Türkçe, Deutsch, Français, Español, Português (Brasil), Italiano, 日本語, 简体中文, 한국어 |

## Installation
Run `Hashido-Setup-1.9.6.exe` and follow the wizard (Next › Install › Finish). Windows 10/11 (64-bit) is all you need;
nothing else has to be installed: .NET comes with the program, and if the [WinFsp](https://winfsp.dev) driver is missing the wizard
installs it too. After installation, **Hashido** is in the Start menu and the tray icon starts automatically at every sign-in.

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
  **Details** if it could not be opened. "Scan again" and "Settings" are the icon buttons at the top. Closing the window does not
  close the program; the disks stay mounted and the program keeps running in the notification area. A Mac disk formatted as
  HFS+ (Mac OS Extended) is listed with a line saying it is not APFS; it is not opened. If the background service is not
  running, the window says so and, unless the service is disabled, offers **Start the service** (Windows asks for permission).
- **Tray panel**: left-click the Hashido icon (the red seal) next to the clock; the same actions in a small panel. The right-click
  menu has "Open main window", "safely eject" for each disk, "Scan again", "Open log" and "Exit".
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
  disk is open for writing, a file on a Mac disk is open or a Hashido window is in use). **Install update** installs it right
  away: the update is downloaded first, then the disks are safely ejected, and if it is not installed they are mounted again.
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

<p align="center"><img src="docs/images/en/designs.png" width="720" alt="The main window in the Windows 11 design (top) and the Hashido design (bottom), light and dark"></p>
<p align="center"><img src="docs/images/en/password.png" width="400" alt="Password window for the encrypted volume Archive, with its hint"></p>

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

<p align="center"><img src="docs/images/en/write.png" width="440" alt="Allow writing to this disk? confirmation with the experimental-feature warnings"></p>

- **Make a backup first.** Writing is new; keep a copy of your important files.
- **Always use "Safely eject" before unplugging the disk or connecting it to a Mac.** Changes are saved every few seconds;
  Safely eject saves the latest changes too and marks the disk as "cleanly unmounted".
- If writing is interrupted (cable pulled, power cut), the disk opens in its previously saved state; your Mac disk is not damaged.
  The changes of the last few seconds may be lost. (Some USB enclosures ignore the "flush to disk" command; then the lost period
  can be a little longer, and the disk still opens in its previous intact state.)
- Which disks can be opened for writing: APFS partitions, **unencrypted** or **password-encrypted** on the Mac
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
  by hardware (T2/Apple Silicon) or with per-file keys, disks with snapshots (e.g. Time Machine), macOS system/backup volumes, Fusion
  Drive, volumes with a quota (and, in a partition with several volumes, a reserved size), and disks whose internal structure shows
  an inconsistency. One such volume keeps its whole partition read-only.
- A file or folder given a very long name on the Mac (over 255 bytes as the Mac stores it: more than 255 Latin letters or
  85 Chinese characters) can be opened and copied, but stays read-only on a writable drive (a folder: with everything in it); the rest of the disk can be
  written.
- Files created with "Duplicate" on the Mac (clones) and files macOS stores compressed (mostly application and system files) can
  be edited since 1.9.4: on the first change a clone gets its own copy (the other copy stays as it was), and a compressed file is
  stored uncompressed from then on. A file compressed with an unsupported method, or larger than 4 GiB uncompressed, stays
  read-only: when you try to save over it, Windows says "access denied" (edit a copy).
- Files deleted in File Explorer go to the Windows Recycle Bin (1.9.4), which keeps them in a hidden folder on the disk. You can
  turn this off in **Settings › Writable disks**; then deleting is permanent and Windows asks "permanently delete?" (as on a USB
  stick). A file larger than the Recycle Bin's size is deleted permanently, as on any drive.
- Files created from Windows have an "unknown" owner on the Mac (every user can open them); files are 0644, folders 0755.
  Small alternate data streams (up to 3,804 bytes, such as the "downloaded from the internet" mark `Zone.Identifier`) and the
  read-only and system attributes are stored as extended attributes (1.9.4); on the Mac they are ordinary extended attributes.
  Windows access lists (ACLs), the archive attribute and larger streams are not stored: a file with a larger stream is still
  copied, without that stream. On a read-only drive, extended attributes of Mac apps (such as `com.dropbox.attrs`) are not shown
  as streams.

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

If the disk is reformatted by another program (Rufus, Disk Management…) while it is attached, the APFS drive is removed within
15 seconds at most. If the disk was open for writing, the latest unsaved changes are not written, so as not to damage the new content.

## How it works
- A user-mode file system running on **WinFsp**. No kernel driver was written; even if something goes wrong, the system does not crash.
- The APFS reader was written from scratch in C#, based on Apple's *Apple File System Reference*.
- When mounted read-only, the disk is opened at the operating system level **with read permission only**; in addition the volume is
  reported to Windows as read-only and every modifying operation is refused. Code that can write to a disk can only run with the
  permission granted by the write gate (a full check).
- Writing follows APFS's own safety scheme: no saved structure is changed in place; changes are written to new blocks and at the
  very end a single "checkpoint" marker is advanced (with two separate "flush to disk" steps). If writing is interrupted, the disk
  opens with the previous checkpoint.
- Every structure on the disk is verified with its checksum. When a damaged structure is found, the program does not crash; it tells
  you what happened in plain words.
- Components: `apfs-service` (LocalSystem service: finds and mounts disks), `apfs-tray` (main window, tray icon and panel, password
  window, notifications), `apfs` (command-line tool).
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
```
`<source>`: a disk image file or `\\.\PhysicalDriveN` (requires administrator). For encrypted volumes `--password-prompt`.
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
uncompressed. A file compressed with an unsupported method (e.g. LZBITMAP) appears in the list, gives a "The request is not
supported" error when opened, and the reason is written to the log.

## Not supported
Writing to a locked encrypted volume; changing the password of an encrypted volume, encrypting/decrypting;
repair, formatting; snapshots and the Time Machine structure; Fusion Drive; the sealed macOS system volume; DMG/sparsebundle files;
HFS+ (such a disk is listed, but not opened); hardware encryption of Apple Silicon/T2 internal disks.

## Privacy
Last updated: 2026-12-11. This statement is binding in English; translations are for information only. The same text is in [worker/PRIVACY.md](worker/PRIVACY.md) and on the [website](https://hashido.zorba.dev/privacy/).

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
permission was not given, a Mac disk was attached, or GitHub did not answer) and whether you, the program or its service started
it; the version being installed is not sent as a separate
field (like every report, it carries only the program's own version). The exact list of allowed fields is [`worker/schema.json`](worker/schema.json); the program and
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

## Code signing
Releases are not code-signed yet, so Windows shows a SmartScreen warning ("Windows protected your PC") when you run the setup. An application to
[SignPath Foundation](https://signpath.org/)'s free code signing program for open-source projects is planned. Until then you can check your
download against the SHA-256 published with each release on the [Releases](https://github.com/ErsinZorba/Hashido/releases) page.

## Building from source
```
powershell -File tools\build-installer.ps1   # setup wizard: publish\Hashido-Setup-<version>.exe
```
Needs the .NET 10 SDK, Inno Setup 6 (`winget install --id JRSoftware.InnoSetup -e`) and WinFsp's official
`winfsp-2.1.25156.msi` package under `installer\redist\` (not added to git; the script checks its signature). For the program folder
only (`publish\APFS for Windows\`), `tools\build-release.ps1`. The programs are in `src` (`Apfs.Core` reader, `Apfs.Mount`
WinFsp drive, `Apfs.Windows`, `Apfs.Service`, `Apfs.Tray`, `Apfs.Cli`); interface texts are in `src/Apfs.Core/Resources` and
`src/Apfs.Windows/Resources` (`User.<language>.resx`; technical texts `Tech.resx` in English and Turkish only).
Reading and writing are tested against independent referees (7-Zip, Linux's APFS tools apfsprogs and linux-apfs-rw, and macOS's
own First Aid); the tests and development tools are not part of this repository.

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
Copyright (C) 2026 Ersin Zorba. GNU General Public License version 3 (version 3 only; `GPL-3.0-only`), text in [LICENSE](LICENSE).
For third-party components see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

This is a single-developer project; outside contributions (pull requests) are not accepted. Issues can be used for bug reports.
