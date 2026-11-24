#!/bin/bash -e
# Removed (player-spec.md §2.1, §2.5): cloud-init (prints its stages on tty1), the remote
# access and pairing services nobody uses on a signage player, Bluetooth, mDNS and swap.
DEBIAN_FRONTEND=noninteractive apt-get purge -y --auto-remove \
	cloud-init rpi-cloud-init-mods rpi-connect-lite avahi-daemon bluez bluez-firmware \
	rpi-swap
rm -rf /etc/cloud /var/lib/cloud /boot/firmware/user-data /boot/firmware/meta-data \
	/boot/firmware/network-config
# OS updates arrive by re-imaging in the MVP (player-spec.md §12).
systemctl mask apt-daily.timer apt-daily-upgrade.timer apt-daily.service apt-daily-upgrade.service
