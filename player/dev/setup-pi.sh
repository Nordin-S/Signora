#!/bin/sh
# Root half of player/dev/install-pi.sh, run on the Pi with the unpacked bundle as $1.
# Users, modes and units follow player-spec.md §3–§5. The §2.5 boot settings (cmdline
# `video=HDMI-A-1:1920x1080@60D`, no console cursor, hardware watchdog) are a prerequisite
# that the image (M5) will apply; this script only warns when they are missing.
set -eu
bundle=$1
data=/var/lib/signora

# Prerequisites: Raspberry Pi OS Lite 13 (trixie) ships Python 3.13; mpv and the screen font
# come from the distribution.
if [ ! -x /usr/bin/python3.13 ]; then
  echo "setup-pi: /usr/bin/python3.13 is missing; the player needs Raspberry Pi OS 13 (trixie)" >&2
  exit 1
fi
if ! command -v mpv >/dev/null 2>&1 || [ ! -d /usr/share/fonts/truetype/dejavu ]; then
  DEBIAN_FRONTEND=noninteractive apt-get install -y -q mpv fonts-dejavu-core
fi
grep -q 'video=HDMI-A-1:' /proc/cmdline ||
  echo "setup-pi: warning: player-spec.md §2.5 boot settings are not applied (no video= in cmdline)" >&2

# Users (player-spec.md §3).
getent group signora >/dev/null || groupadd --system signora
id signora >/dev/null 2>&1 ||
  useradd --system --gid signora --home-dir "$data" --no-create-home --shell /usr/sbin/nologin signora
usermod -a -G video signora  # vcgencmd needs /dev/vcio (#63)
usermod -a -G systemd-journal signora  # upload_logs reads the journal (#220)
id signora-renderer >/dev/null 2>&1 ||
  useradd --system --gid signora --groups video,render,audio --home-dir /nonexistent \
    --no-create-home --shell /usr/sbin/nologin signora-renderer

# Data layout and modes (player-spec.md §3, §4).
install -d -o signora -g signora -m 0750 "$data"
for d in cache deployments releases; do install -d -o signora -g signora -m 2750 "$data/$d"; done
install -d -o signora-renderer -g signora -m 0750 "$data/screens"

# The release: a venv on the system Python 3.13 with the locked dependencies and the wheels,
# compiled ahead, because the services cannot write __pycache__ into it.
install -m 0755 "$bundle/uv" /usr/local/bin/signora-uv
name="dev-$(date -u +%Y%m%dT%H%M%SZ)"
release="$data/releases/$name"
UV_CACHE_DIR=/var/cache/signora-uv
export UV_CACHE_DIR
signora-uv venv -q --python /usr/bin/python3.13 "$release"
signora-uv pip install -q --compile-bytecode --python "$release/bin/python" \
  --require-hashes -r "$bundle/requirements.txt"
signora-uv pip install -q --compile-bytecode --python "$release/bin/python" \
  --no-deps "$bundle"/wheels/*.whl
chown -R root:signora "$release"
chmod -R g+rX,o-rwx "$release"

# Relative `current` and `previous` links (player-spec.md §4); older releases are removed.
cd "$data/releases"
if [ -L current ]; then
  ln -sfn "$(basename "$(readlink current)")" previous.new
  mv -T previous.new previous
fi
ln -sfn "$name" current.new
mv -T current.new current
keep_current=$(basename "$(readlink current)")
keep_previous=$([ -L previous ] && basename "$(readlink previous)" || true)
for r in dev-*; do
  [ "$r" = "$keep_current" ] || [ "$r" = "$keep_previous" ] || rm -rf -- "$r"
done
cd /

# Configuration from the boot partition (player-spec.md §2.4).
install -d -m 0755 /boot/firmware/signora
install -m 0644 "$bundle/signora.toml" /boot/firmware/signora/signora.toml

# Units and the shared runtime directory. tty1 belongs to the renderer (player-spec.md §2.5).
install -m 0644 "$bundle"/systemd/*.service /etc/systemd/system/
install -m 0644 "$bundle/systemd/signora.tmpfiles" /etc/tmpfiles.d/signora.conf
systemd-tmpfiles --create /etc/tmpfiles.d/signora.conf
systemctl mask --now getty@tty1.service >/dev/null 2>&1

# The hardware spike's renderer (#13) would fight over the display.
if systemctl list-unit-files spike-renderer.service >/dev/null 2>&1; then
  systemctl disable --now spike-renderer.service 2>/dev/null || true
fi

systemctl daemon-reload
systemctl enable signora-agent.service signora-renderer.service
systemctl restart signora-agent.service signora-renderer.service
echo "installed $release"
