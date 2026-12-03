#!/usr/bin/env bash
# Builds the Signora player image (player-spec.md §2) with pi-gen in Docker: Raspberry Pi OS
# Lite 64-bit (trixie) plus the stage in player/image/stage-signora/ and a release bundle from
# player/release/build-bundle.sh as the bootstrap release.
#
#   player/image/build-image.sh <imageVersion> <bundle.tar.zst> [options]
#
#   --api-base-url URL      signora.toml api_base_url (default https://device.example.com;
#                           editable on the boot partition before first boot, §2.4)
#   --dashboard-hint HOST   signora.toml dashboard_hint (default app.example.com)
#   --wifi-country CC       signora.toml wifi_country, the regulatory country Wi-Fi needs
#                           (ISO 3166 alpha-2, e.g. SE; also editable before first boot)
#   --output DIR            where the image goes (default player/dist/)
#   IMAGE_FLAVOR=dev        development image: SSH with --ssh-key only, passwordless sudo for
#                           user signora-dev, a getty on tty2, allow_insecure_http = true.
#     --ssh-key FILE        public key for signora-dev (required for dev)
#     --release-key FILE    dev only, repeatable: an extra release public key (PEM, Ed25519) for
#                           testing self-update with a throwaway key; the key ID is the file name
#                           without .pub (player-spec.md §9)
#
# Release keys (D28): every player/image/release-keys/*.pub goes to
# /etc/signora/release-keys/<keyId>.pub. A production image needs at least two (the primary and
# the recovery key) and refuses to build with fewer; a dev image takes whatever is there (zero
# or more) plus the --release-key files.
#
# Writes signora-player-<imageVersion>[-dev]-arm64.img.xz, its .sha256 and the package list
# (.info). Needs Docker (privileged containers), git, openssl, sha256sum and qemu-user binfmt for
# aarch64 with the F flag on an x86 host. Takes about 40 minutes.
set -euo pipefail

# pi-gen, arm64 branch, pinned (trixie).
PIGEN_REPO=https://github.com/RPi-Distro/pi-gen
PIGEN_COMMIT=c0d2c9f2cffc08bc56850b0a3eb23178f4226e8a

usage() { sed -n '2,30p' "$0" >&2; exit 2; }
[ $# -ge 2 ] || usage
version=$1 bundle=$2
shift 2

flavor=${IMAGE_FLAVOR:-production}
api=https://device.example.com hint=app.example.com
here=$(cd "$(dirname "$0")" && pwd)
player=$(cd "$here/.." && pwd)
output=$player/dist
ssh_key= country=
extra_keys=()
while [ $# -gt 0 ]; do
  case "$1" in --*) [ $# -ge 2 ] || usage ;; esac
  case "$1" in
    --api-base-url) api=$2; shift 2 ;;
    --dashboard-hint) hint=$2; shift 2 ;;
    --output) output=$2; shift 2 ;;
    --wifi-country) country=$2; shift 2 ;;
    --ssh-key) ssh_key=$2; shift 2 ;;
    --release-key) extra_keys+=("$2"); shift 2 ;;
    *) usage ;;
  esac
done

fail() { echo "build-image: $*" >&2; exit 1; }

