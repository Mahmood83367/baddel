#!/bin/bash
# Builds the Linux x64 prototype download from the current source tree:
#
#   dist/Baddel-<version>-linux-x64-prototype.tar.gz
#   dist/Baddel-<version>-linux-x64-prototype.tar.gz.sha256
#
# The archive holds one folder with the self-contained `baddel` binary,
# the opt-in Bash integration (shell/baddel.bash), LICENSE, README.txt and
# SHA256SUMS.txt. Needs the .NET 8 SDK.
#
# BADDEL_RID=linux-arm64 builds for another architecture, for local checks only;
# the published download is x64. For checks only, never for publishing:
#   BADDEL_CHECK_VERSION=98.0.0       a package that reports that version
#   BADDEL_TEST_UPDATE_KEY=<base64>   with it, a TEST build that also trusts that
#                                     disposable update-manifest key
#   BADDEL_NAME_RID=linux-x64         the name an arm64 check build is given
set -euo pipefail
cd "$(dirname "$0")/../.."
VERSION=${BADDEL_CHECK_VERSION:-$(tr -d '[:space:]' < VERSION)}
RID="${BADDEL_RID:-linux-x64}"
NAME="Baddel-$VERSION-${BADDEL_NAME_RID:-$RID}-prototype"
EXTRA=()
if [ -n "${BADDEL_CHECK_VERSION:-}" ]; then EXTRA+=("-p:Version=$BADDEL_CHECK_VERSION"); fi
if [ -n "${BADDEL_TEST_UPDATE_KEY:-}" ]; then
  [ -n "${BADDEL_CHECK_VERSION:-}" ] || { echo "BADDEL_TEST_UPDATE_KEY is only for check packages (BADDEL_CHECK_VERSION)." >&2; exit 1; }
  EXTRA+=("-p:BaddelTestUpdateKey=$BADDEL_TEST_UPDATE_KEY")
fi
STAGE="dist/$NAME"

rm -rf "$STAGE" "dist/$NAME.tar.gz" "dist/$NAME.tar.gz.sha256" dist/linux-publish
mkdir -p "$STAGE"
dotnet publish linux/src/Baddel.Linux/Baddel.Linux.csproj -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:DebugType=none -o dist/linux-publish --nologo -v q ${EXTRA[@]+"${EXTRA[@]}"}
cp dist/linux-publish/baddel "$STAGE/baddel"
chmod 755 "$STAGE/baddel"
rm -rf dist/linux-publish
mkdir -p "$STAGE/shell"
cp shared/shell/baddel.bash "$STAGE/shell/baddel.bash"
cp LICENSE "$STAGE/LICENSE"
# Per-user install and removal for distributions without a package.
cp linux/install.sh linux/uninstall.sh "$STAGE/"
chmod 755 "$STAGE/install.sh" "$STAGE/uninstall.sh"

cat > "$STAGE/README.txt" <<TXT
Baddel $VERSION for Linux (x64) - PROTOTYPE
Copyright (c) 2026 Mahmood. Released under the MIT License (see LICENSE).
https://github.com/Mahmood83367/baddel

This is a prototype, not a supported release. Read "What was tested" before
relying on it.

