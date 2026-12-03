#!/bin/bash -e
# Users, the bootstrap release, first boot and the boot splash (player-spec.md §2, §3, §9).
getent group signora >/dev/null || groupadd --system signora
# The agent reads throttling with vcgencmd, which needs /dev/vcio (root:video), and the journal
# (the upload_logs command; kernel and other units' entries need systemd-journal).
id signora >/dev/null 2>&1 || useradd --system --gid signora --groups video,systemd-journal \
	--home-dir /var/lib/signora --no-create-home --shell /usr/sbin/nologin signora
id signora-renderer >/dev/null 2>&1 || useradd --system --gid signora --groups video,render,audio \
	--home-dir /nonexistent --no-create-home --shell /usr/sbin/nologin signora-renderer

# The data partition's mount point; first boot creates the partition and its contents (§2.2).
install -d -m 0755 /var/lib/signora /var/log/journal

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

# The root keeps its built size (§2.2), so pi-gen's first-boot grow is not wanted.
systemctl disable rpi-resize.service 2>/dev/null || true

# Boot splash (§2.5): the wallpaper theme. pi-gen builds every initramfs once at export
# (update-initramfs is off until then), with the theme and overlayroot in it.
plymouth-set-default-theme signora

# tty1 belongs to the renderer (player-spec.md §2.5).
systemctl mask getty@tty1.service
# A keyboard cannot reboot the player (security.md PHYS-3, #166).
systemctl mask ctrl-alt-del.target
systemctl enable signora-firstboot.service signora-agent.service signora-renderer.service \
	signora-update-guard.service signora-wifi-retry.timer