# The release public keys the image trusts: <keyId>.pub files, each a valid Ed25519 public key
# with a key ID the agent accepts (releases.py KEY_ID).
command -v openssl >/dev/null || fail "needs openssl to check the release keys"
release_keys=("$here"/release-keys/*.pub)
[ -e "${release_keys[0]}" ] || release_keys=()
release_keys+=("${extra_keys[@]}")
declare -A key_seen=() fp_seen=()
for k in "${release_keys[@]}"; do
  id=$(basename "$k" .pub)
  [[ $id =~ ^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$ && $k == *.pub ]] ||
    fail "release key $k: the file name must be <keyId>.pub, keyId matching [A-Za-z0-9][A-Za-z0-9_-]{0,63}"
  [ -z "${key_seen[$id]:-}" ] || fail "release key ID $id is used twice"
  key_seen[$id]=1
  [ "$(openssl pkey -pubin -in "$k" -noout -text 2>/dev/null | head -n1)" = "ED25519 Public-Key:" ] ||
    fail "release key $k is not an Ed25519 public key (PEM, openssl pkey -pubout)"
  fp=$(openssl pkey -pubin -in "$k" -outform DER | sha256sum | cut -d' ' -f1)
  [ -z "${fp_seen[$fp]:-}" ] || fail "release keys $k and ${fp_seen[$fp]} are the same key: the primary and the recovery key must differ"
  fp_seen[$fp]=$k
done
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "imageVersion must be MAJOR.MINOR.PATCH"
[ -f "$bundle" ] || fail "no bundle at $bundle"
case "$api$hint" in *'"'* | *'\'* | *$'\n'*) fail "--api-base-url and --dashboard-hint may not contain quotes, backslashes or newlines" ;; esac
[ -z "$country" ] || [[ $country =~ ^[A-Z]{2}$ ]] || fail "--wifi-country must be two capital letters (ISO 3166 alpha-2)"
case "$flavor" in
  production)
    [ -z "$ssh_key" ] || fail "--ssh-key is for IMAGE_FLAVOR=dev only"
    [ ${#extra_keys[@]} -eq 0 ] || fail "--release-key is for IMAGE_FLAVOR=dev only"
    [ ${#release_keys[@]} -ge 2 ] ||
      fail "a production image needs at least two release keys (primary and recovery) in player/image/release-keys/, found ${#release_keys[@]}"
    [[ $api == https://* ]] || fail "a production image needs an https:// --api-base-url"
    [ -z "$(git -C "$player" status --porcelain -- image systemd ../art)" ] ||
      fail "player/image, player/systemd or art/ has uncommitted changes"
    name=signora-player-$version-arm64
    ;;
  dev)
    [ -f "$ssh_key" ] || fail "IMAGE_FLAVOR=dev needs --ssh-key <public key file>"
    pubkey=$(head -n1 "$ssh_key")
    [[ $pubkey =~ ^(ssh-|ecdsa-|sk-)[^[:space:]]+\ [A-Za-z0-9+/=]+ ]] ||
      fail "the first line of $ssh_key is not an OpenSSH public key"
    case "$pubkey" in *'"'* | *'$'* | *'`'* | *'\'*) fail "the key line may not contain \" \$ \` or \\" ;; esac
    name=signora-player-$version-dev-arm64
    ;;
  *) fail "IMAGE_FLAVOR must be production or dev" ;;
esac
if [ -f "$bundle.sha256" ]; then
  (cd "$(dirname "$bundle")" && sha256sum -c --quiet "$(basename "$bundle").sha256") ||
    fail "$bundle does not match its .sha256"
fi
docker info >/dev/null 2>&1 || fail "Docker is not reachable"

# A clean copy of pinned pi-gen per build.
cache=${XDG_CACHE_HOME:-$HOME/.cache}/signora
mkdir -p "$cache"
[ -d "$cache/pi-gen/.git" ] || git clone -q "$PIGEN_REPO" "$cache/pi-gen"
git -C "$cache/pi-gen" cat-file -e "$PIGEN_COMMIT^{commit}" 2>/dev/null ||
  git -C "$cache/pi-gen" fetch -q origin
work=$(mktemp -d "$cache/image-build.XXXXXX")
container=signora-pigen-$(basename "$work" | tr 'A-Z.' 'a-z-')
cleanup() {
  docker rm -v -f "$container" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
mkdir "$work/pi-gen"
git -C "$cache/pi-gen" archive "$PIGEN_COMMIT" | tar -x -C "$work/pi-gen"
touch "$work/pi-gen/stage2/SKIP_IMAGES"

stage=$work/pi-gen/stage-signora
cp -a "$here/stage-signora" "$stage"
cp "$bundle" "$stage/01-system/files/signora-player.tar.zst"
cp -r "$player/systemd" "$stage/01-system/files/systemd"
mkdir "$stage/01-system/files/release-keys"
for k in "${release_keys[@]}"; do cp "$k" "$stage/01-system/files/release-keys/"; done
cp "$player/../art/Signora-wallpaper.png" "$stage/01-system/files/wallpaper.png"
{
  echo "# Signora player (player-spec.md §2.4). Edit before first boot."
  echo "api_base_url = \"$api\""
  echo "dashboard_hint = \"$hint\""
  if [ -n "$country" ]; then
    echo "wifi_country = \"$country\""
  else
    echo "# wifi_country = \"SE\"   # needed with wifi.nmconnection: uncomment and edit this line"
  fi
  if [ "$flavor" = dev ]; then echo "allow_insecure_http = true"; fi
} >"$stage/01-system/files/signora.toml"

config=$work/config
{
  echo "IMG_NAME=$name"
  echo "IMG_FILENAME=$name"
  echo "ARCHIVE_FILENAME=$name"
  echo "RELEASE=trixie"
  echo "DEPLOY_COMPRESSION=xz"
  echo "STAGE_LIST=\"stage0 stage1 stage2 stage-signora\""
  echo "TARGET_HOSTNAME=signora"
  echo "TIMEZONE_DEFAULT=Etc/UTC"
  echo "ENABLE_CLOUD_INIT=0"
  # The first user never gets a usable password: production deletes it, dev logs in by key.
  echo "FIRST_USER_NAME=signora-dev"
  echo "FIRST_USER_PASS=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')"
  echo "DISABLE_FIRST_BOOT_USER_RENAME=1"
  echo "export SIGNORA_IMAGE_FLAVOR=$flavor"
  if [ "$flavor" = dev ]; then
    echo "ENABLE_SSH=1"
    echo "PUBKEY_ONLY_SSH=1"
    echo "PUBKEY_SSH_FIRST_USER=\"$pubkey\""
    echo "PASSWORDLESS_SUDO=1"
  else
    echo "ENABLE_SSH=0"
  fi
} >"$config"

# A privileged container sees only the device nodes that existed when it started, so the
# loop devices export-image creates would be missing in it ("/dev/loop0 (lost)"): share /dev.
(cd "$work/pi-gen" && CONTAINER_NAME=$container GIT_HASH=$PIGEN_COMMIT \
  PIGEN_DOCKER_OPTS="--volume /dev:/dev ${PIGEN_DOCKER_OPTS:-}" ./build-docker.sh -c "$config")

# The built rootfs must fit the 6 GiB root slot first boot grows it to (player-spec.md §2.2, D29):
# read the partition table from the start of the image, so a too-large root fails the build, not
# first boot.
head -c 1048576 < <(xz -dc "$work/pi-gen/deploy/$name.img.xz") >"$work/mbr.img" || true
root_sectors=$(sfdisk -q --dump "$work/mbr.img" 2>/dev/null | sed -n -E 's/^[^ ]*2 : .*size= *([0-9]+).*/\1/p')
[[ $root_sectors =~ ^[0-9]+$ ]] || fail "cannot read the root partition size of the built image"
[ "$root_sectors" -le 12582912 ] ||
  fail "the root partition is $root_sectors sectors, over the 6 GiB (12582912) first boot grows it to"

mkdir -p "$output"
mv "$work/pi-gen/deploy/$name.img.xz" "$output/"
mv "$work/pi-gen/deploy/$name.info" "$output/" 2>/dev/null || true
(cd "$output" && sha256sum "$name.img.xz" >"$name.img.xz.sha256")
echo "build-image: $output/$name.img.xz"
