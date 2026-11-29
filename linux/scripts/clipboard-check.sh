#!/bin/bash
# Runs linux/scripts/clipboard-check.py in a throwaway desktop session of the named kind:
#
#   linux/scripts/clipboard-check.sh <baddel> x11      # X11 under Xvfb with Openbox
#   linux/scripts/clipboard-check.sh <baddel> sway     # Wayland, wlroots data-control (headless sway)
#   linux/scripts/clipboard-check.sh <baddel> mutter   # Wayland, GNOME's compositor (headless): no data-control
#   linux/scripts/clipboard-check.sh <baddel> weston   # Wayland, Weston (headless): no data-control
#
# Start it with a session D-Bus, for example `dbus-run-session -- …`; for x11 also inside
# `xvfb-run`. The runtime folder, home folder and history are temporary. Results go to
# RESULTS_FILE if it is set. Only synthetic text, images and files are used.
set -u
BADDEL=$(realpath "$1")
KIND=$2
HERE=$(cd "$(dirname "$0")" && pwd)
RESULTS="${RESULTS_FILE:-/dev/null}"
export GTK_MODULES=gail:atk-bridge NO_AT_BRIDGE=0 GTK_A11Y=atspi
gsettings set org.gnome.desktop.interface toolkit-accessibility true 2>/dev/null || true
RUNTIME=$(mktemp -d)
chmod 700 "$RUNTIME"
COMPOSITOR=
cleanup() { [ -n "$COMPOSITOR" ] && kill "$COMPOSITOR" 2>/dev/null; rm -rf "$RUNTIME"; }
trap cleanup EXIT

wayland_ready() {
  for _ in $(seq 1 100); do
    socket=$(ls "$RUNTIME" 2>/dev/null | grep -E '^wayland-[0-9]+$|^baddel-' | grep -v lock | head -1)
    [ -n "$socket" ] && [ -S "$RUNTIME/$socket" ] && { export WAYLAND_DISPLAY=$socket; return 0; }
    sleep 0.1
  done
  echo "the compositor did not start"; return 1
}

case "$KIND" in
  x11)
    openbox >/dev/null 2>&1 &
    sleep 1
    export XDG_SESSION_TYPE=x11 XDG_CURRENT_DESKTOP=openbox
    exec > >(tee -a "$RESULTS") 2>&1
    python3 "$HERE/clipboard-check.py" --bin "$BADDEL" --session x11
    ;;
  sway|mutter|weston)
    # For mutter and weston an X display (Xvfb, as XWayland would be) is left in place when
    # there is one: the recorder must ignore it on Wayland rather than watch it.
    [ "$KIND" = sway ] && unset DISPLAY
    export XDG_RUNTIME_DIR=$RUNTIME XDG_SESSION_TYPE=wayland GDK_BACKEND=wayland
    case "$KIND" in
      sway)
        printf 'output * resolution 1280x800\n' > "$RUNTIME/sway.conf"
        WLR_BACKENDS=headless WLR_RENDERER=pixman WLR_LIBINPUT_NO_DEVICES=1 sway -c "$RUNTIME/sway.conf" >/dev/null 2>&1 &
        export XDG_CURRENT_DESKTOP=sway ;;
      mutter)
        mutter --headless --wayland --no-x11 --virtual-monitor 1280x800 --wayland-display baddel-mutter >/dev/null 2>&1 &
        export XDG_CURRENT_DESKTOP=GNOME ;;
      weston)
        weston --backend=headless --socket=baddel-weston --idle-time=0 >/dev/null 2>&1 &
        export XDG_CURRENT_DESKTOP=weston ;;
    esac
    COMPOSITOR=$!
    wayland_ready || exit 1
    sleep 1
    exec > >(tee -a "$RESULTS") 2>&1
    if [ "$KIND" = sway ]; then
      python3 "$HERE/clipboard-check.py" --bin "$BADDEL" --session wayland
    else
      python3 "$HERE/clipboard-check.py" --bin "$BADDEL" --session wayland --expect-unavailable
    fi
    ;;
  *) echo "usage: $0 <baddel> x11|sway|mutter|weston"; exit 2 ;;
esac
