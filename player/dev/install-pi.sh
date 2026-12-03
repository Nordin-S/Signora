#!/usr/bin/env bash
# Installs the player from this checkout on a development Raspberry Pi (issue #49).
# Runs on the workstation. The Pi needs Raspberry Pi OS Lite 13 (trixie, 64-bit; it ships
# Python 3.13), SSH with sudo, internet access for the third-party wheels and apt (mpv), and
# ideally the player-spec.md §2.5 boot settings. The production image is M5 (player-spec.md §2).
#
#   player/dev/install-pi.sh <ssh-target> <api-base-url> <dashboard-hint> [ssh options...]
#   player/dev/install-pi.sh spike@192.168.50.142 http://192.168.50.243:5081 \
#       prime.example.ts.net -i ~/.ssh/signora_pi -o IdentitiesOnly=yes
#
# Rerunning installs a new release next to the old ones and restarts both services; the
# device keeps its key and state (/var/lib/signora is left alone).
set -euo pipefail

if [ $# -lt 3 ]; then
  sed -n '2,11p' "$0" >&2
  exit 2
fi
target=$1 api=$2 hint=$3
shift 3
ssh_opts=("$@")
case "$api$hint" in
  *'"'* | *'\'*)
    echo "install-pi: the API URL and dashboard hint may not contain quotes or backslashes" >&2
    exit 2
    ;;
esac

player=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/bundle"

# Wheels for the three workspace packages, and the locked third-party requirements with hashes.
(cd "$player" && uv build --all-packages --wheel -o "$work/bundle/wheels" -q)
(cd "$player" && uv export --frozen --no-dev --all-packages --no-emit-workspace \
  -q -o "$work/bundle/requirements.txt")

# The uv the workstation uses, for aarch64, checked against its published SHA-256.
uv_version=$(uv --version | awk '{print $2}')
uv_tar=uv-aarch64-unknown-linux-gnu.tar.gz
uv_url=https://github.com/astral-sh/uv/releases/download/$uv_version/$uv_tar
curl -fsSL -o "$work/$uv_tar" "$uv_url"
curl -fsSL -o "$work/$uv_tar.sha256" "$uv_url.sha256"
(cd "$work" && sha256sum -c --quiet "$uv_tar.sha256")
tar -xzf "$work/$uv_tar" -C "$work" --strip-components=1 uv-aarch64-unknown-linux-gnu/uv
mv "$work/uv" "$work/bundle/uv"

cp -r "$player/systemd" "$work/bundle/systemd"
cp "$player/dev/setup-pi.sh" "$work/bundle/setup-pi.sh"
cat >"$work/bundle/signora.toml" <<EOF
# Development Pi (player/dev/install-pi.sh). Plain http is for the LAN dev API only.
api_base_url = "$api"
dashboard_hint = "$hint"
allow_insecure_http = true
EOF

# One session: a private temporary directory, the bundle into it, then the root half.
tar -C "$work/bundle" -czf - . | ssh "${ssh_opts[@]}" "$target" \
  'set -e; d=$(mktemp -d); trap "rm -rf \"\$d\"" EXIT; tar -xzf - -C "$d"; sudo sh "$d/setup-pi.sh" "$d"'
