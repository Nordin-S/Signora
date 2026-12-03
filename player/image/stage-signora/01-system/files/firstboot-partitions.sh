#!/bin/sh
# The partition table step of first boot (player-spec.md §2.2, D29), sourced by firstboot.sh and
# kept apart so the tests can run it on a sparse image file with sfdisk and no root.
#
# The image has bootfs (1) and a rootfs (2) of about 3 GiB. This makes the layout
#   2  rootfs, grown to 6 GiB (firstboot.sh then grows its ext4 online)
#   3  the reserved root slot: 6 GiB, type 0xda, never formatted, mounted or filled
#   4  SIGNORA_DATA: the rest of the card (formatted by firstboot.sh)
# in ONE sfdisk call (one write of the MBR sector, so a power cut leaves either the old table
# or the new one, never half). MBR allows four primary partitions, so this fits exactly. Type
# 0xda ("non-filesystem data") is the marker a future OS updater and our own code look for; the
# updater changes the type when it first writes a root into the slot.

SLOT_TYPE=da
ROOT_SECTORS=12582912     # 6 GiB for each root: today's rootfs is about 3 GiB, so about 2x headroom
MIN_DATA_SECTORS=16777216 # 8 GiB of media cache (a 32 GB card leaves about 17 GiB)
ALIGN=2048                # 1 MiB

# part_field <dump> <number> <start|size|type>: a field of one partition of an `sfdisk -d` dump
# ("<dev> : start=  532480, size=  6291456, type=83"). Empty when the partition is not there.
part_field() {
	printf '%s\n' "$1" | awk -v n="$2" -v f="$3" '
		$1 ~ ("[^0-9]" n "$") && $2 == ":" {
			line = $0
			if (match(line, f "= *[0-9a-fA-F]+")) {
				v = substr(line, RSTART, RLENGTH); sub(/^[a-z]+= */, "", v); print v; exit
			}
		}'
}

# wipe_slot <disk> <start sector>: zeroes the first 4 MiB of the slot and syncs, so the wipe is on
# disk before (and not lost behind) the table write.
wipe_slot() {
	dd if=/dev/zero of="$1" bs=1M seek=$(($2 / ALIGN)) count=4 conv=notrunc,fsync status=none
}

# create_partitions <disk> <disk sectors>: converges to the layout above from any state a
# power cut can leave: nothing written yet, or the table written. Returns non-zero with a
# message on stderr when the layout cannot be made or is not as expected. (The kernel's view of
# partition 2 and the file system inside it are firstboot.sh's job, and also re-checked there.)
create_partitions() {
	_disk=$1 _total=$2
	case "$_total" in '' | *[!0-9]*) echo "no card size for $_disk" >&2; return 1 ;; esac
	_dump=$(sfdisk -q --dump "$_disk") || return 1
	_rstart=$(part_field "$_dump" 2 start) _rsize=$(part_field "$_dump" 2 size)
	[ -n "$_rstart" ] && [ -n "$_rsize" ] || { echo "no root partition 2 on $_disk" >&2; return 1; }
	[ "$_rsize" -le "$ROOT_SECTORS" ] || { echo "the root partition is larger than 6 GiB ($_rsize sectors)" >&2; return 1; }
	_sstart=$((_rstart + ROOT_SECTORS))
	_dstart=$((_sstart + ROOT_SECTORS))
	_dsize=$((_total - _dstart))
	[ $((_sstart % ALIGN)) -eq 0 ] || { echo "the root partition does not start on a 1 MiB boundary" >&2; return 1; }

	if [ -z "$(part_field "$_dump" 3 start)" ] && [ -z "$(part_field "$_dump" 4 start)" ]; then
		[ "$_dsize" -ge "$MIN_DATA_SECTORS" ] || {
			echo "the card is too small: $_dsize sectors left for data after two 6 GiB roots (need $MIN_DATA_SECTORS)" >&2
			return 1
		}
		# The old layout (and any earlier flash) had a file system exactly here: wipe its
		# signatures, or a second LABEL=SIGNORA_DATA would make fstab ambiguous.
		wipe_slot "$_disk" "$_sstart" || return 1
		# The whole table in one write: the dump with partition 2 grown, plus 3 and 4. The
		# dump's label-id stays, so root=PARTUUID=<id>-02 in cmdline.txt keeps working.
		_node=$(printf '%s\n' "$_dump" | awk '$1 ~ /[^0-9]2$/ { print $1; exit }')
		{
			printf '%s\n' "$_dump" | sed -E "/[^0-9]2 : /s/size= *[0-9]+/size=$ROOT_SECTORS/"
			printf '%s : start=%s, size=%s, type=%s\n' "${_node%2}3" "$_sstart" "$ROOT_SECTORS" "$SLOT_TYPE"
			printf '%s : start=%s, size=%s, type=83\n' "${_node%2}4" "$_dstart" "$_dsize"
		} | sfdisk -q --no-reread --no-tell-kernel "$_disk" || return 1
		_dump=$(sfdisk -q --dump "$_disk") || return 1
	fi

	# On every run, not only the first: the table write can reach the disk without the wipe.
	# Safe while the slot has type 0xda, because nothing writes it then.
	if [ "$(part_field "$_dump" 3 type)" = "$SLOT_TYPE" ] && [ "$(part_field "$_dump" 3 start)" = "$_sstart" ]; then
		wipe_slot "$_disk" "$_sstart" || return 1
	fi

	if [ "$(part_field "$_dump" 2 size)" != "$ROOT_SECTORS" ] ||
		[ "$(part_field "$_dump" 3 start)" != "$_sstart" ] || [ "$(part_field "$_dump" 3 size)" != "$ROOT_SECTORS" ] ||
		[ "$(part_field "$_dump" 3 type)" != "$SLOT_TYPE" ] ||
		[ "$(part_field "$_dump" 4 start)" != "$_dstart" ] || [ -n "$(part_field "$_dump" 5 start)" ]; then
		echo "the partitions of $_disk are not rootfs of 6 GiB, the reserved slot and the data partition: $_dump" >&2
		return 1
	fi
	[ "$(part_field "$_dump" 4 size)" -ge "$MIN_DATA_SECTORS" ] || {
		echo "the data partition is smaller than 8 GiB" >&2
		return 1
	}
}
