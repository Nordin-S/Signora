#!/bin/bash -e
# Files for the player (player-spec.md §2.4, §2.5, §3, §5). The build script puts the
# release bundle, the units from player/systemd/ and signora.toml into files/ first.
install -d -m 0755 "${ROOTFS_DIR}/usr/lib/signora/bootstrap-release" "${ROOTFS_DIR}/etc/signora"
install -m 0644 files/signora-player.tar.zst "${ROOTFS_DIR}/tmp/signora-player.tar.zst"
install -m 0755 files/update-guard.sh "${ROOTFS_DIR}/usr/lib/signora/update-guard.sh"

install -m 0644 files/systemd/signora-agent.service files/systemd/signora-renderer.service \
	files/signora-update-guard.service "${ROOTFS_DIR}/etc/systemd/system/"
install -m 0644 files/systemd/signora.tmpfiles "${ROOTFS_DIR}/etc/tmpfiles.d/signora.conf"
install -D -m 0644 files/watchdog.conf "${ROOTFS_DIR}/etc/systemd/system.conf.d/watchdog.conf"
install -D -m 0644 files/50-signora.rules "${ROOTFS_DIR}/etc/polkit-1/rules.d/50-signora.rules"
install -D -m 0644 files/signora.toml "${ROOTFS_DIR}/boot/firmware/signora/signora.toml"

# Boot settings (player-spec.md §2.5). The console moves to tty3, which is never shown, and
# off the serial port (PHYS-3). ROOTDEV is filled in later by export-image.
cmdline="${ROOTFS_DIR}/boot/firmware/cmdline.txt"
sed -i -E 's/console=serial0,[^ ]* ?//; s/console=tty1/console=tty3/' "$cmdline"
sed -i -E '1s/$/ quiet loglevel=3 logo.nologo vt.global_cursor_default=0 consoleblank=0 video=HDMI-A-1:1920x1080@60D/' "$cmdline"
if ! grep -q 'console=tty3' "$cmdline" || grep -Eq 'console=(serial|ttyAMA|ttyS|tty1( |$))' "$cmdline"; then
	echo "cmdline.txt still has a visible or serial console: $(cat "$cmdline")" >&2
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
