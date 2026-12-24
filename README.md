<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/en/banner-dark.png">
  <img src="docs/images/en/banner-light.png" width="100%" alt="Hashido: read and write APFS drives on Windows. The Hashido window lists a Mac disk mounted as drive E:, File Explorer shows it next to the local disk">
</picture>

<p align="center"><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><b>Download for Windows</b></a> · <a href="https://hashido.zorba.dev">Website</a><br><a href="https://github.com/ErsinZorba/Hashido/releases/latest"><img src="https://img.shields.io/github/v/release/ErsinZorba/Hashido?label=release" alt="Latest release"></a> <a href="https://github.com/ErsinZorba/Hashido/releases"><img src="https://img.shields.io/github/downloads/ErsinZorba/Hashido/total" alt="Total downloads"></a> <a href="LICENSE"><img src="https://img.shields.io/github/license/ErsinZorba/Hashido" alt="License"></a></p>

**English** | [Türkçe](README.tr.md)

Hashido is a lightweight, open-source tool that lets you open Mac-formatted **APFS** and **HFS+** disks on Windows 10 and 11 like
any other drive. Plug the disk in and within a few seconds it shows up in File Explorer with a drive letter; open and copy your files.

> [!NOTE]
> **Read-only first.** Disks are always mounted read-only; the program never writes to a disk on its own. Writing is
> experimental, and you allow it separately for each disk with its **Allow writing** button.

<p align="center"><img src="docs/images/en/main.png" width="211" alt="Hashido main window with three Mac disks: Photos (read-only), Archive (encrypted, locked) and Projects (writable)"> <img src="docs/images/en/write.png" width="289" alt="Allow writing to this disk? confirmation with the experimental-feature warnings"> <img src="docs/images/en/password.png" width="300" alt="Password window for the encrypted volume Archive, with its hint"></p>

## Features
- **Automatic mounting:** a background service finds Mac disks; each user volume gets its own drive letter, and macOS internal
  volumes (Preboot, Recovery…) are hidden.
- **Older Mac disks too:** disks in the Mac's earlier format, HFS+ (Mac OS Extended), open read-only.
- **Time Machine:** an APFS backup disk shows a "Time Machine" folder with every backup under its date; copy an earlier version of a file from it.
- **Mac disk images:** `.dmg`, `.sparseimage` and `.sparsebundle` files open as a read-only drive, with their password if they have one.
- **Encrypted volumes (experimental):** **Unlock** asks for the password with its hint; it is saved only if you choose
  **Remember on this computer** (Windows Credential Manager, with a Windows Hello check if it is set up).
- **Mac files as they are:** macOS compressed files (zlib, LZVN, LZFSE, LZBITMAP), accented and non-Latin names, characters forbidden on
  Windows, files over 4 GB, several volumes on one disk.
- **Writing to APFS (experimental):** after a full check of the disk you can copy, create, rename, delete and edit files in File Explorer;
  deleted files go to the Recycle Bin.
- **Damaged disks:** the program does not crash; it tells you what happened in plain words, and intact volumes still open.
  **Recover files…** copies what can still be read to another disk and gives you a report.
- **Quiet updates:** new versions install in the background, only when they carry the developer's signature and never while
  a disk is open for writing or a file on a Mac disk is in use.
- **Looks at home:** Windows 11's own look, light and dark, in 10 languages.

What it does not do yet (writing to HFS+, repairing or formatting disks and more):
[Not supported](https://github.com/ErsinZorba/Hashido/blob/main/docs/GUIDE.md#not-supported).

## Download and install
Download the setup (`Hashido-Setup-<version>.exe`) from the [latest release](https://github.com/ErsinZorba/Hashido/releases/latest)
and follow the wizard. Windows 10/11 (64-bit) is all you need: .NET comes with the program, and if the
[WinFsp](https://winfsp.dev) driver is missing the wizard installs it too. On Windows 11 on ARM the program runs through Windows'
built-in x64 emulation.

Releases are not code-signed yet, so Windows shows a SmartScreen warning ("Windows protected your PC") when you run the setup.
You can check your download against the SHA-256 published with each release.

## Quick start
1. **Plug in your Mac disk.** Within a few seconds each volume appears in File Explorer with its own drive letter.
2. **Open your files** in File Explorer, or with **Open** in the Hashido window (Start menu › Hashido, or the red seal next to the
   clock).
3. **Click Safely eject** before you unplug the disk.

To write to an APFS disk, click its **Allow writing** button: the program checks the whole disk first, then mounts it writable;
**Back to read-only** saves the changes. Make a backup of your important files first.

## Documentation
- **[Full guide](https://github.com/ErsinZorba/Hashido/blob/main/docs/GUIDE.md)**: installation and uninstalling, usage,
  encrypted volumes, writing, ejecting, file names, command line, building from source. Also on the
  [website](https://hashido.zorba.dev/guide/).
- **[Frequently asked questions](https://hashido.zorba.dev/#faq)** on the website.
- **What changed:** [Releases](https://github.com/ErsinZorba/Hashido/releases) and the website's
  [changelog](https://hashido.zorba.dev/changelog/).

## Privacy
- **No reports are sent until you say yes.** After you first connect a Mac disk, the program asks whether it may
  send anonymous reports automatically. You can change your choice at any time in **Settings**; turning automatic reports off also
  deletes those on your computer that have not been sent yet. On a computer with several Windows accounts, a "No" from any account
  that used the program in the last 30 days stops them for every account.
- **If automatic reports are off and something goes wrong** (the program crashes, a disk cannot be opened, changes cannot be saved…),
  a window can ask whether to report the problem. It shows the report, and nothing is sent unless you choose
  **Report the problem**. You can turn this question off in **Settings**.
- **What is sent:** errors, crashes and successful operations, with technical details only (program and Windows version, the
  operation, its result and error code, rough disk details). **Never sent:** file, folder, volume or disk names, file contents,
  identifiers, passwords, keys or password hints, computer or user name, file paths. Reports are deleted after 18 months. To help
  understand a problem, the developer may give individual reports to an AI service (Anthropic's Claude).
- **Full statement:** the [privacy statement](https://github.com/ErsinZorba/Hashido/blob/main/worker/PRIVACY.md) also covers
  the update check (which asks GitHub for new versions and sends nothing about you or your disks), where reports are stored and
  your rights. It is binding in English; this section is a summary.

## Support the project
Hashido is free and has no ads. If it helps you, you can [become a sponsor](https://github.com/sponsors/ErsinZorba) (also from
**Settings › Support the developer** in the program) or give the repository a star.

## Contributing, security, license
- **Contributing:** bug reports and translation fixes are welcome in [Issues](https://github.com/ErsinZorba/Hashido/issues/new/choose).
  This is a single-developer project, so pull requests are not accepted; see [CONTRIBUTING](https://github.com/ErsinZorba/Hashido/blob/main/.github/CONTRIBUTING.md).
- **Security:** please report vulnerabilities privately, as described in [SECURITY](https://github.com/ErsinZorba/Hashido/security/policy).
- **License:** Copyright (C) 2026 Ersin Zorba. GNU General Public License version 3 only (`GPL-3.0-only`), text in
  [LICENSE](LICENSE); third-party components in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
