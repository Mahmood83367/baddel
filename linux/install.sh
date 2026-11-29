#!/bin/sh
# Installs Baddel for the current user only, from this unpacked folder. No root.
#
#   ./install.sh                  asks whether to start Baddel at sign-in (when run in a terminal)
#   ./install.sh --autostart      turns start at sign-in on without asking
#   ./install.sh --no-autostart   leaves it as it is without asking
#
# It copies this folder to   ~/.local/opt/baddel
# links the program at       ~/.local/bin/baddel
# and adds menu entries at  ~/.local/share/applications/app.baddel.Baddel.desktop
#                            ~/.local/share/applications/app.baddel.ClipboardHistory.desktop
#                            ~/.local/share/applications/app.baddel.Settings.desktop
#
# Running it again from a newer folder upgrades. Settings (~/.config/baddel) and
# Start at login are never touched. If any of these places already holds
# something this installer did not put there, it stops before changing anything. Use ./uninstall.sh, or the copy it leaves in
# ~/.local/opt/baddel, to remove Baddel again.
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
DATA="${XDG_DATA_HOME:-$HOME/.local/share}"
TARGET="$HOME/.local/opt/baddel"
BIN="$HOME/.local/bin"
LINK="$BIN/baddel"
ENTRY="$DATA/applications/app.baddel.Baddel.desktop"
CLIPBOARD_ENTRY="$DATA/applications/app.baddel.ClipboardHistory.desktop"
SETTINGS_ENTRY="$DATA/applications/app.baddel.Settings.desktop"
AUTOSTART=ask
case "${1:-}" in
  --autostart) AUTOSTART=yes ;;
  --no-autostart) AUTOSTART=no ;;
  "") ;;
  *) echo "usage: ./install.sh [--autostart | --no-autostart]" >&2; exit 2 ;;
esac
[ -x "$HERE/baddel" ] || { echo "install.sh must stay next to the baddel program." >&2; exit 1; }

# Everything this installer will write is checked first. Until every
# destination is known to be free or its own, nothing is written and nothing
# is run.
refuse() { echo "$1; nothing was changed." >&2; exit 1; }
exists() { [ -e "$1" ] || [ -L "$1" ]; }

# 1. The installation folder: absent, or a real folder carrying this installer's marker.
if exists "$TARGET"; then
  [ ! -L "$TARGET" ] && [ -d "$TARGET" ] && [ -f "$TARGET/.baddel-user-install" ] && [ ! -L "$TARGET/.baddel-user-install" ] \
    || refuse "$TARGET exists and was not created by this installer"
fi
# 2. The launcher: absent, or the link this installer made, pointing into that folder.
if exists "$LINK"; then
  [ -L "$LINK" ] && [ "$(readlink "$LINK")" = "$TARGET/baddel" ] \
    || refuse "$LINK exists and is not the link this installer made"
fi
# 3. The menu entries: absent, or regular files carrying this installer's marker.
for entry in "$ENTRY" "$CLIPBOARD_ENTRY" "$SETTINGS_ENTRY"; do
  if exists "$entry"; then
    [ ! -L "$entry" ] && [ -f "$entry" ] && grep -q '^X-Baddel-User-Install=true$' "$entry" \
      || refuse "$entry exists and was not written by this installer"
  fi
done
# The folders the three live in must be folders, if they exist at all.
for folder in "$HOME/.local/opt" "$BIN" "$DATA/applications"; do
  if exists "$folder" && [ ! -d "$folder" ]; then refuse "$folder is not a folder"; fi
done

# Only a Baddel this installer put there, inside its own folder, is ever run.
if [ -f "$TARGET/.baddel-user-install" ] && [ -f "$TARGET/baddel" ] && [ ! -L "$TARGET/baddel" ] && [ -x "$TARGET/baddel" ]; then
  "$TARGET/baddel" --quit >/dev/null 2>&1 || true
fi

mkdir -p "$TARGET" "$BIN" "$DATA/applications"
rm -rf "$TARGET/shell"
cp "$HERE/baddel" "$TARGET/baddel.new" && mv -f "$TARGET/baddel.new" "$TARGET/baddel"
cp -r "$HERE/shell" "$TARGET/shell"
for file in LICENSE README.txt uninstall.sh; do cp "$HERE/$file" "$TARGET/$file"; done
chmod 755 "$TARGET/baddel" "$TARGET/uninstall.sh"
: > "$TARGET/.baddel-user-install"
# The link was checked above to be absent or this installer's own.
rm -f "$LINK"
ln -s "$TARGET/baddel" "$LINK"
cat > "$ENTRY.new" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Baddel
GenericName=Keyboard layout correction
Comment=Fix text typed with the wrong keyboard layout
Exec="$TARGET/baddel"
TryExec=$TARGET/baddel
Terminal=false
Categories=Utility;Accessibility;
X-Baddel-User-Install=true
Actions=CheckForUpdates;

[Desktop Action CheckForUpdates]
Name=Check for Updates
Exec="$TARGET/baddel" --update-window
DESKTOP
mv -f "$ENTRY.new" "$ENTRY"
cat > "$CLIPBOARD_ENTRY.new" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Baddel Clipboard History
GenericName=Clipboard history
Comment=Find something you copied and copy it again (off until you turn it on)
Exec="$TARGET/baddel" --clipboard-history
TryExec=$TARGET/baddel
Terminal=false
Categories=Utility;
StartupWMClass=app.baddel.ClipboardHistory
X-Baddel-User-Install=true
DESKTOP
mv -f "$CLIPBOARD_ENTRY.new" "$CLIPBOARD_ENTRY"
cat > "$SETTINGS_ENTRY.new" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Baddel Settings
GenericName=Settings
Comment=Start Baddel at sign-in, clipboard history and its shortcut
Exec="$TARGET/baddel" --settings
TryExec=$TARGET/baddel
Terminal=false
Categories=Settings;Utility;
StartupWMClass=app.baddel.Settings
X-Baddel-User-Install=true
DESKTOP
mv -f "$SETTINGS_ENTRY.new" "$SETTINGS_ENTRY"

# Start at sign-in: off unless the user says so. Asked only in a terminal; an
# existing choice is kept, and Baddel Settings can change it at any time.
if [ "$AUTOSTART" = ask ] && [ -t 0 ] && [ -t 1 ] && "$TARGET/baddel" --autostart status 2>/dev/null | grep -q '^startAtLogin=off$'; then
  printf 'Start Baddel when you sign in? [y/N] '
  read -r answer || answer=
  case "$answer" in [yY]*) AUTOSTART=yes ;; esac
fi
if [ "$AUTOSTART" = yes ]; then "$LINK" --autostart enable >/dev/null && echo "Baddel will start when you sign in."; fi

echo "Baddel $("$TARGET/baddel" --version | head -1 | cut -d' ' -f2) is installed in $TARGET."
case ":$PATH:" in *":$BIN:"*) ;; *) echo "Note: $BIN is not on your PATH; run $LINK, or add it to PATH." ;; esac
echo "Start it:              $LINK"
echo "Settings:              Baddel Settings in your applications menu, or $LINK --settings"
echo "Start it at login:     $LINK --autostart enable (or in Baddel Settings)"
echo "Remove it:             $TARGET/uninstall.sh"
