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
#   --output DIR            where the image goes (default player/dist/)
#   IMAGE_FLAVOR=dev        development image: SSH with --ssh-key only, passwordless sudo for
#                           user signora-dev, a getty on tty2, allow_insecure_http = true.
#     --ssh-key FILE        public key for signora-dev (required for dev)
#     --wifi FILE           NetworkManager keyfile baked into the image (dev only; it holds
#     --wifi-country CC     the Wi-Fi password, so never share such an image)
#
# Writes signora-player-<imageVersion>[-dev]-arm64.img.xz, its .sha256 and the package list
# (.info). Needs Docker (privileged containers), git, sha256sum and qemu-user binfmt for
# aarch64 with the F flag on an x86 host. Takes about 40 minutes.
set -euo pipefail

# pi-gen, arm64 branch, pinned (trixie).
PIGEN_REPO=https://github.com/RPi-Distro/pi-gen
PIGEN_COMMIT=c0d2c9f2cffc08bc56850b0a3eb23178f4226e8a

usage() { sed -n '2,20p' "$0" >&2; exit 2; }
[ $# -ge 2 ] || usage
version=$1 bundle=$2
shift 2

flavor=${IMAGE_FLAVOR:-production}
api=https://device.example.com hint=app.example.com
here=$(cd "$(dirname "$0")" && pwd)
player=$(cd "$here/.." && pwd)
output=$player/dist
ssh_key= wifi= wifi_country=
while [ $# -gt 0 ]; do
  case "$1" in
    --api-base-url) api=$2; shift 2 ;;
    --dashboard-hint) hint=$2; shift 2 ;;
    --output) output=$2; shift 2 ;;
    --ssh-key) ssh_key=$2; shift 2 ;;
    --wifi) wifi=$2; shift 2 ;;
    --wifi-country) wifi_country=$2; shift 2 ;;
    *) usage ;;
  esac
done

fail() { echo "build-image: $*" >&2; exit 1; }
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "imageVersion must be MAJOR.MINOR.PATCH"
[ -f "$bundle" ] || fail "no bundle at $bundle"
case "$api$hint" in *'"'* | *'\'* | *$'\n'*) fail "--api-base-url and --dashboard-hint may not contain quotes, backslashes or newlines" ;; esac
case "$flavor" in
  production)
    [ -z "$ssh_key$wifi$wifi_country" ] || fail "--ssh-key and --wifi are for IMAGE_FLAVOR=dev only"
    [ -z "$(git -C "$player" status --porcelain -- image systemd)" ] ||
      fail "player/image or player/systemd has uncommitted changes"
    name=signora-player-$version-arm64
    ;;
  dev)
    [ -f "$ssh_key" ] || fail "IMAGE_FLAVOR=dev needs --ssh-key <public key file>"
    grep -q '^ssh-' "$ssh_key" || fail "$ssh_key is not an OpenSSH public key"
    if [ -n "$wifi" ]; then
      [ -f "$wifi" ] || fail "no Wi-Fi profile at $wifi"
      [[ $wifi_country =~ ^[A-Z]{2}$ ]] || fail "--wifi needs --wifi-country (two capital letters)"
    fi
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
{
  echo "# Signora player (player-spec.md §2.4). Edit before first boot."
  echo "api_base_url = \"$api\""
  echo "dashboard_hint = \"$hint\""
  if [ "$flavor" = dev ]; then echo "allow_insecure_http = true"; fi
} >"$stage/01-system/files/signora.toml"
if [ -n "$wifi" ]; then cp "$wifi" "$stage/02-flavor/files/dev-wifi.nmconnection"; fi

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
    echo "PUBKEY_SSH_FIRST_USER=\"$(head -n1 "$ssh_key")\""
    echo "PASSWORDLESS_SUDO=1"
    if [ -n "$wifi_country" ]; then echo "WPA_COUNTRY=$wifi_country"; fi
  else
    echo "ENABLE_SSH=0"
  fi
} >"$config"

# A privileged container sees only the device nodes that existed when it started, so the
# loop devices export-image creates would be missing in it ("/dev/loop0 (lost)"): share /dev.
(cd "$work/pi-gen" && CONTAINER_NAME=$container GIT_HASH=$PIGEN_COMMIT \
  PIGEN_DOCKER_OPTS="--volume /dev:/dev ${PIGEN_DOCKER_OPTS:-}" ./build-docker.sh -c "$config")

mkdir -p "$output"
mv "$work/pi-gen/deploy/$name.img.xz" "$output/"
mv "$work/pi-gen/deploy/$name.info" "$output/" 2>/dev/null || true
(cd "$output" && sha256sum "$name.img.xz" >"$name.img.xz.sha256")
echo "build-image: $output/$name.img.xz"
