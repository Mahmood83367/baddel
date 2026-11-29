# Testing record

This page records what was actually run, where, and what was not. "Passed"
means the check produced the expected text or the expected refusal; nothing
here is inferred. The first part covers what 0.2.0 added; the sections after
it are the 0.1.0 record, which still applies.

## Windows and Linux parity: sign-in and upgrades, combined (not yet released)

The installer, start at sign-in, clipboard history, Linux Settings and in-app
updates together, on one branch. Update checks use TEST builds that trust a
disposable key made for the run and thrown away with it; no production key
exists. "Signed" below means the update manifest, signed with that disposable
key; no Windows file is Authenticode-signed.

**How start at sign-in was checked.** Every sign-in check was automated. None
used a person's interactive sign-in on either system.

| Sign-in check | How | Where |
|---|---|---|
| Windows: the installer's option and Settings write exactly one `Run` value naming the installed `Baddel.exe`; off removes it; Windows' Startup apps mark is reported and cleared | Automated (`installer-check.ps1`) | GitHub-hosted Windows desktop in CI; win-runner-01 (Windows 11 Pro 26200) over SSH, no interactive session |
| Windows: a silent upgrade keeps it off when off and on (once) when on; an in-app update through Setup keeps it on | Automated (`installer-check.ps1`, `update-e2e-check.ps1`) | CI |
| Windows: the `Run` command, started the way Windows starts it at sign-in, starts the installed Baddel, one process | Automated: the command line run by `cmd /c start`, not a real sign-in | CI |
| Windows: signing out and in on a person's desktop | **Not done** (needs that account's interactive sign-in) | |
| Linux: Baddel Settings and `install.sh` write `~/.config/autostart/app.baddel.Baddel.desktop`; unticking removes it | Automated (`settings-check.sh`, `install-check.sh`) | CI, X11 (Xvfb) and headless sway |
| Linux: a new X11 session (new D-Bus, display, runtime folder) runs the autostart entries as a sign-in does (`dex --autostart`), and Baddel starts | Automated, a stand-in for the display manager | CI |
| Linux: the entry survives a `.deb` upgrade and a per-user in-app update, pointing at the same launcher | Automated (`install-check.sh`, `update-e2e-check.sh`) | CI; the per-user update also in a local Ubuntu 24.04 container (arm64 check build) |
| Linux: a display-manager login on a real desktop | **Not done** | |

**Upgrades that keep the user's state.**

| Check | Result |
|---|---|
| Windows, installed 97.0.0 with start at sign-in on, clipboard history on with its own shortcut (`Ctrl+Shift+H`) and a recorded synthetic copy, updated in the app to 98.0.0 through the verified Setup.exe: Baddel reopened as 98.0.0, start at sign-in on once, the history setting and shortcut kept, the earlier entry still there, new copies recorded | Passed (CI) |
| Windows, the same installed copy reports `updateWith=setup inPlace=no` and a portable copy `updateWith=zip inPlace=yes`; an installed copy refuses any package that is not its installer | Passed (CI; the installer check also on win-runner-01, 34 of 34) |
| Linux, per-user 97.0.0 with start at sign-in on and clipboard history on with its own shortcut, updated through the Baddel Updates window: 98.0.0 running, the launcher `~/.local/bin/baddel` and the Baddel Settings entry present, `clipboard.json` byte-identical, start at sign-in on | Passed (CI, and locally) |
| Linux `.deb`: the verified 98.0.0 package handed to PackageKit (`pkcon install-local`, a stand-in that records the call), and without PackageKit only the `sudo apt install` command shown | Passed (CI) |

CI: GitHub Actions on the integration branch (Windows Server desktop runner,
Ubuntu 24.04 with Xvfb and headless compositors). The relaunched Windows app
can still be starting when the first copy is made, so the check copies again
until one is recorded.

Not verified: a real PackageKit/polkit approval dialog, a real sign-in on
either system, and these flows on a person's own desktop.

## Linux: Baddel Settings, start at sign-in, history shortcut (not yet released)

`linux/scripts/settings-check.sh`, in three throwaway sessions that share one
temporary home folder, operated through the accessibility bus and `xdotool`;
the same in CI and in an Ubuntu 24.04 container while it was written:

| Check | Result |
|---|---|
| X11 (Openbox): Baddel Settings opens; start at sign-in is off on a new account; ticking it writes `~/.config/autostart/app.baddel.Baddel.desktop`, unticking removes it | Passed |
| History off until ticked; ticking turns it on (`clipboard.json`); `settings.json` is never written | Passed |
| The history shortcut box shows `Alt+Shift+v`; a key without Ctrl, Alt or Super is refused; the correction shortcut is refused; another one is stored | Passed |
| "Baddel is not running" is shown; **Start Baddel now** starts it; the window notices; history records; `--quit` stops it | Passed |
| **A new X11 session** (new D-Bus, display and runtime folder) runs the autostart entries as a sign-in does (`dex --autostart`): Baddel starts, holds the correction and the history shortcut separately, and records | Passed |
| `Alt+Shift+V` opens Clipboard History, is not taken for a correction, and a second press opens no second window | Passed |
| Wayland (headless sway): the same window works; it says to bind `baddel --clipboard-history` and `baddel --trigger` in the desktop's settings instead of grabbing | Passed |

