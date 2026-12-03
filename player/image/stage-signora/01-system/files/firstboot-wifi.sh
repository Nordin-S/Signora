#!/bin/sh
# Wi-Fi profile hardening for first boot (player-spec.md §2.4, #236). Sourced by firstboot.sh.
#
# A player has no secret agent and its PSK is system-owned. A transient reject (brcmfmac
# ASSOC-REJECT status_code=16) makes NetworkManager ask for new secrets, fail with no-secrets
# and stop trying until a reboot. These keys make it retry without asking; the retry timer
# (signora-wifi-retry) covers a profile NetworkManager still blocks.

# keyfile_set <file> <section> <key> <value>: sets key=value in [section] (created when absent),
# dropping every earlier setting of that key, so ours win over a user-supplied keyfile. The
# result is 0600 from creation (the file holds the PSK) and on disk before it replaces the file.
keyfile_set() {
	(
		umask 077
		awk -v section="$2" -v key="$3" -v value="$4" '
			/^[ \t]*\[/ {
				h = $0; gsub(/^[ \t]+|[ \t]+$/, "", h)
				insec = (h == "[" section "]")
				print
				if (insec) { seen = 1; print key "=" value }
				next
			}
			insec { t = $0; gsub(/[ \t]/, "", t); if (index(t, key "=") == 1) next }
			{ print }
			END { if (!seen) { print ""; print "[" section "]"; print key "=" value } }
		' "$1" >"$1.awk"
	) || return 1
	chmod 0600 "$1.awk"
	sync "$1.awk"
	mv -f "$1.awk" "$1"
}

# harden_wifi_keyfile <file>: the profile is named signora-wifi (what wifi-retry.sh brings up,
# whatever id the user's keyfile had), retries forever and never asks an agent for secrets.
harden_wifi_keyfile() {
	# CRLF from a keyfile edited on Windows.
	(
		umask 077
		tr -d '\r' <"$1" >"$1.awk"
	) && mv -f "$1.awk" "$1"
	keyfile_set "$1" connection id signora-wifi
	keyfile_set "$1" connection auth-retries 0
	keyfile_set "$1" connection autoconnect-retries 0
	keyfile_set "$1" connection autoconnect true
	# NetworkManager accepts both section names. An open network has neither, and adding one
	# would break it; never add a second.
	for sec in 802-11-wireless-security wifi-security; do
		if grep -Eq "^[[:space:]]*\\[$sec\\][[:space:]]*\$" "$1"; then
			keyfile_set "$1" "$sec" psk-flags 0
		fi
	done
}
