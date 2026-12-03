#!/bin/sh
# First boot of a Signora player (player-spec.md §2.2): reserved root slot, data partition, directory skeleton,
# bootstrap release, Wi-Fi import, hostname, read-only root and boot partition, reboot.
#
# Run by signora-firstboot.service until /var/lib/signora/.initialized exists. Every step
# checks what is already done, so a power cut at any point is followed by a full re-run on the
# next boot. The marker is written last, after the overlay is configured; a boot that finds
# the overlay already active (cut between the two) only writes the marker.
set -eu

DATA=/var/lib/signora
BOOT=/boot/firmware
CONF=$BOOT/signora
LABEL=SIGNORA_DATA

log() { echo "signora-firstboot: $*"; }

# Replaces a file in one rename after its contents are on disk.
replace() { # replace <file> <contents>
	printf '%s\n' "$2" >"$1.tmp"
	sync "$1.tmp"
	mv -f "$1.tmp" "$1"
	sync "$(dirname "$1")"
}

cmdline_set() { # cmdline_set <sed expression>: edits cmdline.txt on the boot partition
	sed -E "$1" "$BOOT/cmdline.txt" >"$BOOT/cmdline.txt.tmp"
	sync "$BOOT/cmdline.txt.tmp"
	mv -f "$BOOT/cmdline.txt.tmp" "$BOOT/cmdline.txt"
	sync "$BOOT"
}

if [ "$(findmnt -n -o FSTYPE /)" = overlay ]; then
	log "the overlay root is already active; marking first boot done"
	mountpoint -q "$DATA" || { log "$DATA is not mounted"; exit 1; }
	touch "$DATA/.initialized"
	sync "$DATA"
	exit 0
fi

# 1. The root grown to 6 GiB (partition 2), the reserved root slot (3) and the data partition
#    (4), in one table write (firstboot-partitions.sh); then the root's ext4 grown online and
#    ext4 made on the data partition (§2.2). The slot is never formatted or mounted. The file system counts as made by this flash only
#    when its .formatted holds this root's token: an unfinished attempt is redone, and a data
#    partition left on the card by an earlier flash (flashing writes only the image's
#    partitions) is formatted, never reused.
. /usr/lib/signora/firstboot-partitions.sh
. /usr/lib/signora/firstboot-wifi.sh
root=$(findmnt -n -o SOURCE /)
disk=/dev/$(lsblk -n -d -o PKNAME "$root")
[ "$(cat "/sys/class/block/${root#/dev/}/partition")" = 2 ] || { log "root is not partition 2 ($root)"; exit 1; }
case "$disk" in *[0-9]) prefix=${disk}p ;; *) prefix=$disk ;; esac
part=${prefix}4
sectors=$(blockdev --getsz "$disk")
create_partitions "$disk" "$sectors" || { log "cannot lay out the partitions"; exit 1; }
for n in 3 4; do
	if [ ! -e "/sys/class/block/${prefix#/dev/}$n" ]; then
		partx --add --nr "$n" "$disk"
		udevadm settle
	fi
