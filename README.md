<img src="docs/media/baddel-logo.png" alt="Baddel logo" width="96">

# Baddel | بدّل

**Fix text typed with the wrong keyboard layout with a shortcut.**

Baddel is an open-source utility for typing in Arabic and English. If you meant to type `عليكم` and got `ugd;l`, press the shortcut to fix the text in place and keep typing.

[Download Baddel](https://mahmoood.com/baddel/) · [Watch the quick-start video](https://mahmoood.com/baddel/#demo) · [GitHub releases](https://github.com/Mahmood83367/baddel/releases) · [العربية](README.ar.md)

## Quick start

1. Try an editable field in TextEdit or Notepad with the other language’s keyboard layout active.
2. **Press the shortcut once** to correct the selected text. With no selection, Baddel corrects the last word before the cursor.
3. **Press twice quickly** to correct the whole field. After a successful correction, Baddel can switch to the matching keyboard layout when that layout is enabled in your operating system and switching is enabled in Baddel.
4. **Click Undo** to restore the previous text and keyboard layout while the same field is active and the corrected text is intact.

| Platform | Default shortcut | Where to find Baddel |
| --- | --- | --- |
| macOS 13 or later, Apple silicon and Intel | `⌥⇧Space` | Menu bar |
| Windows 10 or 11 (x64) | `Ctrl+Alt+Space` | Notification area by the clock |
| Linux (x64), X11 prototype | `Ctrl+Alt+Space` | After starting `baddel` in your desktop session |

Baddel skips password fields and fields it cannot edit safely. [Tested environments](docs/TESTING.md) · [Correction rules](docs/CORRECTION_RULES.md)

## Download and install

Choose the package for your platform from the download page. The current release is `0.3.0`, for macOS, Windows and Linux. Each release lists its signing status and SHA-256 checksums. The macOS installer is signed with the Developer ID of HEALTH 360 AI LTD and notarized by Apple. The Windows app is not code-signed, so SmartScreen may warn before the first start, and the Linux packages are not signed. [Download page](https://mahmoood.com/baddel/) · [Release notes](https://github.com/Mahmood83367/baddel/releases/tag/v0.3.0)

### macOS

1. Open `Baddel-0.3.0-macos-universal.pkg`. If Baddel is running, Installer asks you to quit it first. The package installs one thing, `Baddel.app` in **Applications**, and runs no scripts.
2. Open Baddel from **Applications**. Its icon appears in the menu bar.
3. Enable Baddel in **System Settings → Privacy & Security → Accessibility**. Baddel needs this permission to edit the focused field.
4. To start it with your Mac, turn on **Open Baddel at login** in Baddel's Settings. The installer does not turn it on. You can also switch it under **System Settings → General → Login Items**.

**Upgrading from `0.2.2`.** Install `0.3.0` once by hand as above; `0.2.2` cannot install updates itself. From `0.3.0` on, **Check for Updates** offers new versions inside Baddel: it downloads the installer, checks Baddel's publisher signature and Apple's notarization, and hands it to the macOS Installer, which asks for an administrator password when needed.

**Upgrading from `0.2.1` or earlier.** Those versions came as a ZIP and were not signed with a developer identity, so macOS treats the new version as a different app for Accessibility. After installing, open the new Baddel, click **Remove Old Entry…** in its permission window (or select Baddel in the **Accessibility** list and press **−**), then allow it again. If you kept an old copy outside **Applications**, for example in **Downloads**, quit it and move it to the Trash so only one Baddel runs.

**Signing.** The app and the installer are signed by HEALTH 360 AI LTD (team 7NGNGSXQK5) and notarized by Apple, so macOS opens the installer without a warning. To check a download yourself: `pkgutil --check-signature Baddel-0.3.0-macos-universal.pkg` and `spctl --assess --type install -vv Baddel-0.3.0-macos-universal.pkg`. Uninstalling is described in the [macOS guide](docs/MACOS.md).

In Claude, ChatGPT and other Chromium-based apps, the first press can take about a second: those apps describe their text fields only when asked, and Baddel asks then. If a field is refused, the message says why. [Details](docs/MACOS.md#claude-chatgpt-and-other-web-based-apps)

### Windows

`0.3.0` is a portable ZIP: extract the whole folder to a permanent place and run `Baddel.exe`. The package includes the .NET runtime. Right-click the Baddel icon by the clock for Settings. The app is not code-signed, so SmartScreen may warn before it opens. [Release notes](https://github.com/Mahmood83367/baddel/releases/tag/v0.3.0)

**From the next release** there is also an installer, `Baddel-<version>-windows-x64-setup.exe`, with the same program:

1. Run it. It installs Baddel for your user only, in `%LOCALAPPDATA%\Programs\Baddel`, without asking for administrator rights, and adds **Baddel** to the Start menu.
2. Tick **Start Baddel when you sign in to Windows** in the installer if you want that. It is off unless you tick it. You can change it at any time in Baddel's **Settings**, or in Windows **Settings → Apps → Startup**.
3. To upgrade, run the newer installer; your choices are kept. To remove Baddel, use **Settings → Apps → Installed apps → Baddel → Uninstall**. It removes the program, its Start menu entry and its startup entry.

Settings stay in `%APPDATA%\Baddel` for both forms, and installing, upgrading or uninstalling never removes them. **Moving from the portable ZIP:** exit the portable Baddel, run the installer, then delete the old folder; your settings, and start at sign-in if you had it on, carry over. Only one Baddel runs at a time.

### Linux

The Linux build is a prototype for 64-bit x86, tested by automation on Ubuntu 24.04 only.

**Debian, Ubuntu and derivatives:**

```bash
sudo apt install ./baddel_0.3.0_amd64.deb
```

**Any other distribution, for your user only, without root:** unpack the `x64` archive and run its installer.

```bash
./install.sh
```

Then:

1. Start Baddel from the application menu, or run `baddel`. On X11 it holds the shortcut `Ctrl+Alt+Space` itself. On Wayland it cannot: bind a shortcut in your desktop's keyboard settings to `baddel --trigger`, and switch the layout yourself.
2. To start it at every sign-in, tick **Start Baddel when you sign in** in **Baddel Settings** (in the application menu), or run `baddel --autostart enable`. It is off until you turn it on. `./install.sh` also asks, and `./install.sh --autostart` turns it on without asking. (**Baddel Settings** and the `install.sh` question are new after 0.3.0; in 0.3.0 use the command.)
3. To remove Baddel: `sudo apt remove baddel`, or `~/.local/opt/baddel/uninstall.sh` for the per-user install. Your settings in `~/.config/baddel` are kept either way.

Baddel edits fields through the desktop's accessibility service. GTK 3 and GTK 4 fields are tested. Qt and KDE applications describe their fields only while the desktop's accessibility switch is on, so Baddel turns that switch on when it starts and leaves it on until you log out; set `"EnableDesktopAccessibility": false` in `~/.config/baddel/settings.json` to prevent that. If a field is refused, `baddel --focus-report 3` says what Baddel can see in the field you click into. Testing so far is automated, on Ubuntu 24.04; no real desktop session has been tried. [Linux guide, limits and what was tested](linux/README.md)

## In a terminal

In a terminal window the shortcut by itself does nothing: Baddel never reads a terminal's screen, and never types, pastes or presses Enter there. Text in a terminal is corrected only through two opt-in integrations, which work on the shell's own edit buffer and on Claude Code's own draft. Neither runs a command or sends a message for you, and Baddel does not switch the keyboard layout in a terminal.

> **If you have `0.2.2` on macOS:** with **Paste fallback** switched on, `0.2.2` pasted converted screen text into Terminal. Switch **Paste fallback** off in Baddel's Settings until you upgrade to `0.3.0`, which refuses terminal windows outright.

**Shell command line.** Add one line to your shell's start-up file, then open a new terminal:

| System and shell | File | Line to add |
| --- | --- | --- |
| macOS, zsh | `~/.zshrc` | `source /Applications/Baddel.app/Contents/Resources/shell/baddel.zsh` |
| Windows, PowerShell | `$PROFILE` | `. "C:\path\to\Baddel\shell\baddel.ps1"` |
| Linux, Bash | `~/.bashrc` | `source /path/to/Baddel/shell/baddel.bash` |

1. Type a command without running it.
2. **Press Baddel's shortcut once**, the same one as everywhere else, to correct the selected text, or the last word before the cursor. In Bash it is always the last word.
3. **Press it twice quickly** to correct the whole command line.
4. **Undo** with the shell's own key: `Ctrl+_` in zsh and Bash (twice in Bash after a double press), `Ctrl+Z` in PowerShell.

Baddel lets go of its shortcut while a terminal window is in front, so the shell receives it. Two exceptions: PowerShell cannot be given `Ctrl+Alt+Space` (it reads it as Space), so there the key is `Ctrl+T` unless you choose a shortcut such as `Ctrl+Shift+Space` in Baddel's Settings; and stock xterm needs `metaSendsEscape`. `Baddel --terminal-key status` says what is active on your computer.

**Claude Code's message box.** Set `VISUAL` for Claude Code to Baddel's draft command, for example in `~/.claude/settings.json`:

```json
{ "env": { "VISUAL": "/Applications/Baddel.app/Contents/MacOS/Baddel --fix-draft" } }
```

On Windows use `C:\path\to\Baddel\Baddel.exe --fix-draft`, on Linux `/path/to/Baddel/baddel --fix-draft`; the path must not contain spaces. Then press **`Ctrl+G`** in Claude Code to correct the whole unsent draft, and **`Ctrl+_`** to restore it. To use Baddel's own shortcut there too, add the entry printed by `Baddel --terminal-key claude` to `~/.claude/keybindings.json`; in macOS Terminal that also needs **Use Option as Meta key**. Claude Code hands over the whole draft only, so there is no last-word mode. Image markers such as `[Image #1]` and Claude's previous reply, when Claude Code shows it in the editor, are left as they are. Long pasted text reaches Baddel as part of the draft and can be converted with it. While this is set, `Ctrl+G` no longer opens a text editor.

[Terminal guide, settings and limits](docs/TERMINAL.md)

## Clipboard history

Off until you turn it on. History stays on your computer.

**macOS**

1. Open **Clipboard History** from the menu bar or press `⌥⇧V`. Enable **Keep clipboard history on this Mac**.
2. Copy text, images, or files as usual. To retrieve an entry, open the history and choose **Copy**, then paste it in your app with `⌘V`.
3. To keep a standalone copy of a file even if you delete the original, choose **Keep File Copy**.

History stays on your Mac and holds up to 100 recent items. Use **Clear Recent** to clear those items and **Delete** to remove a saved file copy.

**Windows** (from the next release)

1. Open **Clipboard History…** from Baddel's icon by the clock, or press `Alt+Shift+V` (change or remove it in Baddel's **Settings**; it may not be the correction shortcut). Tick **Keep clipboard history on this computer**.
2. Copy as usual; find an entry, choose **Copy**, then paste with `Ctrl+V`. **Keep File Copy**, **Delete** and **Clear Recent** work as on macOS.
3. History is kept in `%LOCALAPPDATA%\Baddel\Clipboard`, readable by your account only. Copies that a program marks as not for clipboard history (as password managers do) are not recorded. Windows' own `Win+V` history is separate.

**Linux** (prototype, from 0.3.0)

1. Open **Baddel Clipboard History** from your applications menu, or run `baddel --clipboard-history`. Tick **Keep clipboard history on this computer**.
2. While Baddel is running, copy text, images or files as usual. Open the history (on X11 also with `Alt+Shift+V`, which you can change in **Baddel Settings**; on Wayland bind `baddel --clipboard-history` to a key in your desktop's settings), find an entry and choose **Copy**, then paste with `Ctrl+V`. **Keep File Copy**, **Delete** and **Clear Recent** work as on macOS.
3. It records in X11 sessions and on Wayland desktops that offer the data-control interface, such as sway and other wlroots desktops (tested in automated X11 and sway sessions). GNOME on Wayland and Weston do not let programs read the clipboard in the background, so the window says that nothing can be recorded there; choose a GNOME on Xorg session to use it.

Copies that a password manager marks as secret are not recorded. Many applications set no such mark, so turn history off before copying secrets from them. The history window needs GTK 3. [Clipboard history guide](docs/CLIPBOARD_HISTORY.md)

## Layouts, updates, and privacy

- **Layouts.** Settings support common Arabic and English layouts, including Arabic–PC and British on macOS and Arabic (101), Arabic (102), US and United Kingdom on Windows. You can also add a custom JSON layout file, which Baddel checks before using it. [Layout guide](docs/LAYOUTS.md)
- **Updates.** Choose **Check for Updates** from the menu on macOS or Windows, on Linux choose **Check for Updates** from Baddel's application-menu entry (or run `baddel --update-window`, or `baddel --update` in a terminal). From 0.3.0 on macOS, **Install Update** downloads the new installer, checks that it is signed by Baddel's publisher and notarized by Apple, and opens it in the macOS Installer; nothing is installed without your confirmation. The Installer asks for an administrator password, and Baddel opens again once the Installer has quit. Windows and Linux still open the release page for a manual download, until an update signing key exists. The installing part is built and tested with disposable keys: an installed Windows copy will be updated by the new installer and reopened, a portable copy will replace its own files, a per-user Linux installation will be replaced and restarted, and a `.deb` will be handed to your package manager (PackageKit asks for an administrator's approval). macOS and Windows can check once a day if you enable it, and **Stable releases and previews** in Settings includes pre-releases. [Updates guide](docs/UPDATES.md)
- **Upgrading from 0.2.2 or earlier.** Those versions cannot install an update themselves. Upgrade once by hand: download the new package from the [releases page](https://github.com/Mahmood83367/baddel/releases), quit Baddel, and install it over the old version. Your settings and clipboard history are kept. After that, updates are offered inside Baddel on macOS.
- **Privacy.** Corrections run on your computer when you press the shortcut. Optional clipboard history stays on your computer. Update checks and downloads contact GitHub only, anonymously.

## Contribute and license

When you fork the repository, start from `main` and open pull requests against it. See the contributing guide for building, running the checks, and keeping the two language guides current. [Contributing](CONTRIBUTING.md) · [Packaging releases](docs/RELEASING.md)

**Copyright © 2026 Mahmood.** Baddel uses the [MIT License](LICENSE). Keep the copyright and license notices when distributing copies or substantial portions of the software.
