#!/bin/sh
# player-spec.md §5, sync-protocol.md §12 steps 7-8: confirms or rolls back a pending player update.
#
# Runs as root from signora-update-guard.service, started by the agent after it switched
# `releases/current`, and at boot (a power cut during the trial). It does nothing unless
# releases/state.json has `pending`. Otherwise it waits up to SIGNORA_GUARD_TIMEOUT seconds (180)
# for releases/confirmed-<pending>, which the new agent writes once it is healthy.
#
# Ownership: the agent never writes state.json while `pending` is set, so the guard is its only
# writer then. Every write is tmp + fsync + rename + fsync of the directory, so each step is
# either done or not, and every step can be run again: a rerun after a power cut at any point
# ends on a working release (tests/test_update_guard.py cuts the script before every command).
#
# Settings for tests: SIGNORA_RELEASES (the releases directory), SIGNORA_GUARD_TIMEOUT.
set -eu
umask 022

releases=${SIGNORA_RELEASES:-/var/lib/signora/releases}
timeout=${SIGNORA_GUARD_TIMEOUT:-180}
state=$releases/state.json

switched=0
# Where systemd-timesyncd says the clock is set (a read-only root boots with the image's date).
synced_file=${SIGNORA_GUARD_SYNCED_FILE:-/run/systemd/timesync/synchronized}

log() { echo "update-guard: $*"; }

# A release directory name is MAJOR.MINOR.PATCH, as the agent writes and checks it (the bootstrap
# release is named after its VERSION file, too). Nothing else is ever used in a path.
safe_name() {
	case $1 in
	'' | *[!0-9.]*) return 1 ;;
	esac
	echo "$1" | grep -Eq '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$'
}

# Replaces state.json with the output of `jq <args>` run on it.
write_state() {
	jq "$@" "$state" >"$releases/.state.json.guard.tmp"
	sync "$releases/.state.json.guard.tmp"
	mv -f "$releases/.state.json.guard.tmp" "$state"
	sync "$releases"
}

# Points the `current` link at release $1 (a relative target), unless it does already.
switch_current() {
	if [ "$(readlink "$releases/current" 2>/dev/null || true)" = "$1" ]; then
		return 0
	fi
	rm -f "$releases/.current.guard.tmp"
	ln -s "$1" "$releases/.current.guard.tmp"
	mv -T "$releases/.current.guard.tmp" "$releases/current"
	sync "$releases"
	switched=1
}

[ -f "$state" ] || { log "no state.json: no trial"; exit 0; }
if ! jq -e 'type == "object"' "$state" >/dev/null 2>&1; then
	log "state.json is not readable: no trial"
	exit 0
fi
pending=$(jq -r '.pending | strings' "$state")
if [ -z "$pending" ]; then
	log "no release pending"
	exit 0
fi
if ! safe_name "$pending"; then
	log "pending names no release; clearing it"
	write_state '.pending = null | .pendingSince = null'
	exit 0
fi
previous=$(jq -r '.previous | strings' "$state")
running=$(readlink "$releases/current" 2>/dev/null || true)

# `current` does not name the pending release: the agent was killed after writing state.json
# (before it switched the link), or a rollback was cut after its link switch. Nothing is on
# trial, so there is nothing to wait for.
waited=0
if [ "$running" != "$pending" ] && [ ! -e "$releases/confirmed-$pending" ]; then
	log "current is '$running', not $pending: the switch never happened"
	waited=$timeout
else
	log "release $pending is pending; waiting up to ${timeout}s for its confirmation"
fi
while [ ! -e "$releases/confirmed-$pending" ] && [ "$waited" -lt "$timeout" ]; do
	sleep 1
	waited=$((waited + 1))
done

if [ -e "$releases/confirmed-$pending" ]; then
	write_state '.pending = null | .pendingSince = null'
	log "release $pending confirmed"
	exit 0
fi

# Timeout: roll back to `previous` as state.json names it (never the other way round).
log "release $pending was not confirmed in ${timeout}s; rolling back"
stuck=0
if safe_name "$previous" && [ -x "$releases/$previous/bin/signora-agent" ]; then
	switch_current "$previous"
else
	stuck=1
	log "ERROR: no release to go back to (previous='$previous'); leaving the links as they are"
fi
now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
# An entry stamped before the clock was set carries `clockSynced: false`: the agent restamps it
# (sync-protocol.md §12), or its 24 h window would start at a wrong date.
synced=true
[ -e "$synced_file" ] || synced=false
# Records the failure (the 16 newest, as the agent keeps them) and ends the trial. `current` in
# state.json follows the link, so it changes only after a rollback.
write_state --arg v "$pending" --arg at "$now" --argjson stuck "$stuck" --argjson synced "$synced" --arg prev "$previous" '
	.failed = ((.failed | if type == "object" then . else {} end)
		| with_entries(select(.value | type == "object"))
		| . + {($v): ({at: $at, reason: "health_timeout"}
			+ (if $synced then {} else {clockSynced: false} end))}
		| to_entries | sort_by(.value.at) | .[-16:] | from_entries)
	| (if $stuck == 0 then .current = $prev else . end)
	| .pending = null | .pendingSince = null'
log "release $pending marked failed (health_timeout)"
# Restart only when `current` moved: otherwise the running release is the one the link names,
# and a restart would blank the screen for nothing. (After a cut the boot restarts everything.)
if [ "$switched" = 1 ]; then
	systemctl restart --no-block signora-renderer.service signora-agent.service ||
		log "WARNING: could not restart the services"
fi
exit "$stuck"
