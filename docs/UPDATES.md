# Updates

From 0.3.0, **Check for Updates** can download and install a new version, not
only report it. What it does depends on the system, because each system has a
different owner for the installed files and a different way of knowing who
published a download.

| | From inside Baddel | Who replaces the files | What proves the download is genuine |
|---|---|---|---|
| macOS | Download, verify, **Install Update** | The macOS Installer, after you enter an administrator password | Developer ID signature of HEALTH 360 AI LTD, Apple's notarization, and the SHA-256 GitHub states for the file |
| Windows, installed | Built, **not active yet** (see below). Today: the release page opens | The Baddel installer of the new version, per user, no administrator right; it closes Baddel and opens the new version | An update manifest signed with the update key. Neither installer nor ZIP is Authenticode-signed |
| Windows, portable ZIP | Built, **not active yet** | Baddel, in its own folder (files swapped, old ones kept until the new version starts) | The same signed manifest |
| Linux, `.deb` | Built, **not active yet**. Today: the release page is printed | Your package manager, through PackageKit, which asks for an administrator's approval; without PackageKit, `sudo apt install` | The same signed manifest |
| Linux, `install.sh` | Built, **not active yet**. Today: the release page is printed | The new version's own `install.sh`; Baddel is started again | The same signed manifest |
| Linux, run from a folder | Never | You | |

