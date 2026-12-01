#!/usr/bin/env bash
# Signs a player release bundle (player-spec.md §9, decision D28, issue #197) on the owner's
# release machine, and writes release.json next to it.
#
#   player/release/sign-release.sh <bundle.tar.zst> --key <private-key.pem> --key-id <id>
#                                  [--notes TEXT] [--output-dir DIR] [--pubkey FILE]
#
# The bundle comes from build-bundle.sh (signora-player-<version>-linux-aarch64.tar.zst, with its
# .sha256 beside it). Refuses unless: the checkout is clean, the tag player-v<version> points at
# HEAD (the commit the bundle was built from: build-bundle.sh insists on a clean player/ tree),
# the file name, the bundle's VERSION file and the tag agree, the .sha256 file matches, and the
# key ID is a valid file name with a public key of that name in player/image/release-keys/ that
# verifies the new signature (so a wrong key file is caught here, not on a device).
#
# Signs "signora-release-v1\n{version}\n{sha256}" with Ed25519 (openssl pkeyutl -rawin). The
# private key is a passphrase-encrypted PEM outside the repository; openssl itself prompts for
# the passphrase on the terminal, so it is never in argv, the environment or a file, and the
# decrypted key is never written anywhere. --pubkey checks the signature against that file
# instead of release-keys/<id>.pub (a throwaway dev key, see player-spec.md §9). The output directory defaults to the bundle's.
#
# Test hooks (player/tests/test_sign_release.py), never for a real release:
#   SIGNORA_SIGN_TEST_PASSIN   an openssl -passin argument (e.g. pass:x) for an encrypted test key
# Needs: bash, openssl >= 3.0, git, sha256sum, tar, zstd, GNU stat.
set -euo pipefail
umask 022

die() {
  echo "sign-release: $*" >&2
  exit 1
}
usage() {
  sed -n '2,8p' "$0" >&2
  exit 2
}

[ $# -ge 1 ] || usage
bundle=$1
shift
key= key_id= notes= outdir= pubkey=
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || usage
  case "$1" in
    --key) key=$2 ;;
    --key-id) key_id=$2 ;;
    --notes) notes=$2 ;;
    --output-dir) outdir=$2 ;;
    --pubkey) pubkey=$2 ;;
    *) usage ;;
  esac
  shift 2
done
[ -n "$key" ] && [ -n "$key_id" ] || usage

[[ $key_id =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]] || die "invalid key ID '$key_id'"
case "$key_id" in *..*) die "invalid key ID '$key_id'" ;; esac
# Notes: printable text only, so they are safe in JSON, logs and the dashboard.
if [ ${#notes} -gt 2000 ] || [[ $notes == *[[:cntrl:]]* ]]; then
  die "--notes must be at most 2000 characters, without control characters or newlines"
fi
if [[ $notes == *'"'* || $notes == *'\'* ]]; then
  die "--notes may not contain quotes or backslashes"
fi

openssl version | grep -q '^OpenSSL 3' || die "needs OpenSSL 3 (Ed25519 with -rawin)"
[ -f "$bundle" ] || die "no bundle at $bundle"
[ -f "$key" ] || die "no private key at $key"
here=$(cd "$(dirname "$0")" && pwd)
player=$(cd "$here/.." && pwd)
repo=$(git -C "$player" rev-parse --show-toplevel) || die "not inside a git checkout"
keypath=$(realpath "$key")
case "$keypath/" in "$repo"/*) die "the private key is inside the repository: keep it outside" ;; esac

# Version: from the file name (confirmed below by the VERSION file inside the bundle).
base=$(basename "$bundle")
re='^signora-player-((0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8}))-linux-aarch64\.tar\.zst$'
[[ $base =~ $re ]] || die "'$base' is not signora-player-<version>-linux-aarch64.tar.zst"
version=${BASH_REMATCH[1]}

# Source: clean checkout, tag at HEAD.
[ -z "$(git -C "$repo" status --porcelain)" ] || die "the working tree is not clean"
tag=player-v$version
git -C "$repo" rev-parse -q --verify "refs/tags/$tag" >/dev/null || die "no tag $tag"
[ "$(git -C "$repo" rev-parse "$tag^{commit}")" = "$(git -C "$repo" rev-parse HEAD)" ] ||
  die "tag $tag does not point at HEAD: check out the commit the bundle was built from"

# Digest: from the file, checked against the .sha256 file build-bundle.sh wrote.
sha256=$(sha256sum "$bundle" | cut -d' ' -f1)
size=$(stat -c %s "$bundle")
[ -f "$bundle.sha256" ] || die "no $base.sha256 next to the bundle"
listed=$(cut -d' ' -f1 "$bundle.sha256" | head -n1)
[ "$listed" = "$sha256" ] || die "$base does not match its .sha256 file"
inner=$(tar --zstd -xOf "$bundle" ./VERSION 2>/dev/null) || die "cannot read VERSION from the bundle"
[ "$inner" = "$version" ] || die "the bundle's VERSION is '$inner', its name says '$version'"

pub=${pubkey:-$player/image/release-keys/$key_id.pub}
[ -f "$pub" ] || die "no public key $pub: commit the public key for '$key_id' first"

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
printf 'signora-release-v1\n%s\n%s' "$version" "$sha256" >"$work/message"
passin=()
if [ -n "${SIGNORA_SIGN_TEST_PASSIN:-}" ]; then passin=(-passin "$SIGNORA_SIGN_TEST_PASSIN"); fi
openssl pkeyutl -sign -inkey "$key" "${passin[@]}" -rawin -in "$work/message" -out "$work/sig" ||
  die "signing failed (wrong passphrase or not an Ed25519 key?)"
[ "$(stat -c %s "$work/sig")" = 64 ] || die "the signature is not 64 bytes: is the key Ed25519?"
openssl pkeyutl -verify -pubin -inkey "$pub" -rawin -in "$work/message" -sigfile "$work/sig" \
  >/dev/null || die "the signature does not verify with $pub: wrong key for '$key_id'"
signature=$(base64 -w0 <"$work/sig")

outdir=${outdir:-$(dirname "$bundle")}
mkdir -p "$outdir"
printf '{"version":"%s","sha256":"%s","sizeBytes":%s,"signature":"%s","signingKeyId":"%s","notes":"%s"}\n' \
  "$version" "$sha256" "$size" "$signature" "$key_id" "$notes" >"$work/release.json"
# Atomic: copy next to the target (the work directory may be another file system), then rename.
cp "$work/release.json" "$outdir/.release.json.$$"
mv -f "$outdir/.release.json.$$" "$outdir/release.json"
echo "$outdir/release.json: $version signed with $key_id"