Prerequisites
  - 64-bit x86 Linux with glibc. .NET does not need to be installed.
  - An X11 session for the built-in shortcut and the Undo popup.
  - These libraries and tools (Debian/Ubuntu package names):
      libx11-6  libxkbcommon0  xkb-data  libatspi2.0-0  at-spi2-core
      x11-xkb-utils (for setxkbmap, used to read the session's layouts)
  - Accessibility (AT-SPI) enabled in your desktop, and applications that
    expose editable text through it.
  - For layout switching: the English and Arabic layouts configured as XKB
    groups of the session, for example:  setxkbmap -layout us,ara

Install  (optional; Baddel also runs straight from this folder)
  Debian, Ubuntu and derivatives: use the .deb from the same release instead:
    sudo apt install ./baddel_${VERSION}_amd64.deb     remove: sudo apt remove baddel
  Any distribution, for your user only, without root:
    ./install.sh        installs to ~/.local/opt/baddel and links ~/.local/bin/baddel
    ~/.local/opt/baddel/uninstall.sh      removes it; your settings and clipboard history are kept
    ~/.local/opt/baddel/uninstall.sh --purge   also removes those
  Settings: "Baddel Settings" in your applications menu, or: baddel --settings
    Start at sign-in, clipboard history and its shortcut, and whether Baddel runs.
  Start at sign-in (off unless you turn it on): tick it in Baddel Settings,
    answer yes when ./install.sh asks (or run ./install.sh --autostart), or:
    baddel --autostart enable | disable | status

Run
  ./baddel               run in the foreground (Ctrl+C or: ./baddel --quit)
  ./baddel --self-check  report what this session supports
  ./baddel --help

Use
  Shortcut (default Ctrl+Alt+space, set in settings.json):
    once   fixes the selected text, or the last word before the caret
    twice  fixes the whole focused field
  On X11 a small "click to Undo" window appears next to the text.
  ./baddel --undo undoes the last correction from a terminal or a key binding.

  On Wayland the app cannot grab keys or place its own window. Bind a key in
  your desktop's keyboard settings to:  /path/to/baddel --trigger
  and, if you want, another to:         /path/to/baddel --undo

In a terminal  (opt-in; works without the desktop parts above)
  Bash command line: add this line to ~/.bashrc, with the folder you unpacked:
    source /path/to/shell/baddel.bash
  The same shortcut then works on the command line: once fixes the last word
  before the cursor, twice quickly the whole line. Ctrl+_ undoes (twice after
  a double press). Nothing is run for you. Needs Bash 4.0 or later and
  libxkbcommon0 with xkb-data; xterm also needs metaSendsEscape.
  ./baddel --terminal-key status   says what is active.
  Claude Code composer: start Claude Code with
    VISUAL="/path/to/baddel --fix-draft" claude
  and press Ctrl+G to fix the whole unsent draft; Ctrl+_ undoes. Nothing is
  sent for you.
  Baddel does not switch the keyboard layout in a terminal.

Clipboard history  (off until you turn it on)
  Open "Baddel Clipboard History" from your applications menu (installed by
  the .deb or install.sh), or run:  ./baddel --clipboard-history
  Tick "Keep clipboard history on this computer". While Baddel is running,
  new copies of text, images and files are recorded; nothing copied earlier
  is. Search, Copy, Keep File Copy..., Delete... and Clear Recent... work as
  on macOS. The same switch from a terminal:  ./baddel --clipboard on | off | status
  Works in X11 sessions, and on Wayland desktops that offer the data-control
  interface (sway and other wlroots desktops). GNOME on Wayland and Weston do
  not offer it: the window says so and nothing is recorded there.
  Needs libxfixes3, and GTK 3 (libgtk-3-0) for the window.
  Stored in ~/.local/share/baddel/clipboard, readable by you only: up to 100
  recent entries, text up to 256 KB, images up to 8 MB each and 64 MB in all,
  and file paths (Keep File Copy saves the files themselves).
  Copies that a password manager marks as secret (x-kde-passwordManagerHint)
  are never recorded; applications that set no marker are recorded.

Settings  (~/.config/baddel/settings.json, all optional)
  {
    "Shortcut": "Ctrl+Alt+space",
    "LatinXkbLayout": "us",   "LatinXkbVariant": null,
    "ArabicXkbLayout": "ara", "ArabicXkbVariant": null,
    "DoublePressMs": 300,
    "SwitchLayout": true,
    "EnableDesktopAccessibility": true
  }
  Qt and KDE applications only describe their text fields while the desktop's
  accessibility switch is on. Baddel turns it on when it starts, if it is off,
  and never turns it off (it lasts until you log out). Set
  "EnableDesktopAccessibility" to false to leave it alone; Baddel then only
  works in GTK applications unless something else turns the switch on.
  ./baddel --focus-report 3   says what Baddel can see in the field you click
  into during the three seconds (roles and reasons, never text).
  A variant of null means "use the variant of this session's group with that
  layout"; "" means the layout's default variant; any other value, such as
  "digits", is that exact variant. The key tables are read from the XKB data
  installed on this computer.

What was tested
  Only this: Ubuntu 24.04 on a GitHub-hosted runner, in an X11 session under
  Xvfb with the openbox window manager, against a GTK 3 text entry.
  Clipboard history: the same X11 session, a headless sway (Wayland with
  data-control), and headless GNOME Mutter and Weston (Wayland without it),
  with synthetic text, images and files only.
  Not tested: any real desktop (GNOME, KDE Plasma, others), any Wayland
  session, the trigger path on Wayland, other toolkits and applications
  (Qt, browsers, Electron, LibreOffice, terminals), and other distributions.

Privacy and safety
  Baddel grabs only its one shortcut combination. It reads no input devices,
  needs no root, and changes no display security setting. Password fields are
  skipped. Nothing is sent anywhere and no text is logged. Corrections never
  use the clipboard; clipboard history, if you turn it on, runs as a separate
  process and keeps what it records on this computer only.

Verify this download
  sha256sum -c SHA256SUMS.txt      (run inside this folder)

Redistribution
  Copies and forks that redistribute Baddel must keep the copyright notice
  and the license notice in LICENSE.
TXT

(cd "$STAGE" && sha256sum baddel shell/baddel.bash install.sh uninstall.sh LICENSE README.txt > SHA256SUMS.txt)
tar -C dist --owner=0 --group=0 -czf "dist/$NAME.tar.gz" "$NAME"
rm -rf "$STAGE"
(cd dist && sha256sum "$NAME.tar.gz" > "$NAME.tar.gz.sha256")
echo "Created dist/$NAME.tar.gz"
cat "dist/$NAME.tar.gz.sha256"
