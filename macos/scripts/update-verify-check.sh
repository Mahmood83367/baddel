#!/bin/bash
# Checks the macOS updater's package verification against real files:
#
#   macos/scripts/update-verify-check.sh <notarized Baddel installer> <its version>
#
# A notarized installer has to exist for this: CI runs it against the published
# 0.2.2 installer, and the release procedure against each new one. It installs
# nothing and opens nothing: every case only asks the built app whether it
# would accept a file. Uses a throwaway updates folder.
set -u
GOOD=$(cd "$(dirname "$1")" && pwd)/$(basename "$1")
VERSION=$2
[ -f "$GOOD" ] || { echo "No such file: $1"; exit 2; }
cd "$(dirname "$0")/.."
./scripts/build-app.sh >/dev/null || exit 1
APP=build/Baddel.app/Contents/MacOS/Baddel
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
export BADDEL_UPDATES_DIR="$WORK/updates" BADDEL_SETTINGS_SUITE="app.baddel.updatecheck$$"
failures=0
check() { if [ "$2" = "$3" ]; then echo "PASS $1"; else echo "FAIL $1 [expected: $3] [actual: $2]"; failures=$((failures + 1)); fi; }
verdict() { "$APP" --update-verify "$1" "$2" | tail -1; }

check "the notarized installer is accepted" "$(verdict "$GOOD" "$VERSION")" "verify=accepted"
check "the same file under another version number is refused" "$(verdict "$GOOD" 9.9.9)" "verify=refused reason=wrongVersion"

cp "$GOOD" "$WORK/changed.pkg"
SIZE=$(stat -f %z "$GOOD")
printf 'x' | dd of="$WORK/changed.pkg" bs=1 seek=$((SIZE / 2)) conv=notrunc 2>/dev/null
check "one changed byte in the payload: refused" "$(verdict "$WORK/changed.pkg" "$VERSION" | cut -d' ' -f1)" "verify=refused"

head -c $((SIZE - 4096)) "$GOOD" > "$WORK/cut.pkg"
check "a download that was cut short: refused" "$(verdict "$WORK/cut.pkg" "$VERSION" | cut -d' ' -f1)" "verify=refused"

# The same payload re-wrapped without a signature, as anyone could build it.
pkgutil --expand "$GOOD" "$WORK/expanded" && pkgutil --flatten "$WORK/expanded" "$WORK/unsigned.pkg"
check "the same contents without a signature: refused" "$(verdict "$WORK/unsigned.pkg" "$VERSION")" "verify=refused reason=notSigned"

# A package with a script added, re-wrapped: refused before its contents matter.
mkdir -p "$WORK/expanded/component.pkg/Scripts" && printf '#!/bin/sh\nexit 0\n' > "$WORK/expanded/component.pkg/Scripts/postinstall"
pkgutil --flatten "$WORK/expanded" "$WORK/scripted.pkg"
check "a package with a script added: refused" "$(verdict "$WORK/scripted.pkg" "$VERSION" | cut -d' ' -f1)" "verify=refused"

printf 'not a package' > "$WORK/junk.pkg"
check "a file that is not a package: refused" "$(verdict "$WORK/junk.pkg" "$VERSION" | cut -d' ' -f1)" "verify=refused"
check "a missing file: refused" "$(verdict "$WORK/none.pkg" "$VERSION" | cut -d' ' -f1)" "verify=refused"

# Recovery, with the real installer standing in for a download.
mkdir -p "$BADDEL_UPDATES_DIR"
resolve() { "$APP" --update-pending --as-version "$1" | sed 's/(.*//'; }
check "an empty updates folder: nothing to do" "$(resolve 0.0.1)" "pending=nothing"
printf 'half a download' > "$BADDEL_UPDATES_DIR/Baddel-$VERSION-macos-universal.pkg.partial"
check "an interrupted download is removed and nothing is offered" "$(resolve 0.0.1)$(ls "$BADDEL_UPDATES_DIR" | wc -l | tr -d ' ')" "pending=nothing0"
record() { cp "$GOOD" "$BADDEL_UPDATES_DIR/pkg.pkg"; printf '{"version":"%s","fileName":"pkg.pkg","stage":"installing","from":"0.0.1"}' "$VERSION" > "$BADDEL_UPDATES_DIR/state.json"; }
record
check "installation started but the old version is still running: offered again" "$(resolve 0.0.1)" "pending=resumable"
cp "$WORK/changed.pkg" "$BADDEL_UPDATES_DIR/pkg.pkg"
check "the waiting package was altered: discarded" "$(resolve 0.0.1)$(ls "$BADDEL_UPDATES_DIR" | wc -l | tr -d ' ')" "pending=discarded0"
record
check "the new version is running: finished, folder emptied" "$(resolve "$VERSION")$(ls "$BADDEL_UPDATES_DIR" | wc -l | tr -d ' ')" "pending=completed0"
printf '{"version":"%s","fileName":"../../escape.pkg","stage":"verified","from":"0.0.1"}' "$VERSION" > "$BADDEL_UPDATES_DIR/state.json"
check "a record that points outside the folder: discarded" "$(resolve 0.0.1)" "pending=discarded"

defaults delete "$BADDEL_SETTINGS_SUITE" >/dev/null 2>&1
echo "RESULT $([ "$failures" -eq 0 ] && echo pass || echo "fail ($failures)")"
exit "$failures"