done
# The kernel learns the root's new size, and its ext4 fills it. Both repeat on every run: a cut
# after the table write leaves a full-size partition with a small file system (resize2fs does
# nothing when it is already full). The overlay root is not active yet, so / is the real root.
if [ "$(cat "/sys/class/block/${root#/dev/}/size")" != "$ROOT_SECTORS" ]; then
	partx --update --nr 2 "$disk"
fi
resize2fs "$root"
token_file=/etc/signora/firstboot-token
if [ ! -s "$token_file" ]; then
	install -d -m 0755 /etc/signora
	replace "$token_file" "$(cat /proc/sys/kernel/random/uuid)"
fi
token=$(cat "$token_file")
mountpoint -q "$DATA" || mount -t ext4 -o noatime,commit=30 "$part" "$DATA" 2>/dev/null || true
if [ "$(cat "$DATA/.formatted" 2>/dev/null)" != "$token" ]; then
	! mountpoint -q "$DATA" || umount "$DATA"
	log "formatting $part"
	mkfs.ext4 -F -q -L "$LABEL" -m 1 "$part"
	mount -t ext4 -o noatime,commit=30 "$part" "$DATA"
	replace "$DATA/.formatted" "$token"
fi
# 2. Directory skeleton (§4) and the bootstrap release (§9).
chown signora:signora "$DATA"
chmod 0750 "$DATA"
for d in cache deployments releases; do
	install -d -o signora -g signora -m 2750 "$DATA/$d"
done
install -d -o signora-renderer -g signora -m 0750 "$DATA/screens"
install -d -o root -g root -m 0755 "$DATA/system"

bootstrap=/usr/lib/signora/bootstrap-release
version=$(cat "$bootstrap/VERSION")
releases=$DATA/releases
if [ ! -d "$releases/$version" ]; then
	log "installing release $version"
	rm -rf "$releases/.$version.tmp"
	cp -a "$bootstrap" "$releases/.$version.tmp"
	sync -f "$releases/.$version.tmp"
	mv "$releases/.$version.tmp" "$releases/$version"
	sync "$releases"
fi
if [ ! -L "$releases/current" ]; then
	ln -sfn "$version" "$releases/.current.tmp"
	mv -T "$releases/.current.tmp" "$releases/current"
	sync "$releases"
fi

# Bind-mount sources (§2.3), seeded once from what the image has at those paths.
seed() { # seed <name> <system path>
	if [ ! -d "$DATA/system/$1" ]; then
		rm -rf "$DATA/system/.$1.tmp"
		cp -a "$2" "$DATA/system/.$1.tmp"
		sync -f "$DATA/system/.$1.tmp"
		mv "$DATA/system/.$1.tmp" "$DATA/system/$1"
		sync "$DATA/system"
	fi
}
seed journal /var/log/journal
seed timesync /var/lib/systemd/timesync
seed nm-connections /etc/NetworkManager/system-connections
seed nm-state /var/lib/NetworkManager

# The data partition and the bind mounts (§2.3) in fstab only now that every bind source
# exists, so no later boot meets a bind mount without its source.
if ! grep -q "^LABEL=$LABEL " /etc/fstab; then
	cp /etc/fstab /etc/fstab.tmp
	cat >>/etc/fstab.tmp <<FSTAB
# Signora (player-spec.md §2.2, §2.3)
LABEL=$LABEL $DATA ext4 defaults,noatime,commit=30 0 2
$DATA/system/journal /var/log/journal none bind,x-systemd.requires-mounts-for=$DATA 0 0
$DATA/system/timesync /var/lib/systemd/timesync none bind,x-systemd.requires-mounts-for=$DATA 0 0
$DATA/system/nm-connections /etc/NetworkManager/system-connections none bind,x-systemd.requires-mounts-for=$DATA 0 0
$DATA/system/nm-state /var/lib/NetworkManager none bind,x-systemd.requires-mounts-for=$DATA 0 0
FSTAB
	sync /etc/fstab.tmp
	mv -f /etc/fstab.tmp /etc/fstab
	sync /etc
	systemctl daemon-reload
fi

# 3. Wi-Fi from the boot partition (§2.4). The profile goes to the data partition; Wi-Fi is
#    enabled only with a regulatory country, which step 5 puts in cmdline.txt.
country=$(sed -n -E "s/^[[:blank:]]*wifi_country[[:blank:]]*=[[:blank:]]*[\"']([A-Za-z]{2})[\"'][[:blank:]]*(#.*)?\$/\\1/p" \
	"$CONF/signora.toml" 2>/dev/null | tail -n 1 | tr 'a-z' 'A-Z')
if [ -f "$CONF/wifi.nmconnection" ]; then
	log "importing wifi.nmconnection"
	profile=$DATA/system/nm-connections/signora-wifi.nmconnection
	install -o root -g root -m 0600 "$CONF/wifi.nmconnection" "$profile.tmp"
	harden_wifi_keyfile "$profile.tmp"
	sync "$profile.tmp"
	mv -f "$profile.tmp" "$profile"
	sync "$DATA/system/nm-connections"
	rm -f "$CONF/wifi.nmconnection"
	sync "$CONF"
	[ -n "$country" ] || log "wifi_country is not set in signora.toml: Wi-Fi stays off"
fi
if [ -n "$country" ]; then
	log "Wi-Fi country $country"
	# Unblocked from now on: systemd-rfkill restores this state at every boot (raspberrypi-sys-mods
	# blocks WLAN by default), and NetworkManager keeps its own radio switch.
	rfkill unblock wifi || true
	for state in /var/lib/systemd/rfkill/*:wlan; do
		[ -e "$state" ] && replace "$state" 0
	done
	nmstate=$DATA/system/nm-state/NetworkManager.state
	if [ -f "$nmstate" ] && grep -q '^WirelessEnabled=false' "$nmstate"; then
		replace "$nmstate" "$(sed 's/^WirelessEnabled=false/WirelessEnabled=true/' "$nmstate")"
	fi
fi

# 4. Hostname signora-<last 6 hex digits of the CPU serial>.
serial=$(tr -d '\0' </sys/firmware/devicetree/base/serial-number)
name=signora-$(printf '%s' "$serial" | tr 'A-F' 'a-f' | tail -c 6)
if [ "$(cat /etc/hostname)" != "$name" ]; then
	log "hostname $name"
	replace /etc/hosts "$(sed -E "s/^127\.0\.1\.1[[:blank:]].*/127.0.1.1	$name/" /etc/hosts)"
	replace /etc/hostname "$name"
	hostname "$name"
fi

# 5. Read-only root (overlayroot, RAM upper layer) and boot partition, from the next boot on.
#    recurse=0 leaves the data partition and the bind mounts as they are. Everything else is
#    on disk first: a boot that finds the overlay active only writes the marker. cmdline.txt
#    is rewritten once (the country and the overlay together): a rename on FAT is not atomic.
if ! grep -Eq "^[^#].*[[:blank:]]$BOOT[[:blank:]]+vfat[[:blank:]]+([^[:blank:]]*,)?ro[,[:blank:]]" /etc/fstab; then
	replace /etc/fstab "$(sed -E "s#^([^\#][^[:blank:]]*[[:blank:]]+$BOOT[[:blank:]]+vfat[[:blank:]]+)defaults#\1defaults,ro#" /etc/fstab)"
fi
# The machine id systemd made on this first boot must be on disk before the root turns read-only,
# or every boot gets a new one (and the persistent journal a new directory).
if mountpoint -q /etc/machine-id; then systemd-machine-id-setup --commit; fi
# Development images (the only ones with sshd): host keys now, or each boot makes new ones in RAM.
if [ -x /usr/sbin/sshd ]; then ssh-keygen -A; fi
sync

if ! grep -q 'overlayroot=' "$BOOT/cmdline.txt"; then
	log "enabling the overlay root"
	regdom=
	[ -z "$country" ] || regdom=" cfg80211.ieee80211_regdom=$country"
	cmdline_set "s/ ?cfg80211\.ieee80211_regdom=[^ ]*//g; 1s/^/overlayroot=tmpfs:recurse=0 /; 1s/\$/$regdom/"
fi

touch "$DATA/.initialized"
sync "$DATA"
log "done; rebooting"
