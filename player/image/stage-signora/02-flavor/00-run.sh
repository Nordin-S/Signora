#!/bin/bash -e
# SIGNORA_IMAGE_FLAVOR is set by player/image/build-image.sh.
case "${SIGNORA_IMAGE_FLAVOR}" in
	production)
		install -D -m 0644 files/logind-signora.conf "${ROOTFS_DIR}/etc/systemd/logind.conf.d/signora.conf"
		;;
	dev)
		# Optional Wi-Fi profile for a development Pi; not in a production image.
		if [ -f files/dev-wifi.nmconnection ]; then
			install -D -m 0600 files/dev-wifi.nmconnection \
				"${ROOTFS_DIR}/etc/NetworkManager/system-connections/dev-wifi.nmconnection"
		fi
		;;
	*) echo "SIGNORA_IMAGE_FLAVOR must be production or dev" >&2; exit 1 ;;
esac
