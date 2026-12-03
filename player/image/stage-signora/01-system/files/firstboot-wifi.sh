#!/bin/sh
# Wi-Fi profile hardening for first boot (player-spec.md §2.4, #236). Sourced by firstboot.sh.
#
# A player has no secret agent and its PSK is system-owned. A transient reject (brcmfmac
# ASSOC-REJECT status_code=16) makes NetworkManager ask for new secrets, fail with no-secrets
# and stop trying until a reboot. These keys make it retry without asking; the retry timer
# (signora-wifi-retry) covers a profile NetworkManager still blocks.

# keyfile_set <file> <section> <key> <value>: sets key=value in [section] (created when absent),
# dropping every earlier setting of that key, so ours win over a user-supplied keyfile.
keyfile_set() {
	awk -v section="$2" -v key="$3" -v value="$4" '
		/^[[:space:]]*\[/ {
			insec = ($0 == "[" section "]")
			print
			if (insec) { seen = 1; print key "=" value }
			next
		}
		insec { t = $0; gsub(/[ \t]/, "", t); if (index(t, key "=") == 1) next }
		{ print }
		END { if (!seen) { print ""; print "[" section "]"; print key "=" value } }
	' "$1" >"$1.awk" && mv -f "$1.awk" "$1"
}

# harden_wifi_keyfile <file>: retry forever, never ask an agent for secrets.
harden_wifi_keyfile() {
	keyfile_set "$1" connection auth-retries 0
	keyfile_set "$1" connection autoconnect-retries 0
	keyfile_set "$1" connection autoconnect true
	# An open network has no [wifi-security]; adding one would break it.
	if grep -q '^\[wifi-security\]' "$1"; then
		keyfile_set "$1" wifi-security psk-flags 0
	fi
}
