#!/bin/sh
# Root half of player/dev/install-pi.sh, run on the Pi with the unpacked bundle as $1.
# Users, modes and units follow player-spec.md §3–§5.
set -eu
bundle=$1
data=/var/lib/signora

# Users (player-spec.md §3).
getent group signora >/dev/null || groupadd --system signora
id signora >/dev/null 2>&1 ||
  useradd --system --gid signora --home-dir "$data" --no-create-home --shell /usr/sbin/nologin signora
id signora-renderer >/dev/null 2>&1 ||
  useradd --system --gid signora --groups video,render,audio --home-dir /nonexistent \
    --no-create-home --shell /usr/sbin/nologin signora-renderer

# Data layout and modes (player-spec.md §3, §4).
install -d -o signora -g signora -m 0750 "$data"
for d in cache deployments releases; do install -d -o signora -g signora -m 2750 "$data/$d"; done
install -d -o signora-renderer -g signora -m 0750 "$data/screens"

# The release: a venv on the system Python 3.13 with the locked dependencies and the wheels.
install -m 0755 "$bundle/uv" /usr/local/bin/signora-uv
release="$data/releases/dev-$(date -u +%Y%m%dT%H%M%SZ)"
UV_CACHE_DIR=/var/cache/signora-uv
export UV_CACHE_DIR
signora-uv venv -q --python /usr/bin/python3.13 "$release"
signora-uv pip install -q --python "$release/bin/python" --require-hashes -r "$bundle/requirements.txt"
signora-uv pip install -q --python "$release/bin/python" --no-deps "$bundle"/wheels/*.whl
chown -R root:signora "$release"
chmod -R g+rX,o-rwx "$release"
ln -sfn "$release" "$data/releases/current.new"
mv -T "$data/releases/current.new" "$data/releases/current"

# Configuration from the boot partition (player-spec.md §2.4).
install -d -m 0755 /boot/firmware/signora
install -m 0644 "$bundle/signora.toml" /boot/firmware/signora/signora.toml

# Units and the shared runtime directory.
install -m 0644 "$bundle"/systemd/*.service /etc/systemd/system/
install -m 0644 "$bundle/systemd/signora.tmpfiles" /etc/tmpfiles.d/signora.conf
systemd-tmpfiles --create /etc/tmpfiles.d/signora.conf

# The hardware spike's renderer (#13) would fight over the display.
if systemctl list-unit-files spike-renderer.service >/dev/null 2>&1; then
  systemctl disable --now spike-renderer.service 2>/dev/null || true
fi

systemctl daemon-reload
systemctl enable signora-agent.service signora-renderer.service
systemctl restart signora-agent.service signora-renderer.service
echo "installed $release"
