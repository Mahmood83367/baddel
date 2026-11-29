#!/bin/bash
# Checks tools/update-manifest.py with a key that is generated here and deleted
# again: a manifest is written, signed and verified, and every kind of change to
# the manifest, the signature or a package is detected.
set -euo pipefail
cd "$(dirname "$0")/.."
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
TOOL="python3 -I tools/update-manifest.py"
pass=0
ok() { pass=$((pass + 1)); echo "PASS $1"; }
refuses() { if "${@:2}" >/dev/null 2>&1; then echo "FAIL $1"; exit 1; else ok "$1"; fi; }

openssl ecparam -name prime256v1 -genkey -noout -out "$WORK/key.pem" 2>/dev/null
openssl pkey -in "$WORK/key.pem" -pubout -out "$WORK/pub.pem" 2>/dev/null
openssl ecparam -name prime256v1 -genkey -noout 2>/dev/null | openssl pkey -pubout -out "$WORK/other.pem" 2>/dev/null

mkdir "$WORK/dist"
printf 'windows package' > "$WORK/dist/Baddel-9.9.9-windows-x64.zip"
printf 'linux package' > "$WORK/dist/Baddel-9.9.9-linux-x64-prototype.tar.gz"
printf 'debian package' > "$WORK/dist/baddel_9.9.9_amd64.deb"
M="$WORK/dist/baddel-update-stable.json"

$TOOL write stable 9.9.9 "$WORK/dist" >/dev/null
[ "$(python3 -I -c 'import json,sys; d=json.load(open(sys.argv[1])); print(len(d["packages"]), d["channel"], d["version"])' "$M")" = "3 stable 9.9.9" ] && ok "manifest lists the three packages present"
$TOOL sign "$M" "$WORK/key.pem" >/dev/null
$TOOL verify "$M" "$WORK/pub.pem" >/dev/null && ok "signed manifest verifies"
[ "$($TOOL public-key "$WORK/key.pem" | head -c 8)" = "MFkwEwYH" ] && ok "public key is printed as P-256 SubjectPublicKeyInfo"

refuses "another key is refused" $TOOL verify "$M" "$WORK/other.pem"
cp "$M" "$WORK/manifest.bak"
sed -i.tmp 's/"9.9.9"/"9.9.8"/' "$M" && rm -f "$M.tmp"
refuses "a changed manifest is refused" $TOOL verify "$M" "$WORK/pub.pem"
cp "$WORK/manifest.bak" "$M"
printf 'x' >> "$WORK/dist/Baddel-9.9.9-windows-x64.zip"
refuses "a changed package is refused" $TOOL verify "$M" "$WORK/pub.pem"
printf 'windows package' > "$WORK/dist/Baddel-9.9.9-windows-x64.zip"
$TOOL verify "$M" "$WORK/pub.pem" >/dev/null && ok "restored files verify again"
cp "$M.sig" "$WORK/sig.bak"; printf 'junk' > "$M.sig"
refuses "a damaged signature is refused" $TOOL verify "$M" "$WORK/pub.pem"
cp "$WORK/sig.bak" "$M.sig"
rm "$WORK/dist/baddel_9.9.9_amd64.deb"
refuses "a missing package is refused" $TOOL verify "$M" "$WORK/pub.pem"
refuses "a pre-release cannot be written to the stable channel" $TOOL write stable 9.9.9-preview.1 "$WORK/dist"
refuses "a version that is not a version is refused" $TOOL write stable latest "$WORK/dist"
refuses "an unknown channel is refused" $TOOL write nightly 9.9.9 "$WORK/dist"
echo "update-manifest: $pass checks passed"
