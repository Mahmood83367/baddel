#!/bin/bash
# In-app updates of the Linux app, end to end, against a local test release:
#
#   linux/scripts/update-e2e-check.sh <work folder>
#
# <work folder> holds TEST builds that trust one disposable key, made by the CI step:
#   old/Baddel-97.0.0-linux-x64-prototype.tar.gz   old/baddel_97.0.0_amd64.deb (optional)
#   new/Baddel-98.0.0-linux-x64-prototype.tar.gz   new/baddel_98.0.0_amd64.deb
#   key.pem   the disposable private key (never a real one)
#
# Run inside a session with D-Bus and the accessibility bus (dbus-run-session, xvfb-run).
# The 98.0.0 manifest is written and signed with tools/update-manifest.py, and a
# GitHub-like release list and the files are served from 127.0.0.1.
#   1. A per-user installation (install.sh) of 97.0.0, running: refusals through
#      `baddel --update` (a manifest changed by one byte, another key, a package changed
#      by one byte), then a real update through the Baddel Updates window, operated through
#      the accessibility bus: Download, progress, Install, restart.
#   2. With BADDEL_UPDATE_DEB=1 (needs sudo): the .deb of 97.0.0 installed by apt; the
#      verified 98.0.0 .deb handed to PackageKit (a stand-in pkcon that records how it was
#      called, since a real authorization dialog needs a person), and the documented
#      command when PackageKit is absent.
# Synthetic data only; the home folder is temporary. Results go to RESULTS_FILE if set.
set -u
WORK=$(realpath "$1")
REPO=$(cd "$(dirname "$0")/../.." && pwd)
RESULTS="${RESULTS_FILE:-$(mktemp)}"
: > "$RESULTS"
failures=0
say() { echo "$1" | tee -a "$RESULTS"; }
check() { if [ "$2" = "$3" ]; then say "PASS $1"; else say "FAIL $1 [expected: $3] [actual: $2]"; failures=$((failures + 1)); fi; }

