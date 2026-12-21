# Security policy

[Türkçe aşağıda.](#türkçe)

## Supported versions
Only the latest release of Hashido receives security fixes. The program updates itself, so please check that you are on the
latest version from the [Releases](https://github.com/ErsinZorba/Hashido/releases) page before reporting.

## Reporting a vulnerability
Please do **not** open a public issue for a security problem. Report it privately instead: on the repository's **Security** tab,
choose **Report a vulnerability** (or go directly to
[this form](https://github.com/ErsinZorba/Hashido/security/advisories/new)).

Helpful details:
- the Hashido version and your Windows version,
- what an attacker could do and under which conditions,
- the steps or a minimal sample needed to reproduce it (a disk image is welcome if it holds no personal data).

Hashido is maintained by a single developer. Reports are read and answered by the developer, and a fix is released as an update.

## Scope
In scope: the Hashido program, its background service, its setup and its update mechanism, for example:
- a crafted disk or disk image that makes Hashido crash, hang, run code or damage data,
- a way for a local user or program to gain higher privileges through the Hashido service,
- a way to get an update installed that was not published and signed by the developer,
- personal data leaving the computer in a way the [privacy statement](https://github.com/ErsinZorba/Hashido/blob/main/worker/PRIVACY.md) does not describe.

Out of scope: vulnerabilities in WinFsp, .NET or Windows themselves (please report those to their projects), attacks that need
administrator rights already, physical access to an unlocked computer, a password saved with **Remember on this computer** being
usable by anyone signed in to the same Windows account when Windows Hello is not set up (documented in the
[guide](https://github.com/ErsinZorba/Hashido/blob/main/docs/GUIDE.md#usage)), and the SmartScreen warning shown because releases are
not code-signed yet.

## Türkçe
Güvenlik düzeltmesi yalnız son sürüme gelir; bildirmeden önce [Releases](https://github.com/ErsinZorba/Hashido/releases)
sayfasındaki son sürümde olduğunuzu denetleyin. Güvenlik sorununu açık issue olarak **açmayın**: deponun **Security**
sekmesinde **Report a vulnerability** ile (ya da doğrudan [bu formla](https://github.com/ErsinZorba/Hashido/security/advisories/new))
gizli bildirin. Hashido sürümünüzü, Windows sürümünüzü, saldırganın neyi hangi koşulda yapabildiğini ve yeniden üretme adımlarını
yazın. Program kendini günceller; raporları geliştirici okur ve yanıtlar, düzeltme güncellemeyle gelir. Kapsam ve kapsam dışı
yukarıdaki İngilizce bölümdedir.
