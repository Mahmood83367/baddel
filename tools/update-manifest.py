#!/usr/bin/env python3
"""Writes, signs and checks the update manifest of a release.

  tools/update-manifest.py write  CHANNEL VERSION DIST_DIR
      Writes DIST_DIR/baddel-update-CHANNEL.json describing the packages of
      VERSION found in DIST_DIR (size and SHA-256 of each file as it is).

  tools/update-manifest.py sign   MANIFEST PRIVATE_KEY.pem
      Writes MANIFEST.sig: an ECDSA P-256 / SHA-256 signature (DER) over the
      exact bytes of MANIFEST. The key file is only read by openssl; this
      script never prints or copies it.

  tools/update-manifest.py verify MANIFEST PUBLIC_KEY.pem
      Checks MANIFEST.sig against MANIFEST, and every package next to it
      against the manifest. Exit code 0 only if all of it holds.

  tools/update-manifest.py public-key PRIVATE_KEY.pem
      Prints the public half as base64 DER (SubjectPublicKeyInfo), the form
      the apps' lists of trusted keys take.

The private key stays offline with the maintainer. It is never committed,
never given to CI, and never placed in a release. See docs/UPDATES.md.
"""
import hashlib
import json
import os
import re
import subprocess
import sys

DOWNLOAD = "https://github.com/Mahmood83367/baddel/releases/download/"
CHANNELS = ("stable", "preview")
VERSION = re.compile(r"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")
# platform, arch, minOS, file name. The names are the ones the apps ask for.
PACKAGES = (
    ("macos", "universal", "13.0", "Baddel-{v}-macos-universal.pkg"),
    ("windows", "x64", "10.0", "Baddel-{v}-windows-x64.zip"),
    ("windows-setup", "x64", "10.0", "Baddel-{v}-windows-x64-setup.exe"),
    ("linux", "x64", "0", "Baddel-{v}-linux-x64-prototype.tar.gz"),
    ("linux-deb", "x64", "0", "baddel_{v}_amd64.deb"),
)


def fail(message):
    print(message, file=sys.stderr)
    sys.exit(1)


def digest(path):
    sha = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            sha.update(chunk)
    return sha.hexdigest(), os.path.getsize(path)


def write(channel, version, dist):
    if channel not in CHANNELS:
        fail("channel must be stable or preview")
    if not VERSION.match(version):
        fail("version must look like 1.2.3 or 1.2.3-preview.1")
    if channel == "stable" and "-" in version:
        fail("a pre-release version cannot go to the stable channel")
    packages = []
    for platform, arch, min_os, pattern in PACKAGES:
        name = pattern.format(v=version)
        path = os.path.join(dist, name)
        if not os.path.isfile(path):
            continue
        sha, size = digest(path)
        packages.append({"platform": platform, "arch": arch, "minOS": min_os,
                         "url": f"{DOWNLOAD}v{version}/{name}", "sha256": sha, "size": size})
    if not packages:
        fail(f"no package of {version} found in {dist}")
    target = os.path.join(dist, f"baddel-update-{channel}.json")
    with open(target, "w", encoding="utf-8", newline="\n") as handle:
        json.dump({"schema": 1, "channel": channel, "version": version, "packages": packages}, handle, indent=2)
        handle.write("\n")
    print(f"wrote {target} ({len(packages)} packages)")


def sign(manifest, key):
    result = subprocess.run(["openssl", "dgst", "-sha256", "-sign", key, "-out", manifest + ".sig", manifest])
    if result.returncode != 0:
        fail("openssl could not sign the manifest")
    print(f"wrote {manifest}.sig")


def verify(manifest, public_key):
    result = subprocess.run(["openssl", "dgst", "-sha256", "-verify", public_key, "-signature", manifest + ".sig", manifest],
                            capture_output=True, text=True)
    if result.returncode != 0:
        fail("signature does NOT match the manifest")
    with open(manifest, encoding="utf-8") as handle:
        data = json.load(handle)
    if data.get("schema") != 1 or data.get("channel") not in CHANNELS or not VERSION.match(data.get("version", "")):
        fail("manifest is not a schema 1 manifest")
    if os.path.basename(manifest) != f"baddel-update-{data['channel']}.json":
        fail("the file name does not match the manifest's channel")
    folder = os.path.dirname(os.path.abspath(manifest))
    for package in data["packages"]:
        prefix = f"{DOWNLOAD}v{data['version']}/"
        if not package["url"].startswith(prefix) or "/" in package["url"][len(prefix):]:
            fail(f"package url outside this release: {package['url']}")
        path = os.path.join(folder, package["url"][len(prefix):])
        if not os.path.isfile(path):
            fail(f"package missing next to the manifest: {os.path.basename(path)}")
        if digest(path) != (package["sha256"], package["size"]):
            fail(f"package does NOT match the manifest: {os.path.basename(path)}")
    print(f"ok: signature and {len(data['packages'])} packages match")


def public_key(key):
    der = subprocess.run(["openssl", "pkey", "-in", key, "-pubout", "-outform", "DER"], capture_output=True)
    if der.returncode != 0:
        fail("openssl could not read the key")
    import base64
    print(base64.b64encode(der.stdout).decode("ascii"))


def main(argv):
    if len(argv) == 5 and argv[1] == "write":
        write(argv[2], argv[3], argv[4])
    elif len(argv) == 4 and argv[1] == "sign":
        sign(argv[2], argv[3])
    elif len(argv) == 4 and argv[1] == "verify":
        verify(argv[2], argv[3])
    elif len(argv) == 3 and argv[1] == "public-key":
        public_key(argv[2])
    else:
        fail(__doc__)


if __name__ == "__main__":
    main(sys.argv)