The install check also covers the Baddel Settings menu entry (valid, removed on
uninstall, refused if someone else's file is there) and `install.sh --autostart`
/ `--no-autostart`. Not tested: a display manager login on a real desktop
(GNOME, KDE Plasma, Xfce), which run the same autostart folder.

## Added in 0.3.0: Linux clipboard history

Everything below used synthetic text, generated images and temporary files
only, in throwaway sessions with a temporary home folder; nothing read the
clipboard of a person's computer. Run with `linux/scripts/clipboard-check.sh`
on Ubuntu 24.04: in the `linux` CI job (GitHub-hosted, x64) and, while it was
written, in an Ubuntu 24.04 container (arm64) on the release Mac. The history
window is operated through the accessibility bus.

**Unit tests** (`dotnet test linux/tests/Baddel.Linux.Tests`, 16 new): Arabic,
mixed and emoji text kept exactly across reloads; owner-only folder and files,
and a folder others can enter or a link in its place refused; the same copy
moving its entry to the top; the 256 KB text limit counted in UTF-8 bytes, the
8 MB image limit, 100 recent entries, 64 MB of images in all with dropped image
data deleted; a missing file reported on Copy and on Keep File Copy, with
nothing half-kept; a kept file and a kept folder surviving the deletion of the
originals, Clear Recent and the 100-entry limit, and removed by Delete; a
damaged history file read as empty; the opt-in off by default and stored apart
from `settings.json`; the password manager marker stopping every read; files
before images before text; file lists that are local files only, and paths with
spaces, Arabic, `%`, `#`, `?` and emoji surviving the round trip through a URI;
strict UTF-8; the Wayland request encoding.

**X11** (Xvfb, Openbox) and **Wayland with data-control** (headless sway,
`zwlr_data_control_manager_v1`), the same checks in each:

| Check | X11 | sway |
|---|---|---|
| Off until turned on; the recorder refuses to run; a running Baddel starts none | Passed | Passed |
| `baddel --clipboard on` reaches the running Baddel, which starts the recorder on the session's own mechanism | Passed | Passed |
| The copy made before opting in is not recorded | Passed | Passed |
| English text; Arabic, mixed and emoji text with a line break: recorded exactly | Passed | Passed |
| A 1.2 MB PNG (INCR transfer on X11): recorded byte for byte | Passed | Passed |
| Two files, one with a space and one with an Arabic name, as `text/uri-list`; one in GNOME's `x-special/gnome-copied-files` | Passed | Passed |
| A copy offering `x-kde-passwordManagerHint` (shown to be on the clipboard first): not recorded, and its text is nowhere in the history | Passed | Passed |
| The same text copied again: moved to the top, no duplicate | Passed | Passed |
| Text over 256 KB: not recorded | Passed | Passed |
| Folder 0700; history, image data and kept copies 0600 | Passed | Passed |
| The window opens from `baddel --clipboard-history`, shows the opt-in on, says it is recording, lists every entry | Passed | Passed |
| Search; Copy of the Arabic text, of the image and of the files puts back exactly those bytes (`text/uri-list` and GNOME's format for files) | Passed | Passed |
| Copy of an entry whose file was deleted: a message, clipboard unchanged; Keep File Copy of it: a message | Passed | Passed |
| Keep File Copy asks first; the kept entry still copies after its original is deleted, and the copy holds the file's content | Passed | Passed |
| Delete and Clear Recent ask first; Clear Recent keeps only the kept entry and deletes the image data | Passed | Passed |
| Quitting Baddel stops the recorder; a copy made while it was not running is not recorded; the history survives the restart | Passed | Passed |
| 102 more copies: exactly 100 recent entries, newest first; the kept entry is neither counted nor dropped | Passed | Passed |
| `baddel --clipboard off` stops the recorder; later copies are not recorded | Passed | Passed |

**Wayland without data-control** (headless GNOME Mutter and Weston, with an
X display present as XWayland would be):

| Check | Mutter | Weston |
|---|---|---|
| The recorder reports `reason=no-data-control` and records nothing | Passed | Passed |
| It does not fall back to the X display that is available | Passed | Passed |
| `baddel --clipboard status` and the window explain the limitation | Passed | Passed |
| It stops when history is turned off | Passed | Passed |

**No regression in the correction:** `linux/scripts/x11-smoke.sh` with clipboard
history on beside it (`BADDEL_SMOKE_CLIPBOARD=1`): every correction, Undo and
trigger check passes as without it, the recorder was recording on X11 the
whole time, and the history stayed empty, so no correction went through the
clipboard. The terminal, text fidelity and install checks run unchanged; the
install check also covers the new menu entry, its ownership rules in
`install.sh`, and `uninstall.sh` keeping the history unless `--purge`.

Not tested: any real desktop session (GNOME on Xorg, KDE Plasma, Xfce,
Hyprland and others), real applications as the source of a copy (browsers,
file managers, office suites, password managers), copying back on GNOME's or
Weston's Wayland session, and other distributions.
## Windows installer and start at sign-in (not yet released)

`windows/scripts/installer-check.ps1`, with the installer and ZIP of one CI
build and a newer check-only installer (98.0.0, never published), run on two
real Windows accounts:

- the GitHub-hosted `windows-latest` runner's desktop session (CI, every push);
- **win-runner-01, Windows 11 Pro build 26200**, user account
  `health360-runner`, from its command line (no interactive desktop session
  was open). Artifacts of CI run 46268079301 for commit 2e5b49a, SHA-256
  checked on the machine. The machine was left exactly as found.

| Check | windows-latest | Windows 11 Pro |
|---|---|---|
| A portable 0.3.0-style copy set to start at sign-in, reporting itself as portable | Passed | Passed |
| A silent install over it finishes without administrator rights, into `%LOCALAPPDATA%\Programs\Baddel`, with its uninstaller, a Start menu entry and an Installed apps entry for this user only (nothing in HKLM) | Passed | Passed |
| The existing start-at-sign-in entry now starts the installed copy, once; the portable copy's settings are unchanged | Passed | Passed |
| The installed copy reports itself as installed and does not replace its own files in place | Passed | Passed |
| A second copy started while one runs ends by itself: one Baddel process | Passed | Passed |
| The switch: off removes the entry; on twice leaves exactly one; Windows' "turned off" mark is reported and cleared only by turning it on in Baddel | Passed | Passed |
| An upgrade by the newer installer: the new program, start at sign-in still on once, settings unchanged | Passed | Passed |
| Reinstalling with the option unticked turns start at sign-in off; ticked turns it on | Passed | Passed |
| Uninstall: Installed apps entry, program, Start menu entry and the startup entry that started it are gone; a file of the user's in the folder and the settings stay | Passed | Passed |
| An installed copy with the option unticked, and its uninstaller, leave a portable copy's startup entry alone | Passed | Passed |

Not verified: a real sign-in (signing out and in) starting Baddel, and the
setup wizard's pages clicked through by a person. The start-at-sign-in entry
is the standard per-user `Run` value that Windows itself runs at sign-in.

## Added in 0.3.0: in-app updates

### In-app updates

**Rules shared by all platforms** (`shared/fixtures/update-offers.json`, run by
the Swift and the C# test suites): 19 situations of what a release offers an
installation, including a release without the right file, a file outside the
release's own downloads, a missing or malformed checksum, a newer preview on
the stable channel, and Windows and Linux packages with and without a trusted
key and a signed manifest.

**macOS, automated** (`swift test`, 48 tests; and
`macos/scripts/update-verify-check.sh`, 25 checks, run on the release Mac and
on a GitHub-hosted macOS 15 runner against the published, notarized
`Baddel-0.2.2-macos-universal.pkg`). Every case asks the built app whether it
would accept a file; nothing is installed or opened. Each recovery case is a
separate process, as after a restart.

| Check | Result |
|---|---|
| The notarized installer is accepted | Passed |
| The same file under another version number | Refused |
| One changed byte in the payload | Refused |
| A download that was cut short | Refused |
| The same contents repackaged without a signature | Refused |
| A package with a script added | Refused |
| A file that is not a package; a missing file | Refused |
| Empty updates folder at start: nothing to do | Passed |
| Interrupted download: partial file removed, nothing offered | Passed |
| Installation started, old version still running: offered again | Passed |
| Waiting package altered: discarded | Passed |
| Asked again after another restart: still offered, nothing changed | Passed |
| The waiting file is a genuine, notarized Baddel installer, but the record says the release published a different file (another SHA-256, or another size) | Discarded |
| A record without the release's size and SHA-256 | Discarded |
| File and record both replaced by an unsigned package, so that they match each other | Discarded, by the publisher check |
| Downloaded on the preview channel, preview still selected | Offered |
| Downloaded on preview, channel switched to stable; downloaded on stable, switched to preview | Discarded |
| Start-up recovery and hand-off run the way the app runs them, without opening the Installer (`--update-responsiveness`): both reach the Installer step, the record says installation started and carries the release digest | Passed |
| Longest time the main thread was kept from running during that | 7 to 12 ms over three runs on the release Mac; the check fails at 250 ms |
| New version running: finished, folder emptied | Passed |
| A record pointing outside the updates folder: discarded | Passed |

**macOS, live, on the release Mac** (macOS 26.5.2), with a build of this
branch told to regard itself as 0.2.1:

| Check | Result |
|---|---|
| `--update-offer stable`: the public release list offers 0.2.2 as installable, with the published file's size (1,867,096 bytes) and SHA-256 | Passed |
| `--update-fetch stable`: the published installer is downloaded from GitHub, verified (hash, Developer ID Installer of team 7NGNGSXQK5, notarization, contents, version) and left ready to install | Passed |
| `--update-pending` after that: resumable; after altering the file: discarded; as version 0.2.2: completed and cleaned | Passed |
| `--update-handoff` (29 November 2026, throwaway updates folder): the downloaded 0.2.2 installer is checked again and opened in the real macOS Installer, which holds exactly that file; the record says installation started, with the release digest; the watcher that reopens Baddel started and was waiting for the Installer to quit. The Installer was left at its first page; nothing was installed. (The watcher, started from a command-line session, ended with that session, so the reopening was not observed.) | Passed |

**Windows and Linux rules, automated** (`dotnet test`, 46 core tests on
`windows-latest` and on Ubuntu 24.04, 10 Linux-layer tests). The release in
these tests exists only in memory, and its manifest is signed with a key that
is generated for the test run and discarded; no request leaves the process.

| Check | Result |
|---|---|
| Successful upgrade: offer, signed manifest, download, verification, unpacking, swap, the new version's start, old files removed; settings untouched; only the release list, manifest, signature and package requested | Passed |
| Package changed by one byte, longer than stated, or shorter | Refused; nothing left on disk |
| Package and release checksum swapped together, manifest unchanged | Refused before any download |
| Manifest changed by one byte; signed by another key; damaged signature; manifest or signature missing | Refused before any download |
| The app as shipped (no trusted key) | Nothing offered for installation; a manifest is refused |
| Preview manifest presented on the stable channel; manifest for another version than the release; not newer than the running version (downgrade); version that is not a version | Refused |
| Connection lost half-way; cancelled | Partial file removed |
| Killed during download | Partial file removed at next start |
| Verified, not installed | Offered again; the manifest is confirmed again and the file reused |
| Waiting package altered | Discarded |
| Swap cut off after old files were moved aside | Old version put back at next start; package kept |
| New version does not start | Old version put back; files only the new version had are removed |
| Package altered between verification and unpacking; folder of another version inside | Refused |
| ZIP or tar entry outside the target folder; a link in the tar; loose files | Refused |
| A waiting package after a restart: held to the recorded size and SHA-256; a record without them, a replaced file, another channel | Discarded, as on macOS |
| **Shared folder.** The installation folder also holds files and folders that are not Baddel's, among them a `.baddel-update` folder, a `.baddel-write-check` file and a `.baddel-update-…` folder with a token file and a journal inside. After the write probe, a start with nothing going on, staging, staging again, a swap, a cut-off swap undone at the next start, and a completed update | Every one of them is byte for byte as before; only Baddel's own work folder was created and removed |
| A record in the updates folder that names one of those folders, with a wrong token, a short token, a name without the prefix, `..`, or not JSON | Not treated as the work folder; nothing removed |
| A second update while old files are still set aside | Refused (`unfinishedUpdate`); the set-aside files unchanged |
| A file of the installed version that was edited; somebody's file, or a folder, where the new version would add a file; a file where it needs a folder; no installed checksum list; a checksum list that belongs to something else | Update refused naming the path; folder exactly as before |
| Putting the old version back after somebody replaced a file the update had put in place | That file is left alone; the old file stays set aside; reported as not complete |
| Putting the old version back, asked twice | Second time changes nothing |
| **On Windows:** the program being replaced is running (a copy of `cmd.exe`): moved aside, moved back while it runs, moved aside again; after the "new version" starts, the old program's file cannot be removed yet and that is neither an error nor taken for a cut-off update; removed after it exits | Passed |
| **On Linux:** per-user installation updated with the real `install.sh` in a throwaway home; a new version that does not start, or reports another version, is put back; settings, the launcher link and an unrelated file next to the installation unchanged | Passed |
| **On Linux, interrupted:** cut off while copying aside (half-made copy discarded, installation untouched); cut off in the middle of `install.sh` (new program, old or missing other files, marker gone); the recovery itself cut off with the installation emptied; the installation folder gone | Previous version put back each time; asking again changes nothing |
| Cut off right after `install.sh` finished | The completely installed new version is kept; leftovers removed |
| A retry while the copy of the old version still exists and the installation is half new | Refused; the copy still holds the old version; recovery then puts it back and the update goes through |
| Another version installed by hand since the interruption | Left as it is |
| Something at the copy's place that Baddel did not make; the copy's place is a link to elsewhere; an updates folder others can enter | Not used, not removed, not followed; nothing changed |
| Packaged `Baddel.exe --update-probe`: confirms its own version, refuses another; the packaged app has no trusted key and offers nothing as installable | Passed |
| `RemoveFinishedLeftovers`, the running app's retry after an update: never removes or undoes a swap that was cut off; on Windows, refuses while the old program is still running and finishes once it has exited | Passed |
| `tools/update-manifest.py`: write, sign, verify; another key, a changed manifest, a changed, missing or extra-byte package, a damaged signature, a pre-release on the stable channel | 12 checks passed |

**Windows, packaged, on a GitHub-hosted runner** (`windows-app` job,
`baddel-wincheck --update-old … --update-new …`; run 46201494549, Windows
Server build 26100). The packaged app of this version runs from a real
folder with throwaway settings; a package built from the same source that
reports version 99.0.0 is handed to the portable installer directly, so the
signed-manifest step is not part of this check.

| Check | Result |
|---|---|
| The old version is running from the folder; its probe answers with its own version and refuses another | Passed |
| A new version whose program is not a program: reported, and the folder is exactly as before, with the old version still running | Passed |
| Unpacked, swapped and probed while the old version is running; the program in the folder now answers as the new version | Passed |
| The old files are set aside, not deleted, until the new version has started | Passed |
| The new version, started with `--after-update`, waits while the old one is still there; when the old one ends it starts, removes the old files, and leaves nothing in the updates folder | Passed |
| Every file of the new package is installed unchanged; the files and folders that are not Baddel's, and the settings, are exactly as before | Passed |

The whole check takes about ten seconds. One earlier run (46197115801) stopped
responding in this step and was cancelled after 48 minutes without output; it
has not happened again. The step now waits at most eight minutes, writes a
timestamped progress file, and prints the stacks of every process involved
if it does not finish.

Not done:

- **A real installation through the macOS Installer.** It needs an
  administrator password. The hand-off itself was run: the verified package
  opens in the Installer and the reopen watcher starts. The installation,
  and Baddel being reopened after the Installer quits, were not.
  Installing and upgrading with the same package format is exercised in CI
  with the unsigned test package (see 0.2.1).
- **The macOS update windows as a person uses them** (progress, Cancel,
  Install Now, Later). The same steps were run through the command-line modes.
- **Any real upgrade on Windows or Linux.** No update signing key exists, so
  the shipped apps cannot be made to install anything. The hand-over from the
  old process to the new one was run with the packaged Windows app in CI (see
  above); the Windows dialogs and progress window, and `baddel --update`
  against a real release, were not. The file operations
  under them were, as listed above.
- **An update from 0.2.2**: that version has no installer, so there is nothing
  to test; the upgrade from it is manual.
## Added in 0.3.0: terminal safety (developed as 0.2.3, which was not released on its own)

### Terminals are refused by the desktop shortcut

**The report (0.2.2, macOS):** in Terminal.app the shortcut inserted converted
scrollback at the zsh prompt, and in Claude Code it appended text and created
`[Pasted text …]` blocks.

**Cause.** Terminal's window is an `AXTextArea` whose value is the whole
scrollback. It cannot be written through Accessibility, but its selection can
be set. 0.2.2 accepted such an element when the paste option was on, selected
a range of scrollback and pasted the conversion, which a terminal delivers to
the command line or to the running program.

Checked on macOS 26.5.2 against **real Terminal.app windows** (Terminal 2.15),
opened for the check with sentinel lines as scrollback. No key was pressed in
them; an unsent `igm` was placed on the zsh prompt by zsh itself (`print -z`).

| Check | Result |
|---|---|
| 0.2.2 logic, paste option on, real Terminal window (`AXTextArea`, 2621 characters of scrollback, value not writable, selection settable) | Classified `supported`: the fault, reproduced |
| Fixed logic, same window | `terminal`: refused |
| The real correction engine with the paste option on, four runs alternating last-word and whole-field (`baddel-axcheck --expect-refusal`) | Refused every time (`unsupportedField`, detail `terminal`); window text unchanged |
| The same against a real Terminal window running **real Claude Code 2.1.332** (throwaway configuration) | Refused every time; screen unchanged, no Arabic text, no pasted-text block |
| Real Terminal.app zsh with the packaged integration: `igm` → one press | `هلو` exactly (6 bytes) |
| …then zsh's undo | `igm` again |
| …then pressing again | `هلو`, alone |
| The window afterwards, read back: 40 sentinel lines, one prompt, the prompt line is exactly `BADDEL-CHECK-PROMPT> هلو`, no pasted-text block, no "command not found" | Passed |
| Claude Code composer in a pseudo-terminal: `igm` pressed three times gives the conversion, `igm`, the conversion; never duplicated; no pasted-text block; undo steps back | Passed |
| Linux, real xterm, xfce4-terminal and GNOME Terminal windows in CI: with Baddel holding the shortcut, one press and two more presses leave the command line untouched and no correction is logged | In CI |

Also changed: a text area that Accessibility cannot write to is never accepted
on macOS, with or without the paste option; the paste path is refused in a
terminal on macOS and Windows; Windows refuses terminal windows by window class
before reading anything; Linux refuses the accessibility role "terminal".

What kind of test each of these was, since they are not the same thing:

| Kind | What it exercises | Done |
|---|---|---|
| Real Terminal.app window, engine driven through Accessibility | The real window and its scrollback; Baddel's own decision and write path, called directly instead of by a key press | Yes |
| Real Terminal.app window, shell-buffer integration | The real window; zsh's own line editor calling the packaged `Baddel --fix-text` and replacing its buffer, started by zsh, not by a key | Yes |
| Claude Code in a pseudo-terminal | The real Claude Code and its real external-editor hand-over, with keys sent as bytes to a pseudo-terminal; no Terminal.app window | Yes |
| Physical shortcut in a real Terminal.app zsh prompt or Claude Code draft | The whole chain from the keyboard | **No**, see below |
| Windows: real console and Windows Terminal windows, real key presses, the packaged app running | The whole chain on Windows, for the case that must do nothing | Yes, in CI's desktop session |

### Windows terminal windows

Run by `baddel-wincheck --e2e` in CI, in the interactive desktop session of a
GitHub-hosted Windows runner (Windows Server, Windows Terminal installed),
against windows the check opens itself: a classic console (`conhost.exe`) and
Windows Terminal (`wt.exe`), each running a PowerShell that reads two lines and
writes them to a file. The **packaged** `Baddel.exe` is running with new
settings (no shell integration has asked for the key) and the paste option
on. The check types `igm` and Enter, then `igm` again, presses Baddel's
shortcut once, then twice 120 ms apart, with real key events, and presses
Enter. The typing and the Enter are the check's own.

| Check | Classic console | Windows Terminal |
|---|---|---|
| Window class recognised as a terminal | `ConsoleWindowClass` | `CASCADIA_HOSTING_WINDOW_CLASS` |
| The app's focus lookup offers no field | Passed | Passed |
| The control inside, looked at directly with the paste option on, is not accepted as editable | No control | A UI Automation text control, refused |
| The second line, after one press and a double press, is exactly the first (three characters); the window is still in front | Passed | Passed |

Not run on the self-hosted Windows runner: its desktop session is
disconnected and it has no .NET SDK. `baddel-wincheck.exe` is now published by
CI as one self-contained file so that the same check can be run on any Windows
desktop: `baddel-wincheck --e2e <extracted Baddel.exe> --out results.txt`.

Not checked on Windows: the PowerShell integration's own correction in a
window (it needs PSReadLine in an interactive console; the command it calls is
checked in CI), and third-party terminals.

### The paste option outside terminals (macOS)

The change that stops terminals also narrows the paste option: 0.2.2 accepted
a text element that could be read and selected but not written, and from 0.3.0
a field must accept writes through Accessibility. Checked on macOS 26.5.2.

**The Claude and ChatGPT message boxes** (Claude 6.28899.6, ChatGPT
26.1120.50957), with `baddel-axcheck --composer-check`, which only works on an
empty box, places a synthetic fixture, and puts the box back to empty. Nothing
was sent and no existing draft was touched.

| Check | Result |
|---|---|
| Claude: the box reports value and selected text writable; fixture corrected by a direct write, reversed, box restored to empty | Passed, strategy `value` |
| ChatGPT: the same | Passed, strategy `value` |

Neither depends on the paste path, so neither is affected.

**Every text element of the 13 applications that were running** (`baddel-axcheck
--survey`, which reads attributes only): App Store, ChatGPT, Claude, Finder,
GitHub Desktop, Chrome, Notes, Notion, Phone, Safari, Telegram, Terminal and
Windows App. 29 text elements accept writes and two can be neither written
nor selected. The only elements that can be selected but not written are
Terminal's seven scrollback areas. No
non-terminal application here has a field that the narrower rule turns away.

**Controls made for the check** (`macos/scripts/paste-fallback-check.sh`: a
window of the check tool's own, the real engine, the synthetic text
`ugd;l hgsghl`, the clipboard compared by hash before and after):

| Control | Paste option | Result |
|---|---|---|
| Ordinary editable text view | on | Corrected by a direct write; the control holds the corrected text |
| Says it accepts a write and ignores it; pasting works | on | Corrected by pasting (`strategy=paste`); the control holds the corrected text; clipboard as before |
| The same | off | Refused (`writeFailed`), unchanged |
| Editable by typing and pasting, not writable through Accessibility | on | Refused (`unsupportedField`), unchanged, clipboard untouched |
| Text that is shown and selectable, not editable | on | Refused, unchanged, clipboard untouched |

The last two are the point. Through Accessibility they are identical: role
`AXTextArea`, text readable, selection settable, value not writable. One is an
edit box and the other is a display, which is exactly what a terminal's
scrollback is, and what the terminal pane inside a code editor is, in an
application that no list of terminals will ever name. 0.2.2 accepted both.
Accepting the first means accepting the second, so both are refused. This is a
deliberate narrowing; what is lost is a kind of field that was never verified
to work on macOS and that none of the applications above has.

A WebKit web view (`baddel-axcheck --web-fixture`) reports its rich-text box
and its text area as writable, like the Chromium-based apps: direct writes,
no pasting.

Not verified:

- **A physical press of the shortcut in Terminal.app.** I may not type into
  terminal applications on this Mac, and the installed 0.2.2 was running and
  holding the same shortcut, so a real press would have triggered the faulty
  version. The engine was run directly against the real windows instead.
- **A real Claude Code draft inside Terminal.app.** A draft can only be put
  there by typing. The refusal was checked against Claude Code's real screen
  in Terminal, and the draft path in a pseudo-terminal.
- **Windows Terminal.** The Windows change is covered by unit tests of the
  window-class rule; no Windows Terminal window was available.

## Added in 0.2.2

### Developer ID signing of the macOS app and installer

Done on the release Mac (macOS 26.5.2) from commit `331d740`, with the
identities in the login keychain used in place by `codesign` and
`productbuild`. No key was exported and no keychain prompt appeared.

| Check | Result |
|---|---|
| `security find-identity` in the build shell lists Developer ID Application and Developer ID Installer for HEALTH 360 AI LTD (7NGNGSXQK5) as valid | Passed |
| `Baddel.app` signed with Developer ID Application, hardened runtime, secure timestamp; `codesign --verify --deep --strict` | Passed |
| The app is universal (x86_64 and arm64), version 0.2.2, bundle identifier `app.baddel.Baddel`, no entitlements | Passed |
| Installer package signed with Developer ID Installer, trusted timestamp, chain to Apple Root CA (`pkgutil --check-signature`) | Passed |
| The package still has no scripts, is not relocatable, installs `/Applications/Baddel.app`, and asks Installer to close Baddel by bundle identifier | Passed |
| The app inside the package is byte-identical to the signed build, its signature verifies, and its command-line modes run | Passed |
| `installer -volinfo` and `-dominfo`: installable on this volume, system domain | Passed |
| Gatekeeper installer assessment before notarization | Rejected as "Unnotarized Developer ID", as expected |

These checks were made on a build from the pull-request branch. The published
0.2.2 installer is built again, signed and notarized from the tagged commit on
`main`; Apple's answer, the stapled ticket, Gatekeeper's installer assessment
and the final SHA-256 are stated in the 0.2.2 release notes.

Not done:

- **Installing it on the release Mac.** That needs an administrator password.
  The install, upgrade, Open at Login and uninstall path is exercised in CI
  with the unsigned build of the same package.

## Added in 0.2.1

### Linux: exact text in fields, installing, Start at login

All on GitHub-hosted Ubuntu 24.04 runners, with the binary from the packaged
archive.

**The report**: typing `hndv hnmp` gave the right Arabic words followed by many
square characters.

| Finding | How it was established |
|---|---|
| The inserted text was passed to `atspi_editable_text_insert_text` without a terminating NUL, although the function takes a C string | Read from the code and the API; fixed, with a unit test that every text handed over ends in exactly one NUL |
| .NET pads a byte array with zeros to a multiple of eight, so only text whose UTF-8 length is a multiple of eight was exposed. Each four-letter Arabic word is eight bytes | Unit test asserts the reported words are eight bytes |
| The trailing characters themselves | **Not reproduced.** In CI the bytes after the array happened to be zero in every run, in GTK 3 and GTK 4. What follows an array in memory varies from run to run, which fits a fault seen on one machine and not another |
| GTK 4 fields were refused as "disabled" (GTK 4 reports the sensitive state, not enabled) | Reproduced in CI, fixed, GTK 4 entry and text view now pass every case |
| Qt applications are not on the accessibility bus unless the desktop's accessibility switch is on | The new `--focus-report` showed `applications=0` for a Qt window. Baddel now turns the switch on. In CI a Qt application still did not appear with the switch on, so Qt fields remain unverified |

**Byte-exact check** (`linux/scripts/text-fidelity-check.sh`, X11 under Xvfb):
after a correction the field must equal the engine's own result in every byte,
and after Undo the original in every byte. Cases: the reported phrase (whole
field and last word), a second phrase, Arabic typed for English with Arabic
punctuation and Arabic-Indic digits, a right-to-left mark, emoji with a
skin-tone modifier, last word after emoji, a combining mark, and for
multi-line fields three lines (whole field, and last word on the last line).

| Field | Result |
|---|---|
| GTK 3 entry, GTK 3 text view | Passed, every case and every Undo |
| GTK 4 entry, GTK 4 text view | Passed, every case and every Undo |
| Qt 5 line edit, plain text edit, text edit | Skipped: the application was not on the accessibility bus |
| An application that accepts the deletion and refuses the insertion | The deleted text is put back byte for byte; reported as `WriteFailed` |
| New text arriving while the correction is being verified | Nothing is deleted, the new text stays; reported as `VerificationFailed` |

Unit tests: text for native calls ends in one NUL; a string with a NUL or an
unpaired surrogate is refused before anything is deleted; text read from an
application is decoded strictly, so bytes that are not UTF-8 are refused
instead of becoming U+FFFD, while a real U+FFFD in the text is kept.

**Install check** (`linux/scripts/install-check.sh`, all checks passed):

| Scenario | Result |
|---|---|
| The `.deb` has no installation scripts and installs only under `/opt/baddel`, `/usr/bin` and `/usr/share` | Passed |
| Clean `apt install`: program on the PATH, menu entry valid, icon and Bash integration present, nothing started, Start at login off, nothing in `/etc/xdg/autostart` | Passed |
| `--autostart enable` and `disable`; the entry is valid and names `/usr/bin/baddel`; a same-named file Baddel did not write is neither replaced nor removed | Passed |
| A login-style start: `dex --autostart` runs exactly that entry, Baddel is running, answers `--quit` and stops | Passed |
| Upgrade to a higher-versioned package: settings and the Start at login entry are byte-identical, the settings are still read, nothing is started | Passed |
| `apt remove`: package, program, `/opt/baddel` and menu entry are gone; settings are kept; a leftover Start at login entry starts nothing | Passed |
| Per-user `install.sh` from the archive, run again as an upgrade, `uninstall.sh`; a `~/.local/opt/baddel` it did not create is refused and left alone | Passed |
| Something else already in the way of the per-user install: another program, a link to another program, a dangling link or a folder at `~/.local/bin/baddel`; a menu entry Baddel did not write, one that is a link, or a folder in its place; two of these together. Each time `install.sh` stops with an error, the home folder is identical before and after (names, types, link targets, contents), and nothing already there was run | Passed |
| An owned installation whose launcher was later replaced by another program: refused, unchanged, not run. Its own link and menu entry are accepted on a second run | Passed |

Not verified:

- **Any real desktop session, and a real logout and login.** The login step
  runs the autostart entry the way a session does; no session was logged into.
- **Wayland.** The check was run inside a headless Weston session: Baddel
  started in trigger-only mode, but no field counted as focused there (a
  headless compositor has no keyboard), so nothing was learned about fields.
- **Qt and KDE fields**, browsers, Electron apps, LibreOffice.
- **The reporter's own layout.** `hndv hnmp` gives `اريد اروح` on their
  machine; with the stock `ara` layout it gives other letters. The check keeps
  the phrase as reported and compares against the engine's result for the
  layout in use.
- "Some symbols do not paste": the Linux build has no clipboard or paste path,
  so this needs the application and the steps from the reporter.
- Other distributions and package formats, and ARM.

### Terminal: shell command line and Claude Code

Run by `tools/terminal-check.py`. Each check starts its **own** shell or its
own Claude Code in a new pseudo-terminal, with a throwaway home, start-up file
and configuration; types synthetic text; presses the keys; and reads the edit
buffer back through the program's own hooks (a test-only key binding in the
shells, the same `Ctrl+G` hand-over in Claude Code). Enter is never pressed on
a command or a draft, and each check confirms that nothing was run or
submitted. No personal shell configuration, history or running session was
used.

**Shell command line** — the same cases in every shell. The key pressed is
Baddel's own shortcut as a terminal delivers it (zsh: the no-break space of
`⌥⇧Space`, and Escape-Space for Option as Meta; Bash: Escape-NUL for
`Ctrl+Alt+Space`), and `Ctrl+T` in the fallback and `BADDEL_KEY` runs and in
PowerShell:

| Case | zsh | Bash | PowerShell |
|---|---|---|---|
| One press corrects the last word (`echo ugd;l` → `echo عليكم`) | Passed | Passed | Passed |
| The shell's undo restores it (`Ctrl+_`, `Ctrl+Z`) | Passed | Passed | Passed |
| Two quick presses correct the whole line | Passed | Passed | Passed |
| Undo after a double press returns to the typed text | Passed (1 step) | Passed (2 steps) | Passed (1 step) |
| Arabic typed for English (`git سفشفعس` → `git status`) | Passed | Passed | Passed |
| One press on a mixed line changes only the last word | Passed | Passed | Passed |
| A slow second press is a new single press, not a whole-line correction | Passed | Passed | Passed |
| Nothing to correct: the line is left alone | Passed | Passed | Passed |
| Cursor in the middle: the word before it, cursor placed after it | Passed | Passed | Passed |
| A selection of two words is corrected instead of the last word | Passed | Not applicable | Passed |
| No command line was run | Passed | Passed | Passed |

| System | What ran | Build under test |
|---|---|---|
| macOS 26, Apple silicon | zsh 5.9 in a pseudo-terminal | The packaged `Baddel.app` (ad-hoc signed local build) and the script inside it |
| GitHub-hosted macOS 15 | The same check, in CI | The packaged universal app from the ZIP |
| Linux, Ubuntu 24.04, 22.04, 20.04 and 18.04 containers | Bash 5.2, 5.1, 5.0 and 4.4 in a pseudo-terminal | The packaged `baddel` built for arm64 with the release options, and `shell/baddel.bash` |
| GitHub-hosted Ubuntu 24.04 | The same check with Bash 5.2, in CI | The packaged x64 binary from the archive |
| Windows 11 (26200), a separate temporary folder | Windows PowerShell 5.1 with PSReadLine 2.0.0, and PowerShell 7.7 with PSReadLine 2.4.5, each in an SSH terminal (ConPTY) | `Baddel.exe` published with the release options (cross-built), and `shell\baddel.ps1` |

Bash 4.4 reports the cursor in bytes and Bash 5 in characters; both were
exercised with Arabic text before the cursor. CI on Windows runs the
`--fix-text` and `--fix-draft` commands of the packaged ZIP with redirected
UTF-8 input and output, but not PSReadLine itself, which needs a console.

**Claude Code's message box** — Claude Code 2.1.332, started with an empty
configuration directory and a placeholder key; nothing was sent:

| Case | macOS | Linux | Windows |
|---|---|---|---|
| The draft is handed to the editor and read back unchanged | Passed | Passed | Passed |
| `Ctrl+G` corrects the whole draft (`ugd;l hgsghl` → `عليكم السلام`) | Passed | Passed | Passed |
| `Ctrl+_` restores the draft | Passed | Passed | Passed |
| Arabic typed for English (`اثممخ صخقمي` → `hello world`) | Passed | Passed | Passed |
| An `[Image #1]` marker, typed as text, is kept | Passed | Passed | Passed |
| A draft of two lines keeps its line break | Passed | Passed | Passed |
| A draft with nothing to convert is left alone | Passed | Passed | Passed |
| A folded 30-line paste reaches the editor as its full text | Passed | Passed | Passed |
| Pasted English stays when Arabic was the active layout (layout given to the command explicitly) | Passed | Passed | Not run |
| `VISUAL=<Baddel> --fix-draft`, as documented, without the check's editor script | Passed | Passed | Passed |
| Nothing was submitted (no transcript was created) | Passed | Passed | Not checked |

macOS: in a pseudo-terminal, with the packaged app. Linux: Ubuntu 24.04
container with Node 18 and the packaged arm64 build. Windows: Windows 11 in an
SSH terminal, Claude Code installed into the temporary folder with npm.
Setting `VISUAL` through the `env` block of Claude Code's `settings.json` was
tried on macOS only.

**One shortcut** — how Baddel's own combination reaches each host:

| Check | Result |
|---|---|
| zsh binds what `--terminal-key zsh` reports for `⌥⇧Space`; all shell cases pass with the no-break space and with Escape-Space (pseudo-terminal, and in CI on macOS 15) | Passed |
| A stored shortcut with Command: the script falls back to `Ctrl+T`, and the status command says the shortcut cannot reach a terminal | Passed (zsh), Passed (Bash, `Super+space`) |
| `BADDEL_KEY` overrides the shortcut | Passed (zsh, Bash, PowerShell) |
| Loading a script switches automatic pass-through on (macOS preference, Linux marker file) | Passed |
| macOS layout tables: Option-Space and Option-Shift-Space give U+00A0 under ABC, British, Arabic, Arabic – PC and Arabic – QWERTY | Observed |
| Claude Code with the entry from `--terminal-key claude` in its `keybindings.json`: Escape-Space corrects the draft, `Ctrl+_` restores it (macOS, pseudo-terminal) | Passed |
| **Real terminal windows on Linux** (`linux/scripts/terminal-window-check.sh`, GitHub-hosted Ubuntu 24.04, X11 under Xvfb with openbox, the packaged app running, keys sent as raw key codes through XTEST): | |
| – with sharing off, `Ctrl+Alt+Space` never reaches the terminal (the grab consumes it) | Passed in xterm, xfce4-terminal, GNOME Terminal |
| – with sharing on (automatic), English layout: one press, `Ctrl+_`, two presses | Passed in all three |
| – with the **Arabic layout active**, the same physical keys type Arabic, and the shortcut pressed under that layout corrects the last word and the whole line | Passed in all three |
| – xterm with stock settings | Not corrected: it does not send Alt as Escape; `metaSendsEscape` is needed (the passing xterm run sets it) |
| PSReadLine 2.0.0 and 2.4.5 record the chord `Ctrl+Alt+Spacebar` as `Spacebar` (Windows 11) | Observed; Baddel never offers that chord, and the script removes any binding that ends up without a modifier |
| PowerShell with the default shortcut: the handler is bound to `Ctrl+t` only, and all shell cases pass with it (CI-built ZIP, SSH terminal) | Passed |

Not verified:

- **Key presses in a Terminal.app window and in a Windows Terminal window.**
  I may not type into terminal applications on the Mac this was developed on,
  and the Windows machine had no interactive desktop session. What stands in
  for them: on macOS the layout tables and the pseudo-terminal runs with the
  exact bytes; on Windows the PSReadLine chord table above. That Terminal
  passes `⌥⇧Space` on as U+00A0 with its default settings, and that Baddel's
  release of the shortcut takes effect when Terminal comes to the front, were
  not observed in a window. On Windows nothing about the shortcut was observed
  in a window: not the release for Windows Terminal, not `Ctrl+Shift+Space` in
  PSReadLine, not `Ctrl+Alt+Space` in Claude Code (an SSH terminal cannot send
  it as a key event).
- Claude Code on Linux and Windows with Baddel's shortcut in
  `keybindings.json` (on Linux only because the container host was not
  available for this round; `Ctrl+G` was verified on both earlier).
- That `Ctrl+G` and `Ctrl+_` arrive while an Arabic layout is active was
  checked on macOS only against the layout tables (Arabic, Arabic – PC and
  Arabic – QWERTY produce the same control characters as ABC), not by typing.
- Claude Code's "Show last response in external editor" in a live session
  with a real reply. The block's format was taken from Claude Code 2.1.332
  itself and is covered by the shared fixtures and the command tests.
- Reading the active layout. On macOS the command read the active input
  source correctly with an English layout active; Arabic active was not
  tried, and the checks pass the layout explicitly. On Windows and Linux it
  was not exercised at all (an SSH session and a container have no layout).
- A real attached image or file in Claude Code. Only the marker text was
  tested.
- Shells and versions other than those listed, vi editing modes, and Claude
  Code versions other than 2.1.332.

### macOS installer, upgrade and Open at Login

Run by `macos/scripts/pkg-install-check.sh` on a **throwaway GitHub-hosted
macOS runner** (macOS 15, Apple silicon), with a real `installer` run as
administrator. The package under test is the **unsigned test build**, because
CI has no signing identity; it is never published. All 28 checks passed.

| Scenario | Result |
|---|---|
| Package metadata: Installer is told to close Baddel by bundle identifier; the package contains no scripts | Passed |
| Fresh install: `Baddel.app` is in `/Applications`, version, bundle identifier and icon are right, the signature verifies, the app starts | Passed |
| The package installed only `Applications/Baddel.app`; no launch agent or daemon exists afterwards | Passed |
| Installing did not turn on Open at Login | Passed |
| Open at Login: turning it on from `/Applications` is accepted and macOS reports it enabled | Passed |
| Open at Login: turning it off returns it to off; on and off again is repeatable | Passed |
| Upgrade over the published 0.1.0 preview (downloaded and hash-checked): `/Applications` holds the new version, which verifies and starts | Passed |
| A second old copy elsewhere on the disk was not touched (the package is not relocated to it) | Passed |
| The new build's code identity differs from the old preview's, so the old Accessibility entry cannot apply | Passed |
| "Remove Old Entry…": the app's own code clears Baddel's Accessibility entry (run through the installed app; the button itself was not clicked) | Passed |
| Upgrade over the published 0.2.0, and installing the same version again | Passed |
| Uninstall as documented: app and receipt are gone | Passed |

On the development Mac, without installing anything: the package was built and
expanded to confirm its payload, metadata and bilingual Installer pages; Open
at Login reports its state and **refuses to turn on from a copy outside
`/Applications`**; the app signs correctly with the Developer ID Application
identity.

**Not done:**

- **A real logout and login.** The checks confirm registration with macOS and
  its removal, not that Baddel actually opens at the next login.
- **The Installer window.** The package was installed with the command-line
  `installer`, which does not show the "quit Baddel" prompt or the welcome and
  conclusion pages; those were inspected as files only.
- **A signed and notarized installer.** No Developer ID Installer identity and
  no notarization profile were available, so the endorsed installer has not
  been built, and Gatekeeper's acceptance of it has not been observed.
- **Granting Accessibility after an upgrade by hand**, including clicking
  "Remove Old Entry…" in the window: CI cannot grant Accessibility.
- **Intel Macs.**

### Claude and ChatGPT desktop apps (Chromium-based)

Checked on macOS 26.5.2 against the running apps: Claude 6.28899.6
(Electron 45, Chromium 156) and ChatGPT 26.1120.50957 (bundle
`com.openai.codex`, its own Chromium framework). The report came after a
restart, with Baddel 0.2.0 running from a translocated copy and Accessibility
access in effect.

| Observation or check | Claude | ChatGPT |
|---|---|---|
| Before being asked: the app names no focused element at all (error "no value"), in front or not | Observed | Observed |
| Asking: `AXManualAccessibility` is accepted | Yes | No (unsupported) |
| Asking: `AXEnhancedUserInterface` switches the tree on | Not needed | Yes, although the call itself answers "not implemented" |
| After asking: the message box is an `AXTextArea` with a readable selection and a writable value | Observed | Observed |
| With the app in front and its tree on, macOS names the focused element (here the transcript, correctly refused as "not a text field") | Not captured | Observed |
| Guarded write test on the **empty** message box: place a fixture, correct it with `AXField.replace`, verify, convert back, restore to empty (`baddel-axcheck --composer-check`) | Passed (value strategy) | Passed (value strategy) |
| TextEdit as a control: `AXTextArea`, value and selected text writable | Observed | |

The ChatGPT box reports its placeholder as its value while empty; Baddel now
treats that as empty text.

Not verified:

- A real shortcut press in either message box with the new build. That needs
  the app in front and typing into it, which was not done on a Mac that was
  in use; the checks above cover the focus lookup with the app in front and
  the write path separately.
- Relaunching either app to repeat the "before" state. Both were left
  running; the state was observed as found after the restart.
- How long each app takes to build its tree when first asked while in front
  (Baddel waits up to 1.2 seconds, then looks once more after the
  double-press window).
- Other Chromium-based apps, and the window-tool side effect of
  `AXEnhancedUserInterface`.

### Other

The app icon appears in the macOS bundle and the Windows executable; the
Windows tray icon now uses the executable's icon. The Windows and Linux jobs
pass unchanged.

## Added in 0.2.0

### Automated tests

| Suite | Count | Where it ran |
|---|---|---|
| Swift (`cd macos && swift test`) | 39 | macOS 26.5 (Apple silicon), local |
| C# core | 24 | Windows 11 (x64), self-hosted |
| C# Windows layer | 23 | Windows 11 (x64), self-hosted |
| C# Linux layer | 4 | compiled and run with the .NET SDK on Windows; runs on Ubuntu in CI |

New in these suites:

- **Layouts:** every built-in table passes validation; the committed Windows
  tables (US, UK, Arabic 101, Arabic 102) equal the tables inside that
  machine's layout DLLs; the macOS British table equals a fresh dump from
  macOS; Windows offers only Windows tables and falls back to the 0.1.0
  defaults for a missing, unknown or wrong-script choice.
- **Custom layouts:** each validation rule; a folder with one valid and four
  invalid files adds exactly the valid one and leaves the built-in layouts
  untouched.
- **Updates** (shared fixture, run by Swift and C#): version ordering; channel
  selection in eleven situations; a signed manifest accepted with the right
  key and refused with no key, another key, a changed byte, a damaged or empty
  signature, the wrong channel, or a version that is not newer; package
  selection by platform, architecture and OS version; the SHA-256 check; and
  that no update key is trusted.
- **Clipboard history** (macOS): six tests — three against a test double and
  three against **real macOS pasteboards**. Each real-pasteboard test creates
  its own uniquely named pasteboard and releases it afterwards; the system
  clipboard is never read or written. They cover: text captured and restored;
  entries marked concealed, transient or auto-generated not stored (and absent
  from the file on disk); the history surviving a restart; the storage folder
  having owner-only permissions; a PNG round trip; a file reference; Keep File
  Copy surviving deletion of the original; and an unpinned reference to a
  deleted file refusing to restore.

### macOS checks

| Check | Result |
|---|---|
| The correction and clipboard hot keys registered together; three presses each reached only their own handler (`--hotkey-coexistence-check`, on throwaway key combinations) | Passed |
| The correction shortcut is still ⌥⇧Space and registers | Passed |
| Live update check, preview channel: reports 0.1.0, no update for 0.2.0 | Passed |
| Live update check, stable channel: reports that no stable release exists | Passed |
| A failed request (GitHub answered 502 once) is reported as a failed check, not as "up to date" | Observed |
| Layout resolution: British + Arabic – PC chosen; a valid custom layout chosen; an invalid custom layout falls back to US English | Passed |
| `Baddel-0.2.0-macos-universal.zip` built, extracted, hashes verified, both architectures present, self-check run | Passed |

**Not run:** the macOS end-to-end script (`hotkey-e2e-check.sh`, real shortcut
presses against TextEdit), including its new cases for the British and US
choice. A released copy of Baddel was running on the test Mac, and the script
refuses to start next to another instance, because two instances would both
act on the same key press. The clipboard window (⌥⇧V, search, the buttons) and
the update dialogs were not operated by hand.

### Windows desktop checks

Same machine and method as below (Windows 11 build 26200, x64, interactive
Remote Desktop session, the self-contained `Baddel.exe` from the 0.2.0 ZIP).
Installed layouts: US English and Arabic (101) only. **48 checks passed.**
New ones:

| Scenario | Result |
|---|---|
| After English→Arabic, Windows' active layout is `00000401`, the layout used for conversion | Passed |
| After Arabic→English, Windows' active layout is `00000409` | Passed |
| Arabic (102) chosen, not installed: converted with the 102 table; keyboard left as it was | Passed |
| UK English chosen: converted with the UK table (`#` handled as the UK key) | Passed |
| UK English chosen, not installed: switching back to English leaves the keyboard as it was | Passed |
| US English chosen: converted with the US table | Passed |
| Settings file from 0.1.0 with no English choice: US English | Passed |
| Custom layout file: loaded, converted with its table, keyboard not switched | Passed |
| Invalid custom layout file: ignored, Arabic (101) used | Passed |
| Live update check from the packaged app, both channels | Passed |

Switching to an *installed* UK or Arabic (102) layout was not run on this
machine, which has neither. The `windows-app` CI job adds them to its
throwaway runner account; see that job's output for each run.

A correction to the 0.1.0 record: the layout-dump tool used then loaded
keyboard layouts into the test session as a side effect. That has been
removed (the tool now only reads layout DLLs), and the stray entries were
unloaded from that session.

## Automated tests

| Suite | Command | Count | Where it ran |
|---|---|---|---|
| Swift core | `cd macos && swift test` | 26 | macOS 26.5 (Apple silicon), local; GitHub-hosted `macos-15` |
| C# core | `dotnet test windows/tests/Baddel.Core.Tests/…` | 17 | Windows 11 (x64), self-hosted; GitHub-hosted `windows-latest` |
| C# Windows layer | `dotnet test windows/tests/Baddel.Windows.Tests/…` | 21 | same as above |

The Swift and C# core suites both run [`shared/fixtures/cases.json`](../shared/fixtures/cases.json):
24 conversions, 36 planning cases (selections, last word, mixed script and
right-to-left, punctuation that stands for letters, trailing whitespace, UTF-16
offsets and surrogate pairs, safe rejections) and 9 double-press sequences.
Both also test the engine against simulated fields: verified writes, stale or
shortened fields, focus changes, secure and unsupported fields, and the undo
conditions.

The Windows layer suite additionally checks that the committed Windows layout
data equals the tables inside the layout DLLs of the machine running the test
(US, Arabic 101, Arabic 102), and that Arabic 101 and 102 are different data.

## macOS desktop checks

Machine: macOS 26.5, Apple silicon, a real logged-in desktop. Target app:
TextEdit with throwaway documents. Scripts: `macos/scripts/ax-integration-check.sh`
and `macos/scripts/hotkey-e2e-check.sh`.

Through the running app, with real shortcut presses and a real mouse click:

| Scenario | Result |
|---|---|
| One press fixes only the last word | Passed |
| Two presses 120 ms apart fix the whole field once | Passed |
| Undo by mouse click restores the text; TextEdit stays frontmost | Passed |
| Undo panel sits directly under the edited word | Passed |
| Arabic typed as English: layout switches Arabic → ABC, Undo switches it back | Passed |
| Arabic layout set to Arabic – PC: a key that differs between the two layouts converts as Arabic – PC | Passed |
| Arabic layout set to Arabic (macOS): the same key converts as macOS Arabic | Passed |

With the engine driving TextEdit through Accessibility (no key presses):

| Scenario | Result |
|---|---|
| Whole field, then undo | Passed |
| Last word with trailing spaces in right-to-left text, then undo | Passed |
| Exact selection; undo refused after the text was edited | Passed |
| UTF-16 offsets after an emoji | Passed |
| Arabic typed instead of English, then undo | Passed |
| Nothing before the caret: refused, field unchanged | Passed |

Package: `Baddel-0.1.0-macos-universal.zip` was built, extracted, its
`SHA256SUMS.txt` verified, the signature verified, both architectures
(`arm64`, `x86_64`) confirmed, and `Baddel --self-check` run from the extracted
app on Apple silicon. The Intel slice was built but **not run** (no Intel Mac).

## Windows desktop checks

Machine: a self-hosted Windows 11 PC (build 26200, x64) in a real interactive
Remote Desktop session, with English (US) and Arabic (101) layouts installed
and **no .NET runtime installed** system-wide. Tool:
`baddel-wincheck --engine --e2e <Baddel.exe> --notepad`. The app under test was
the self-contained `Baddel.exe` extracted from the release ZIP.

Through the running app, with real key presses (`SendInput`) and real mouse
clicks:

| Scenario | Result |
|---|---|
| App starts and keeps running | Passed |
| One press fixes only the last word | Passed |
| Two presses 120 ms apart fix the whole field once | Passed |
| English typed as Arabic: text fixed, layout switches English → Arabic | Passed |
| …Undo popup appears 6 px below the caret | Passed |
| …clicking Undo restores the text, focus stays in the field, layout returns to English | Passed |
| Arabic typed as English: text fixed, layout switches Arabic → English | Passed |
| …Undo popup next to the caret; Undo restores text, focus and layout | Passed |
| Notepad (Windows 11, `RichEditD2DPT`): one press fixes the last word | Passed |
| Notepad: clicking Undo restores the text | Passed |
| Settings file selecting Arabic (102) and a custom shortcut: both are used | Passed |
| Settings file selecting Arabic (101): it is used | Passed |

With the engine driving a real control in another process (no key presses):

| Scenario | Control | Result |
|---|---|---|
| Whole field, then undo | Edit | Passed |
| Last word, trailing spaces, right-to-left context | Edit | Passed |
| Exact selection; undo refused after an edit | Edit | Passed |
| UTF-16 offsets after an emoji | Edit | Passed |
| Arabic typed instead of English | Edit | Passed |
| Nothing before the caret: refused, unchanged | Edit | Passed |
| Last word on the second line | Multi-line Edit | Passed |
| Whole field keeps line breaks | Multi-line Edit | Passed |
| Password field: refused as secure, never read | Password Edit | Passed |
| Read-only field: refused as unsupported | Read-only Edit | Passed |
| Last word | Rich edit, single line | Passed |
| Arabic (101) selected: variant-specific key | Edit | Passed |
| Arabic (102) selected: variant-specific key | Edit | Passed |
| Multi-line content reached through UI Automation: refused, text untouched | Rich edit, multi-line | Passed |

Package: `Baddel-0.1.0-windows-x64.zip` was built on that machine, extracted,
every hash in `SHA256SUMS.txt` and the ZIP's own `.sha256` verified, the
version and copyright resource checked, and `Baddel.exe --self-check` run.

### GitHub-hosted Windows runner

The `windows-app` CI job builds the same package on GitHub-hosted
`windows-latest` and runs the same tool against it. That runner has only an
English layout, so **layout switching is not exercised there**; the tool says
so in its output. Its result for each run is in the job log and in the
`windows-desktop-check-results` artifact. A hosted runner's desktop is not a
person's desktop: treat it as a regression check, not as proof of interactive
behaviour.

## Linux prototype checks

Environment: **Ubuntu 24.04 on a GitHub-hosted runner; an X11 session under
Xvfb with the openbox window manager; a GTK 3 text entry; English and Arabic
configured as XKB groups.** The binary under test is the one extracted from
the packaged `tar.gz`. Script: `linux/scripts/x11-smoke.sh`. This is the only
Linux environment anything has been run in. It is a CI session, not a person's
desktop, and it is not Wayland.

| Scenario | Result |
|---|---|
| App starts with an X11 key grab | Passed |
| One press fixes only the last word | Passed |
| Two presses 120 ms apart fix the whole field once | Passed |
| Exact selection only | Passed |
| Character offsets after an emoji | Passed |
| One / two `baddel --trigger` calls (desktop-bound shortcut path) | Passed |
| Password entry: refused as secure, unchanged | Passed |
| Read-only entry: refused as unsupported, unchanged | Passed |
| Nothing before the caret: nothing changes | Passed |
| Arabic typed as English: fixed, XKB group switches to English | Passed |
| Clicking the Undo window restores text and Arabic group; the entry keeps focus | Passed |
| English typed as Arabic: fixed, group switches to Arabic; `baddel --undo` restores both | Passed |
| Undo refused after the text was edited | Passed |
| `ara` and `ara(digits)` are read as separate tables | Passed |
| Configured Arabic variant is loaded and used for conversion | Passed |
| With two Arabic groups, switching selects the group with the exact variant | Passed |
| Configured variant not among the session's groups: text fixed, layout left alone | Passed |
| Variant not configured: the session's variant is used | Passed |
| Configured Latin variant is loaded | Passed |
| Socket is in the private runtime directory when there is one | Passed |
| Without it, the per-user fallback is created as a real directory with mode 700, and the trigger works through it | Passed |
| A non-private runtime directory is not used | Passed |
| World-writable fallback directory: refused, app does not start a channel, no socket created | Passed |
| Symbolic link at the fallback path: refused, client refuses to send, nothing created behind it | Passed |

The result of each run is in the `linux-x11-smoke-results` artifact of the
`linux` CI job.

Not verified on Linux: any real desktop session (GNOME, KDE Plasma or others);
any Wayland session, including the trigger path there; Qt, browsers, Electron,
LibreOffice, terminals and multi-line text views; other distributions; ARM.

## Not verified

- **Other applications**, on both platforms: browsers, Electron apps, Microsoft
  Office, terminals, and other custom text surfaces. Baddel refuses fields it
  cannot read and verify, but which apps work has not been established.
- **Multi-line text reached only through UI Automation** on Windows is refused
  in this release (see the last row above). It needs the paste fallback.
- **The paste fallback** on both platforms: implemented with clipboard
  preservation and a focus check immediately before pasting, off by default,
  and not exercised end to end.
- **The settings windows as a person uses them** (recording a shortcut by
  pressing keys, changing options with the mouse). Settings were verified by
  starting the app with the corresponding stored values.
- **The macOS permission window on a Mac without Accessibility access**, and a
  real password field on macOS (covered by unit tests with a simulated field).
- **Windows on ARM**, Windows 10, and elevated (administrator) target windows.
- **Gatekeeper and SmartScreen prompts** on a machine that downloaded the ZIP
  from the internet.
