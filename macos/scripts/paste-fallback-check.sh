#!/bin/bash
# Checks what the paste option does and does not do in applications that are
# not terminals, on real controls in a window this script opens itself:
#
#   macos/scripts/paste-fallback-check.sh
#
# Needs a terminal with Accessibility access and a logged-in desktop. The window
# comes to the front for a few seconds per case, and the paste case puts the
# corrected text on the clipboard for a moment and restores what was there.
# Only the synthetic text "ugd;l hgsghl" is ever edited.
set -u
cd "$(dirname "$0")/.."
swift build >/dev/null 2>&1 || { echo "build failed"; exit 1; }
AX=.build/debug/baddel-axcheck
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
printf 'ugd;l hgsghl' > "$WORK/in.txt"
printf 'عليكم السلام' > "$WORK/out.txt"
failures=0
check() { if [ "$2" = "$3" ]; then echo "PASS $1"; else echo "FAIL $1 [expected: $3] [actual: $2]"; failures=$((failures + 1)); fi; }
clipboard() { pbpaste | shasum -a 256 | cut -d' ' -f1; }

# run KIND [engine arguments…]: opens the fixture, runs the real engine on it,
# and leaves the engine's output in $OUT and the control's final text in $FINAL.
run() {
  local kind=$1; shift
  rm -f "$WORK/final.txt"
  "$AX" --native-fixture --kind "$kind" --text "$WORK/in.txt" --seconds 6 --final-text "$WORK/final.txt" > "$WORK/fixture.out" 2>&1 &
  local fixture=$!
  sleep 2.5
  local pid; pid=$(sed -n 's/pid=//p' "$WORK/fixture.out")
  OUT=$("$AX" --pid "$pid" --mode field --arabic arabic-mac --initial "$WORK/in.txt" --expected "$WORK/out.txt" "$@" 2>&1)
  wait "$fixture"
  FINAL=$(cat "$WORK/final.txt" 2>/dev/null)
}
line() { printf '%s\n' "$OUT" | grep -m1 "^$1" ; }

BEFORE=$(clipboard)

run editable --paste
check "ordinary editable field: corrected by a direct write" "$(line correction=) $(line matchesExpected=)" "correction=ok strategy=selectedText matchesExpected=true"
check "ordinary editable field: the control really holds the corrected text" "$FINAL" "عليكم السلام"

run ignoresWrites --paste
check "field that accepts a write and ignores it, paste option on: corrected by pasting" "$(line correction=) $(line matchesExpected=)" "correction=ok strategy=paste matchesExpected=true"
check "…and the control really holds the corrected text" "$FINAL" "عليكم السلام"
check "…and the clipboard is what it was before" "$(clipboard)" "$BEFORE"

run ignoresWrites --expect-reject writeFailed
check "the same field with the paste option off: refused, unchanged" "$(line correction=) $(line fieldUnchanged=) $FINAL" "correction=rejected reason=writeFailed fieldUnchanged=true ugd;l hgsghl"

# Editable only by typing and pasting, and shown-but-not-editable text, look the
# same from outside: readable, selectable, not writable. Neither is accepted.
run readOnlyToAccessibility --paste --expect-reject unsupportedField
check "field Accessibility cannot write to, paste option on: refused, unchanged" "$(line correction=) $(line fieldUnchanged=) $FINAL" "correction=rejected reason=unsupportedField fieldUnchanged=true ugd;l hgsghl"
run transcript --paste --expect-reject unsupportedField
check "text that is only shown, paste option on: refused, unchanged" "$(line correction=) $(line fieldUnchanged=) $FINAL" "correction=rejected reason=unsupportedField fieldUnchanged=true ugd;l hgsghl"
check "the clipboard was not touched by the refusals" "$(clipboard)" "$BEFORE"

echo "RESULT $([ "$failures" -eq 0 ] && echo pass || echo "fail ($failures)")"
exit "$failures"
