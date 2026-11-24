#!/bin/bash -e
# Users, the bootstrap release, first boot and the boot splash (player-spec.md §2, §3, §9).
getent group signora >/dev/null || groupadd --system signora
# The agent reads throttling with vcgencmd, which needs /dev/vcio (root:video).
id signora >/dev/null 2>&1 || useradd --system --gid signora --groups video \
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

# Boot splash (§2.5): the wallpaper theme, in the initramfs so it shows from early boot.
plymouth-set-default-theme signora
update-initramfs -u -k all
for initrd in /boot/initrd.img-*; do
	lsinitramfs "$initrd" | grep -q 'plymouth/themes/signora/wallpaper.png' ||
		{ echo "$initrd has no Signora splash" >&2; exit 1; }
	lsinitramfs "$initrd" | grep -q 'scripts/init-bottom/overlayroot' ||
		{ echo "$initrd has no overlayroot" >&2; exit 1; }
done

# tty1 belongs to the renderer (player-spec.md §2.5).
systemctl mask getty@tty1.service
systemctl enable signora-firstboot.service signora-agent.service signora-renderer.service \
	signora-update-guard.service