"Not active yet" has one cause: no update signing key exists, so the list of
trusted keys compiled into the apps is empty, and a download that only a
signed manifest could vouch for is never installed. See
[What is missing](#what-is-missing-for-windows-and-linux). Everything else is
built and tested with disposable keys (see
[Tested with disposable keys](#tested-with-disposable-keys)).

**The experience, once a key exists** (after 0.3.0), mirrors the Mac:
- **Windows:** Baddel's menu → **Check for updates…** → **Yes** (download, with
  progress and Cancel) → **Install it now?** An installed copy runs the
  verified new installer for the current user, which closes Baddel and opens the
  new version (if the installer fails, it puts the old files back and opens the
  old version again). A portable copy replaces its own files and starts the new
  version; a failed start puts the old files back.
- **Linux:** **Check for Updates** in Baddel's menu entry (right-click the
  entry, or `baddel --update-window`) → **Download** (progress, Cancel) →
  **Install**. A per-user installation is replaced and Baddel restarted. A `.deb`
  is handed to the package manager through PackageKit (`pkcon install-local`),
  whose own dialog asks for an administrator's approval; where PackageKit is not
  available, the window gives the command `sudo apt install <file>`. Baddel never
  runs anything as root itself. `baddel --update` does the same in a terminal.

## Upgrading from 0.2.2 or earlier: once, by hand

Versions up to 0.2.2 can tell you that a newer version exists, but they cannot
install it. Moving to the first version with in-app updates is therefore a
manual step, one time:

- **macOS.** Download `Baddel-<version>-macos-universal.pkg` from the
  [releases page](https://github.com/Mahmood83367/baddel/releases), quit
  Baddel, open the package and follow the Installer. Your settings, clipboard
  history, Accessibility approval and Open at Login stay as they are. From
  then on, updates are offered inside Baddel.
- **Windows.** Download the ZIP, exit Baddel, and extract it over your Baddel
  folder. Settings are kept.
- **Linux.** Install the new `.deb`, or run the new archive's `./install.sh`.

## What happens on macOS

1. **Check for Updates…** asks GitHub for this project's public release list
   and picks the newest release on your channel.
2. If it is newer, Baddel offers **Install Update**, **Release Notes** and
   **Later**. Nothing is downloaded before you choose.
3. **Install Update** downloads the installer package into
   `~/Library/Application Support/Baddel/Updates`, showing progress and a
   **Cancel** button. A download that is cancelled or fails is deleted.
4. The download is verified. All of these must hold, or the file is deleted
   and nothing is installed:
   - its size and SHA-256 are the ones GitHub states for that release file;
   - it is an installer package signed with a **Developer ID Installer**
     certificate of team `7NGNGSXQK5`, with a chain to Apple's root;
   - Gatekeeper accepts it as a **notarized** Developer ID installer;
   - it contains exactly one component, the Baddel package, with no scripts,
     that installs only `/Applications/Baddel.app`;
   - it is the version the release says it is.
5. Baddel asks **Install Now** or **Later**. On **Install Now** it verifies the
   file again, opens it in the macOS **Installer**, and quits so the Installer
   can replace it. The Installer asks for an administrator password; Baddel
   never sees it and runs nothing with elevated rights itself.
6. When the Installer has quit, Baddel is opened again and says which
   version is running. It is never opened while the Installer is still
   running; if the Installer stays open for more than an hour, open Baddel
   yourself afterwards.

The package is the same one the download page offers, so an in-app update and
a manual one end in the same state.

**Background download (opt-in).** Settings has a second checkbox under the
daily check: *Download a verified update in the background (asks before
installing)*. It is off by default. With it on, step 3 and 4 happen by
themselves once a day; installing still waits for you. Nothing is ever
installed without your click and the Installer's password prompt.

## Interrupted updates

Baddel keeps a small record (`state.json`) next to the download and reads it
at every start. Besides the version and the file name it holds what the
release said the file is, its size and SHA-256, and the channel it was offered
on, written at the moment the download passed its checks. A waiting package is
held to that record: it is never trusted for what it happens to contain after
a restart.

| What happened | At the next start |
|---|---|
| The download was cut off | The partial file is deleted |
| Downloaded and verified, not installed | It is offered again, after its size and SHA-256 were compared with the record and its signature and notarization were checked again |
| The waiting package was changed, damaged, or replaced by another file, even a genuinely signed one | It is deleted |
| The record has no size and SHA-256, or they are not the file's | It is deleted |
| The update channel was changed in Settings | It is deleted; the new channel is asked afresh |
| You closed the Installer without installing | The package is still valid and is offered again |
| The installation finished | The record and the package are deleted |

Checking a waiting package takes a moment, so it runs in the background, at
start and again before the Installer opens; the menu and the shortcut keep
working meanwhile.

The installed app is only ever replaced by the macOS Installer, which writes
the new app completely or not at all. Settings, clipboard history and custom
layouts live outside the app and are not touched by an update.

## What the request sends

- The check is one anonymous GET of
  `api.github.com/repos/Mahmood83367/baddel/releases`: no cookies, no
  identifier, a `User-Agent` of `Baddel/<version>`. Nothing about you or your
  text is sent.
- A download is one anonymous GET of a file under
  `github.com/Mahmood83367/baddel/releases/download/`. No other location is
  ever used, and a release that points elsewhere is not offered.
- The daily check is off by default and makes the same request at most once
  every 24 hours.

## Channels

| Channel | Sees |
|---|---|
| Stable (default) | Releases that are not marked pre-release on GitHub and whose version has no pre-release part |
| Preview | Those, and previews |

## Versions

`VERSION` at the repository root is the single source of the version for every
package. Rules, enforced by `tools/check-version.sh` (strictly when a release
is tagged, and as a "never lower" check on every pull request):

- every published update has a higher version than every earlier one;
- a published version is never rebuilt or replaced: once `v<VERSION>` exists,
  only the commit it was published from may carry that version;
- tags and package names always match `VERSION`.

Versions are compared as semantic versions, including the pre-release part
(`0.2.0-preview.2` < `0.2.0-preview.10` < `0.2.0` < `0.2.1` < `0.10.0`). An
update is only ever offered or accepted for a higher version; a correctly
signed older package is refused, which blocks downgrades.

## Windows and Linux: the signed manifest

The Windows ZIP and the Linux packages carry no signature the operating system
checks, so the SHA-256 GitHub states is the only thing that would vouch for
them, and that comes from the same place as the file. That is not enough to
install software unattended. For these packages the apps require an **update
manifest**: a small JSON file attached to the release, with a detached ECDSA
P-256 / SHA-256 signature.

```json
{
  "schema": 1,
  "channel": "stable",
  "version": "0.3.1",
  "packages": [
    { "platform": "windows", "arch": "x64", "minOS": "10.0",
      "url": "https://github.com/Mahmood83367/baddel/releases/download/v0.3.1/Baddel-0.3.1-windows-x64.zip",
      "sha256": "…", "size": 66111048 }
  ]
}
```

The checks, in this order, in both the Swift and the C# core:

1. **Signature first.** The signature is verified over the exact bytes against
   the public keys compiled into the app, before the JSON is parsed.
2. **Channel and version.** The manifest's channel must be the one asked for,
   its version higher than the running one and equal to the release's.
3. **Official location only.** Every package URL must be under this project's
   release downloads.
4. **Compatibility.** A package is chosen by platform, architecture and
   minimum OS version.
5. **The file.** The package the release offers must be the one the manifest
   names (URL, size, SHA-256), and the downloaded file must match both. A
   download that grows past the stated size is stopped.

Only then:

- **Windows.** The ZIP is unpacked into a work folder inside Baddel's folder
  and its inner `SHA256SUMS.txt` is checked. The old files are moved aside,
  the new ones moved in, the program itself last, and the new `Baddel.exe` is
  asked to start and report its version. If it does, it takes over and removes
  the old files at its start, trying again every second for half a minute
  while the old version is still closing (after that, at the next start); if it does not, or anything fails on the way,
  the old files are moved back. A swap that is cut off by a crash or power
  loss is undone at the next start, and undoing can itself be interrupted and
  repeated. No installer runs and no administrator right is requested. A
  second opt-in in Settings allows the download, never the installation, to
  happen in the background.

  Baddel's folder may hold other things; someone may have unpacked Baddel
  next to their documents. The update is built so that nothing there is
  touched unless it is provably Baddel's:
  - A file is replaced or removed only if the `SHA256SUMS.txt` of the
    installed version lists it and it still has the listed SHA-256. If a file
    the new version needs to write is in the way and is not such a file (your
    own `README.txt`, an edited script, a folder of that name), the update
    stops before it changes anything and says which path it was. Without the
    installed `SHA256SUMS.txt`, Baddel does not update in place at all.
  - The work folder gets a random name (`.baddel-update-…`). Its name and a
    random token are recorded in `%APPDATA%\Baddel\Updates`, and the token is
    written inside the folder. Only a folder that matches both is ever
    removed; a folder that merely has such a name is left alone.
  - Whether the folder is writable is tested with a file of a random name
    that is created only if nothing has that name and that disappears when it
    is closed. No existing file is opened or deleted.
  - Old files that are set aside are never overwritten: a new update is
    refused until the earlier one is finished or undone.
  - When the old version is put back, a file is taken out only if it still is
    the file the update put there.
- **Linux, `.deb`.** `baddel --update` (or the Baddel Updates window)
  downloads and verifies the new `.deb`, checks it once more, and hands that
  file to PackageKit with `pkcon --noninteractive install-local <file>`.
  PackageKit and polkit decide whether an administrator's approval is needed
  and ask for it in their own dialog; the package manager installs the files,
  which stay owned by the package. Where `pkcon` is not available, Baddel
  installs nothing and shows the command `sudo apt install <file>` to run.
  Baddel never runs `sudo`, never runs anything as root itself and never
  writes into `/opt/baddel` or `/usr`.
- **Linux, `install.sh`.** `baddel --update` unpacks the verified archive,
  checks its inner checksums, copies the installed files aside, and runs the
  new version's own `install.sh`. If that fails, or what is installed
  afterwards is not the new version, file for file, the copy is put back.

  The copy and the record of what was going on are kept in
  `~/.local/state/baddel/updates`, which must be a real folder that only you
  can enter. The copy becomes valid in one step (a rename), is never
  overwritten, and is removed only after the installation is whole again. If
  the update is cut off (a closed terminal, a crash, power loss), the next
  `baddel --update` and the next start of Baddel deal with it first, and that
  recovery can itself be interrupted and run again: a half-made copy is
  discarded, a completely installed new version is kept, a version you
  installed by hand since is left as it is, and otherwise the previous
  version is put back. A retry never copies a half-updated installation over
  the copy of the old one.
- **Linux, run from a folder.** Not replaced; the release page is printed.

`baddel --update` asks before downloading and before installing (`--yes`
answers both).

## What is missing for Windows and Linux

1. **An update signing key.** An ECDSA P-256 key pair, created and kept
   offline by the maintainer. Its public half is added to `trustedKeys` in
   `macos/Sources/BaddelCore/Updates.swift` and to `TrustedKeys` in
   `windows/src/Baddel.Core/Updates.cs`; both lists are empty today, and a
   test asserts that. The private half is never committed, never given to CI
   and never attached to a release. `tools/update-manifest.py public-key`
   prints the public half in the form the lists take.
2. **A signed manifest on each release**, made with
   `tools/update-manifest.py` (see [RELEASING.md](RELEASING.md)).
3. **A real upgrade on a Windows desktop and a Linux desktop**, recorded in
   [TESTING.md](TESTING.md), before the key is added.
4. **Authenticode signing for Windows** is still worth having: without it
   SmartScreen warns on a manual download, and Windows cannot attribute
   `Baddel.exe` to its publisher. The manifest protects the update path
   without it; it does not replace it.

Until the first three exist, Windows and Linux behave as before: they report a
newer version and open or print the release page. The exact enrolment steps are
in [RELEASING.md](RELEASING.md#enrolling-the-update-signing-key).

The manifest and Authenticode are separate. The manifest decides whether
Baddel installs a download; Authenticode decides what Windows says about a
program before it runs. A key for one does nothing for the other.

## Tested with disposable keys

A TEST build is compiled with `-p:BaddelTestUpdateKey=<base64 public key>`
(`package-release.ps1 -TestUpdateKey`, `BADDEL_TEST_UPDATE_KEY` for Linux), only
together with a check version. It also trusts that disposable key, says so
(`testBuild=True`, and on Windows in its icon's tooltip), and may fetch releases
from a local test server (`BADDEL_UPDATE_TEST_ORIGIN=http://127.0.0.1:<port>`).
Release builds never have it; CI fails if a packaged release build can install
an update. In CI, on every push:
- **Windows** (`windows/scripts/update-e2e-check.ps1`): 97.0.0 → 98.0.0 through
  the app's own dialogs, for an installed copy (the new installer runs, Baddel
  is relaunched as 98.0.0, start at sign-in kept, downloads cleaned up) and a
  portable copy (files replaced, the user's file in the folder untouched);
  refused first: a manifest changed by one byte, a manifest signed by another
  key, a package changed by one byte, each leaving 97.0.0 in place.
- **Linux** (`linux/scripts/update-e2e-check.sh`): the same refusals through
  `baddel --update`; a per-user installation updated through the Baddel
  Updates window (Download, Install) and restarted; a `.deb` of 97.0.0 whose
  verified 98.0.0 package is handed to PackageKit exactly (a stand-in `pkcon`
  records the call, since the real authorization dialog needs a person), and
  the `sudo apt install` command when PackageKit is absent.

The first release that carries a trusted key will again need one manual
upgrade on Windows and Linux, because an app can only trust a key it was built
with.

## What an update never does

- It never runs code that failed a check, and never installs from a location
  other than this project's releases.
- It never installs without your decision. The background option downloads
  and verifies only.
- It never asks for, stores or passes on a password.
- It never weakens a system protection: no quarantine attribute is removed,
  and no Gatekeeper or SmartScreen exception is added.
- It never touches settings, clipboard history or custom layouts.
