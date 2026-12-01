#!/bin/sh
# The partition table step of first boot (player-spec.md §2.2), sourced by firstboot.sh and
# kept apart so the tests can run it on a sparse image file with sfdisk and no root.
#
# The image has bootfs (1) and rootfs (2). This adds, in ONE sfdisk call (one write of the MBR
# sector, so a power cut leaves either the old table or the new one, never half):
#   3  the reserved root slot: the size of rootfs, type 0xda, never formatted, mounted or filled
#   4  SIGNORA_DATA: the rest of the card (formatted by firstboot.sh)
# MBR allows four primary partitions, so this fits exactly. Type 0xda ("non-filesystem data")
# is the marker a future OS updater and our own code look for; the updater changes the type
# when it first writes a root into the slot.

SLOT_TYPE=da
MIN_DATA_SECTORS=8388608 # 4 GiB of media cache
ALIGN=2048               # 1 MiB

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

# create_partitions <disk> <disk sectors>: converges to the layout above from any state a
# power cut can leave: nothing added yet, or both added. Returns non-zero with a message on
# stderr when the layout cannot be made or is not as expected.
create_partitions() {
	_disk=$1 _total=$2
	_dump=$(sfdisk -q --dump "$_disk") || return 1
	_rstart=$(part_field "$_dump" 2 start) _rsize=$(part_field "$_dump" 2 size)
	[ -n "$_rstart" ] && [ -n "$_rsize" ] || { echo "no root partition 2 on $_disk" >&2; return 1; }
	_sstart=$((($_rstart + $_rsize + ALIGN - 1) / ALIGN * ALIGN))
	_dstart=$((($_sstart + $_rsize + ALIGN - 1) / ALIGN * ALIGN))
	_dsize=$(($_total - $_dstart))

	if [ -z "$(part_field "$_dump" 3 start)" ] && [ -z "$(part_field "$_dump" 4 start)" ]; then
		[ "$_dsize" -ge "$MIN_DATA_SECTORS" ] || {
			echo "the card is too small: $_dsize sectors left for data after the root and its twin (need $MIN_DATA_SECTORS)" >&2
			return 1
		}
		# The old layout (and any earlier flash) had a file system exactly here: wipe its
		# signatures, or a second LABEL=SIGNORA_DATA would make fstab ambiguous.
		dd if=/dev/zero of="$_disk" bs=1M seek=$((_sstart / ALIGN)) count=4 conv=notrunc status=none || return 1
		printf '%s,%s,%s\n%s,,L\n' "$_sstart" "$_rsize" "$SLOT_TYPE" "$_dstart" |
			sfdisk -q --append --no-reread --no-tell-kernel "$_disk" || return 1
		_dump=$(sfdisk -q --dump "$_disk") || return 1
	fi

	if [ "$(part_field "$_dump" 3 start)" != "$_sstart" ] || [ "$(part_field "$_dump" 3 size)" != "$_rsize" ] ||
		[ "$(part_field "$_dump" 3 type)" != "$SLOT_TYPE" ] ||
		[ "$(part_field "$_dump" 4 start)" != "$_dstart" ] || [ -n "$(part_field "$_dump" 5 start)" ]; then
		echo "partitions 3 and 4 of $_disk are not the reserved slot and the data partition: $_dump" >&2
		return 1
	fi
	[ "$(part_field "$_dump" 4 size)" -ge "$MIN_DATA_SECTORS" ] || {
		echo "the data partition is smaller than 4 GiB" >&2
		return 1
	}
}
