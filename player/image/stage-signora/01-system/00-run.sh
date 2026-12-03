#!/bin/bash -e
# Files for the player (player-spec.md §2.4, §2.5, §3, §5). The build script puts the
# release bundle, the units from player/systemd/, signora.toml and the wallpaper into files/
# first.
install -d -m 0755 "${ROOTFS_DIR}/usr/lib/signora/bootstrap-release" "${ROOTFS_DIR}/etc/signora"
# Release public keys (D28, player-spec.md §9): the agent accepts a signature by any key here.
# The build script validated them and put them in files/release-keys/ (none on a dev image).
install -d -m 0755 "${ROOTFS_DIR}/etc/signora/release-keys"
for key in files/release-keys/*.pub; do
	[ -e "$key" ] || continue
	install -m 0644 "$key" "${ROOTFS_DIR}/etc/signora/release-keys/"
done
install -m 0644 files/signora-player.tar.zst "${ROOTFS_DIR}/tmp/signora-player.tar.zst"
install -m 0755 files/update-guard.sh files/firstboot.sh "${ROOTFS_DIR}/usr/lib/signora/"
install -m 0644 files/firstboot-partitions.sh files/firstboot-wifi.sh "${ROOTFS_DIR}/usr/lib/signora/"
install -m 0755 files/wifi-retry.sh "${ROOTFS_DIR}/usr/lib/signora/"
install -m 0644 files/signora-wifi-retry.service files/signora-wifi-retry.timer "${ROOTFS_DIR}/etc/systemd/system/"

install -m 0644 files/systemd/signora-agent.service files/systemd/signora-renderer.service \
	files/signora-update-guard.service files/signora-firstboot.service "${ROOTFS_DIR}/etc/systemd/system/"
install -m 0644 files/systemd/signora.tmpfiles "${ROOTFS_DIR}/etc/tmpfiles.d/signora.conf"
install -D -m 0644 files/watchdog.conf "${ROOTFS_DIR}/etc/systemd/system.conf.d/watchdog.conf"
install -D -m 0644 files/keyboard-reboot.conf "${ROOTFS_DIR}/etc/systemd/system.conf.d/keyboard-reboot.conf"
install -D -m 0644 files/sysctl-signora.conf "${ROOTFS_DIR}/etc/sysctl.d/90-signora.conf"
install -D -m 0644 files/50-signora.rules "${ROOTFS_DIR}/etc/polkit-1/rules.d/50-signora.rules"
install -D -m 0644 files/journald-signora.conf "${ROOTFS_DIR}/etc/systemd/journald.conf.d/signora.conf"
install -D -m 0644 files/plymouth-quit-signora.conf \
	"${ROOTFS_DIR}/etc/systemd/system/plymouth-quit.service.d/signora.conf"
install -d -m 0755 "${ROOTFS_DIR}/usr/share/plymouth/themes/signora"
install -m 0644 files/plymouth/signora.plymouth files/plymouth/signora.script files/wallpaper.png \
	"${ROOTFS_DIR}/usr/share/plymouth/themes/signora/"
install -D -m 0644 files/signora.toml "${ROOTFS_DIR}/boot/firmware/signora/signora.toml"

# Boot settings (player-spec.md §2.5). The console moves to tty3, which is never shown, and
# off the serial port (PHYS-3); Plymouth shows the splash. ROOTDEV is filled in later by
# export-image. No `resize`: first boot puts the data partition after the root (§2.2).
cmdline="${ROOTFS_DIR}/boot/firmware/cmdline.txt"
sed -i -E 's/console=serial0,[^ ]* ?//; s/console=tty1/console=tty3/; s/ resize( |$)/\1/' "$cmdline"
sed -i -E '1s/$/ quiet splash plymouth.ignore-serial-consoles loglevel=3 logo.nologo vt.global_cursor_default=0 consoleblank=0 video=HDMI-A-1:1920x1080@60D/' "$cmdline"
if ! grep -q 'console=tty3' "$cmdline" || grep -Eq 'console=(serial|ttyAMA|ttyS|tty1( |$))' "$cmdline"; then
	echo "cmdline.txt still has a visible or serial console: $(cat "$cmdline")" >&2
	exit 1
fi
if grep -Eq '(^| )resize( |$)' "$cmdline"; then
	echo "cmdline.txt still grows the root partition: $(cat "$cmdline")" >&2
	exit 1
fi

config="${ROOTFS_DIR}/boot/firmware/config.txt"
sed -i -E 's/^max_framebuffers=.*/max_framebuffers=1/' "$config"
if ! grep -q '^dtoverlay=vc4-kms-v3d' "$config"; then
	echo "config.txt has no dtoverlay=vc4-kms-v3d" >&2
	exit 1
fi
cat >>"$config" <<'CFG'

# Signora (player-spec.md §2.5)
[all]
disable_splash=1
hdmi_enable_4kp60=0
dtoverlay=disable-bt
CFG
