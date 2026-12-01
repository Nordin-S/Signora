#!/usr/bin/env bash
# Signs a player release bundle (player-spec.md §9, decision D28, issue #197) on the owner's
# release machine, and writes release.json next to it.
#
#   player/release/sign-release.sh <bundle.tar.zst> --key <private-key.pem> --key-id <id>
#                                  [--notes TEXT] [--output-dir DIR] [--pubkey FILE]
#
# The bundle comes from build-bundle.sh (signora-player-<version>-linux-aarch64.tar.zst, with its
# .sha256 beside it). Refuses unless: player/ is clean (git status), the tag player-v<version> points at
# HEAD, the bundle's COMMIT file (written by build-bundle.sh) is that commit, the file name and
# the bundle's VERSION file agree, the .sha256 file matches, and the
# key ID is a valid file name with a public key of that name in player/image/release-keys/ that
# verifies the new signature (so a wrong key file is caught here, not on a device).
#
# Signs "signora-release-v1\n{version}\n{sha256}" with Ed25519 (openssl pkeyutl -rawin). The
# private key is a passphrase-encrypted PEM outside the repository; openssl itself prompts for
# the passphrase on the terminal, so it is never in argv, the environment or a file, and the
# decrypted key is never written anywhere. --pubkey checks the signature against that file
# instead of release-keys/<id>.pub (a throwaway dev key, see player-spec.md §9). The output directory defaults to the bundle's.
#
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

[[ $key_id =~ ^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$ ]] || die "invalid key ID '$key_id'"
# Notes (api-spec.md §4.7): at most 2000 characters, no control characters except line breaks
# and tabs; JSON-escaped below.
stripped=${notes//$'\n'/}
stripped=${stripped//$'\t'/}
if [ ${#notes} -gt 2000 ] || [[ $stripped == *[[:cntrl:]]* ]]; then
  die "--notes must be at most 2000 characters, without control characters (line breaks and tabs are fine)"
fi
json_notes=${notes//\\/\\\\}
json_notes=${json_notes//\"/\\\"}
json_notes=${json_notes//$'\n'/\\n}
json_notes=${json_notes//$'\t'/\\t}

ossl_major=$(openssl version | sed -n 's/^OpenSSL \([0-9]*\)\..*/\1/p')
[ "${ossl_major:-0}" -ge 3 ] || die "needs OpenSSL 3 or newer (Ed25519 with -rawin)"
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
[ -z "$(git -C "$repo" status --porcelain -- player ':!player/dist')" ] || die "player/ has uncommitted changes"
tag=player-v$version
git -C "$repo" rev-parse -q --verify "refs/tags/$tag" >/dev/null || die "no tag $tag"
tag_commit=$(git -C "$repo" rev-parse "$tag^{commit}")
[ "$tag_commit" = "$(git -C "$repo" rev-parse HEAD)" ] ||
  die "tag $tag does not point at HEAD: check out the tagged commit"

# Digest: from the file, checked against the .sha256 file build-bundle.sh wrote.
sha256=$(sha256sum "$bundle" | cut -d' ' -f1)
size=$(stat -c %s "$bundle")
[ -f "$bundle.sha256" ] || die "no $base.sha256 next to the bundle"
listed=$(cut -d' ' -f1 "$bundle.sha256" | head -n1)
[ "$listed" = "$sha256" ] || die "$base does not match its .sha256 file"
inner=$(tar --zstd -xOf "$bundle" ./VERSION 2>/dev/null) || die "cannot read VERSION from the bundle"
[ "$inner" = "$version" ] || die "the bundle's VERSION is '$inner', its name says '$version'"
# Provenance: build-bundle.sh records the commit it built from.
built=$(tar --zstd -xOf "$bundle" ./COMMIT 2>/dev/null) || die "the bundle has no COMMIT file: rebuild it with build-bundle.sh"
[ "$built" = "$tag_commit" ] || die "the bundle was built from $built, not from $tag ($tag_commit)"

pub=${pubkey:-$player/image/release-keys/$key_id.pub}
[ -f "$pub" ] || die "no public key $pub: commit the public key for '$key_id' first"

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
printf 'signora-release-v1\n%s\n%s' "$version" "$sha256" >"$work/message"
openssl pkeyutl -sign -inkey "$key" -rawin -in "$work/message" -out "$work/sig" ||
  die "signing failed (wrong passphrase or not an Ed25519 key?)"
[ "$(stat -c %s "$work/sig")" = 64 ] || die "the signature is not 64 bytes: is the key Ed25519?"
openssl pkeyutl -verify -pubin -inkey "$pub" -rawin -in "$work/message" -sigfile "$work/sig" \
  >/dev/null || die "the signature does not verify with $pub: wrong key for '$key_id'"
signature=$(base64 -w0 <"$work/sig")

outdir=${outdir:-$(dirname "$bundle")}
mkdir -p "$outdir"
printf '{"version":"%s","sha256":"%s","sizeBytes":%s,"signature":"%s","signingKeyId":"%s","notes":"%s"}\n' \
  "$version" "$sha256" "$size" "$signature" "$key_id" "$json_notes" >"$work/release.json"
# Atomic: copy next to the target (the work directory may be another file system), then rename.
cp "$work/release.json" "$outdir/.release.json.$$"
mv -f "$outdir/.release.json.$$" "$outdir/release.json"
echo "$outdir/release.json: $version signed with $key_id"
