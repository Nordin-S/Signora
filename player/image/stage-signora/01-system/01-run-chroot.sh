#!/bin/bash -e
# Users and the data directory (player-spec.md §3, §4).
getent group signora >/dev/null || groupadd --system signora
# The agent reads throttling with vcgencmd, which needs /dev/vcio (root:video).
id signora >/dev/null 2>&1 || useradd --system --gid signora --groups video \
	--home-dir /var/lib/signora --no-create-home --shell /usr/sbin/nologin signora
id signora-renderer >/dev/null 2>&1 || useradd --system --gid signora --groups video,render,audio \
	--home-dir /nonexistent --no-create-home --shell /usr/sbin/nologin signora-renderer

data=/var/lib/signora
install -d -o signora -g signora -m 0750 "$data"
for d in cache deployments releases; do install -d -o signora -g signora -m 2750 "$data/$d"; done
install -d -o signora-renderer -g signora -m 0750 "$data/screens"

# The bootstrap release (player-spec.md §9), read-only: root-owned, group-readable.
boot=/usr/lib/signora/bootstrap-release
tar --zstd -xf /tmp/signora-player.tar.zst -C "$boot" --no-same-owner
rm /tmp/signora-player.tar.zst
chown -R root:signora "$boot"
chmod -R u=rwX,g=rX,o= "$boot"
version=$(cat "$boot/VERSION")
case "$version" in
	*/* | "" | .*) echo "bad bundle VERSION: $version" >&2; exit 1 ;;
esac

# Until the first-boot service and the data partition (#148), the release is installed on the
# root filesystem at build time.
cp -a "$boot" "$data/releases/$version"
ln -sfn "$version" "$data/releases/current"

# tty1 belongs to the renderer (player-spec.md §2.5).
systemctl mask getty@tty1.service
systemctl enable signora-agent.service signora-renderer.service signora-update-guard.service