SERVE=$(mktemp -d); DL="$SERVE/download/v98.0.0"; mkdir -p "$DL"
cp "$WORK"/new/* "$DL/"
python3 "$REPO/tools/update-manifest.py" write stable 98.0.0 "$DL" >/dev/null
MANIFEST="$DL/baddel-update-stable.json"
python3 "$REPO/tools/update-manifest.py" sign "$MANIFEST" "$WORK/key.pem" >/dev/null
cp "$MANIFEST" "$WORK/manifest.good"; cp "$MANIFEST.sig" "$WORK/sig.good"
python3 - "$DL" "$SERVE/releases" <<'PY'
import hashlib, json, os, sys
folder, out = sys.argv[1:3]
assets = [{"name": n, "size": os.path.getsize(os.path.join(folder, n)),
           "browser_download_url": f"https://github.com/Mahmood83367/baddel/releases/download/v98.0.0/{n}",
           "digest": "sha256:" + hashlib.sha256(open(os.path.join(folder, n), "rb").read()).hexdigest()}
          for n in sorted(os.listdir(folder))]
json.dump([{"tag_name": "v98.0.0", "draft": False, "prerelease": False,
            "html_url": "https://github.com/Mahmood83367/baddel/releases/tag/v98.0.0", "assets": assets}], open(out, "w"))
PY
PORT=18766
python3 -m http.server "$PORT" --bind 127.0.0.1 --directory "$SERVE" >/dev/null 2>&1 &
SERVER=$!
sleep 1
export BADDEL_UPDATE_TEST_ORIGIN="http://127.0.0.1:$PORT"
export HOME=$(mktemp -d)
unset XDG_CONFIG_HOME XDG_DATA_HOME XDG_STATE_HOME BADDEL_SETTINGS_DIR BADDEL_UPDATES_DIR
export GTK_MODULES=gail:atk-bridge NO_AT_BRIDGE=0 GTK_A11Y=atspi
cleanup() { pkill -f "$HOME/.local/opt/baddel/baddel" 2>/dev/null; kill "$SERVER" 2>/dev/null; rm -rf "$SERVE"; }
trap cleanup EXIT

say "-- in-app updates of the Linux app, against a local test release (TEST builds, disposable key) --"
OLD=$(mktemp -d); tar -xzf "$WORK"/old/Baddel-97.0.0-linux-x64-prototype.tar.gz -C "$OLD"
"$OLD"/Baddel-97.0.0-linux-x64-prototype/install.sh --no-autostart >/dev/null 2>&1
BADDEL="$HOME/.local/bin/baddel"
check "the old TEST version is installed for this user" "$("$BADDEL" --version | head -1)" "Baddel 97.0.0 (Linux prototype)"
check "it is a TEST build that can install updates" "$("$BADDEL" --check-updates stable | tail -1)" "automaticInstallationPossible=True testBuild=True"
check "start at sign-in is turned on for the check" "$("$BADDEL" --autostart enable | head -1)" "startAtLogin=on"
AUTOSTART_ENTRY="$HOME/.config/autostart/app.baddel.Baddel.desktop"
# Settings of the user's own: clipboard history on, a history shortcut of their choice.
mkdir -p "$HOME/.config/baddel"; chmod 700 "$HOME/.config/baddel"
printf '{"Record":true,"Shortcut":"Ctrl+Alt+h"}' > "$HOME/.config/baddel/clipboard.json"; chmod 600 "$HOME/.config/baddel/clipboard.json"
SETTINGS_SUM=$(sha256sum "$HOME/.config/baddel/clipboard.json" | cut -d' ' -f1)
SETTINGS_ENTRY="$HOME/.local/share/applications/app.baddel.Settings.desktop"
check "the per-user installation has its launcher and Baddel Settings menu entry" "$(test -L "$BADDEL" && test -f "$SETTINGS_ENTRY" && echo yes)" yes
"$BADDEL" > "$HOME/baddel.log" 2>&1 &
for _ in $(seq 1 50); do grep -q "status=ready" "$HOME/baddel.log" 2>/dev/null && break; sleep 0.1; done
check "and running" "$(grep -c 'status=ready' "$HOME/baddel.log")" 1

refuse() {  # name, expected words
  local out; out=$("$BADDEL" --update stable --yes 2>&1)
  check "refused: $1" "$(echo "$out" | grep -c "$2")$("$HOME/.local/opt/baddel/baddel" --version | head -1)" "1Baddel 97.0.0 (Linux prototype)"
}
python3 - "$MANIFEST" <<'PY'
import sys; p = sys.argv[1]; b = bytearray(open(p, "rb").read()); b[20] ^= 1; open(p, "wb").write(b)
PY
refuse "a manifest changed by one byte" "The update was refused"
cp "$WORK/manifest.good" "$MANIFEST"
openssl ecparam -name prime256v1 -genkey -noout -out "$HOME/other.pem" 2>/dev/null
python3 "$REPO/tools/update-manifest.py" sign "$MANIFEST" "$HOME/other.pem" >/dev/null
refuse "a manifest signed by another key" "The update was refused"
cp "$WORK/sig.good" "$MANIFEST.sig"
TAR="$DL/Baddel-98.0.0-linux-x64-prototype.tar.gz"; cp "$TAR" "$HOME/tar.good"
python3 - "$TAR" <<'PY'
import sys; p = sys.argv[1]; b = bytearray(open(p, "rb").read()); b[-100] ^= 1; open(p, "wb").write(b)
PY
refuse "a package changed by one byte" "not the file this release describes"
cp "$HOME/tar.good" "$TAR"

# The window, as a person uses it.
"$BADDEL" --update-window stable >/dev/null 2>&1 &
python3 - "$HOME" <<'PY' | tee -a "$RESULTS"
import sys, time, subprocess
import gi; gi.require_version("Atspi", "2.0"); from gi.repository import Atspi
home = sys.argv[1]
def app():
    d = Atspi.get_desktop(0)
    for i in range(d.get_child_count()):
        try:
            c = d.get_child_at_index(i)
            if c and c.get_name() == "app.baddel.Updates": return c
        except Exception: pass
def find(root, role=None, name=None):
    stack = [root] if root else []
    while stack:
        n = stack.pop()
        try:
            if (role is None or n.get_role_name() == role) and (name is None or n.get_name() == name) and n.get_state_set().contains(Atspi.StateType.SHOWING): return n
            stack.extend(n.get_child_at_index(i) for i in range(n.get_child_count()))
        except Exception: pass
def text():
    a = app(); l = find(a, role="label") if a else None
    return (l.get_name() or "") if l else ""
def wait(cond, s=60):
    end = time.time() + s
    while time.time() < end:
        try:
            v = cond()
            if v: return v
        except Exception: pass
        time.sleep(0.2)
ok = lambda name, v: print(("PASS " if v else "FAIL ") + name)
ok("the Baddel Updates window offers 98.0.0", wait(lambda: "Baddel 98.0.0 is available" in text()))
find(app(), role="push button", name="Download").get_action_iface().do_action(0)
ok("after Download it is verified and asks before installing", wait(lambda: "downloaded and verified" in text() and "Install it now" in text()))
find(app(), role="push button", name="Install").get_action_iface().do_action(0)
ok("Install replaces the per-user installation and restarts Baddel", wait(lambda: "is installed" in text() and "started again" in text(), 120))
PY
check "the installed program is 98.0.0" "$("$HOME/.local/opt/baddel/baddel" --version | head -1)" "Baddel 98.0.0 (Linux prototype)"
check "and it is the one running" "$(pgrep -fc "^$HOME/.local/opt/baddel/baddel$" || true)" 1
check "start at sign-in is still on after the update, pointing at the same launcher" \
  "$("$BADDEL" --autostart status | head -1) $(grep '^Exec=' "$AUTOSTART_ENTRY")" "startAtLogin=on Exec=$HOME/.local/bin/baddel"
check "the clipboard history setting and its shortcut are unchanged after the update" "$(sha256sum "$HOME/.config/baddel/clipboard.json" | cut -d' ' -f1)" "$SETTINGS_SUM"
check "the launcher still starts the installed 98.0.0, and Baddel Settings is still in the menu" \
  "$("$BADDEL" --version | head -1) $(readlink -f "$BADDEL") $(grep -c '^Exec=.*--settings' "$SETTINGS_ENTRY")" \
  "Baddel 98.0.0 (Linux prototype) $HOME/.local/opt/baddel/baddel 1"
check "now up to date" "$("$BADDEL" --update stable --yes | tail -1)" "Baddel is up to date. You have 98.0.0; the newest is 98.0.0."
check "nothing is left in the updates folder" "$(ls -A "$HOME/.local/state/baddel/updates" 2>/dev/null | grep -v '^staged$' | wc -l | tr -d ' ')" 0

if [ "${BADDEL_UPDATE_DEB:-0}" = 1 ]; then
  say "-- a .deb installation: the verified package goes to the package manager --"
  pkill -f "$HOME/.local/opt/baddel/baddel" 2>/dev/null
  sudo apt-get install -y -q "$WORK"/old/baddel_97.0.0_amd64.deb >/dev/null 2>&1
  check "the .deb of 97.0.0 is installed" "$(/usr/bin/baddel --version | head -1)" "Baddel 97.0.0 (Linux prototype)"
  FAKE=$(mktemp -d)
  printf '#!/bin/sh\necho "$@" > "%s/pkcon-called"\nsha256sum "$3" | cut -d" " -f1 >> "%s/pkcon-called"\nexit 0\n' "$FAKE" "$FAKE" > "$FAKE/pkcon"
  chmod +x "$FAKE/pkcon"
  OUT=$(PATH="$FAKE:$PATH" /usr/bin/baddel --update stable --yes 2>&1)
  check "it hands the verified .deb to PackageKit (install-local, its own authorization)" \
    "$(head -1 "$FAKE/pkcon-called" | cut -d' ' -f1-2)" "--noninteractive install-local"
  check "the file handed over is exactly the release's .deb" "$(sed -n 2p "$FAKE/pkcon-called")" "$(sha256sum "$DL/baddel_98.0.0_amd64.deb" | cut -d' ' -f1)"
  check "and says the package manager installed it" "$(echo "$OUT" | grep -c 'installed by your package manager')" 1
  NONE=$(mktemp -d)
  OUT=$(PATH="$NONE" /usr/bin/baddel --update stable --yes 2>&1)
  check "without PackageKit it gives the package manager's own command" "$(echo "$OUT" | grep -c 'sudo apt install')" 1
  check "and never runs anything as root itself (no sudo prompt, nothing installed)" "$(/usr/bin/baddel --version | head -1)" "Baddel 97.0.0 (Linux prototype)"
  sudo apt-get remove -y -q baddel >/dev/null 2>&1
fi

failures=$(grep -c '^FAIL' "$RESULTS" || true)
say "RESULT $([ "$failures" -eq 0 ] && echo pass || echo "fail ($failures)")"
exit "$failures"
