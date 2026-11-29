#!/bin/bash
# Baddel Settings, start at sign-in and the Clipboard History shortcut, across real sessions:
#
#   linux/scripts/settings-check.sh <baddel>
#
# Three throwaway sessions share one temporary home folder:
#   configure  X11 (Xvfb, Openbox): the Settings window turns start at sign-in and history on
#   login      a new X11 session that runs the autostart entries as a desktop does at sign-in,
#              then presses the history shortcut
#   wayland    headless sway: the same window, which must explain what Wayland does not allow
# Needs xvfb-run, dbus-run-session, openbox, dex, xdotool, sway and python3-gi with Atspi.
# Results go to RESULTS_FILE if set. Nothing personal is read or changed.
set -u
BADDEL=$(realpath "$1")
HERE=$(cd "$(dirname "$0")" && pwd)
RESULTS="${RESULTS_FILE:-/dev/null}"
export HOME=$(mktemp -d)
unset XDG_CONFIG_HOME XDG_DATA_HOME BADDEL_SETTINGS_DIR BADDEL_CLIPBOARD_DIR
export GTK_MODULES=gail:atk-bridge NO_AT_BRIDGE=0 GTK_A11Y=atspi
status=0
x11_phase() {
  dbus-run-session -- xvfb-run -a -s "-screen 0 1280x800x24" bash -c '
    export XDG_SESSION_TYPE=x11 XDG_CURRENT_DESKTOP=Openbox XDG_RUNTIME_DIR=$(mktemp -d); chmod 700 "$XDG_RUNTIME_DIR"
    gsettings set org.gnome.desktop.interface toolkit-accessibility true 2>/dev/null || true
    setxkbmap -layout us,ara; openbox >/dev/null 2>&1 & sleep 1
    python3 "$0" --bin "$1" --phase "$2"' "$HERE/settings-check.py" "$BADDEL" "$1"
}
{
  x11_phase configure || status=1
  # A different session: a new D-Bus, a new display, a new runtime folder.
  x11_phase login || status=1
  rm -f "$HOME/.config/autostart/app.baddel.Baddel.desktop" "$HOME/.config/baddel/clipboard.json"
  dbus-run-session -- bash -c '
    export XDG_RUNTIME_DIR=$(mktemp -d); chmod 700 "$XDG_RUNTIME_DIR"; unset DISPLAY
    export XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=sway GDK_BACKEND=wayland
    printf "output * resolution 1280x800\n" > "$XDG_RUNTIME_DIR/sway.conf"
    WLR_BACKENDS=headless WLR_RENDERER=pixman WLR_LIBINPUT_NO_DEVICES=1 sway -c "$XDG_RUNTIME_DIR/sway.conf" >/dev/null 2>&1 &
    for _ in $(seq 1 100); do s=$(ls "$XDG_RUNTIME_DIR" | grep -E "^wayland-[0-9]+$" | head -1); [ -n "$s" ] && break; sleep 0.1; done
    export WAYLAND_DISPLAY=$s; sleep 1
    python3 "$0" --bin "$1" --phase wayland; code=$?; kill %1 2>/dev/null; exit $code' "$HERE/settings-check.py" "$BADDEL" || status=1
  exit "$status"
} 2>&1 | grep --line-buffered -vE "^(dbus-daemon|SpiRegistry|\(|Gtk-|$)" | tee -a "$RESULTS"
result=${PIPESTATUS[0]}
rm -rf "$HOME"
exit "$result"
