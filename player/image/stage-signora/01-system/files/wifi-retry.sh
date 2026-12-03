#!/bin/sh
# Brings the Wi-Fi profile up again when NetworkManager has given up on it (player-spec.md
# §2.4, #236). Run by signora-wifi-retry.timer every 60 s. Quiet and cheap: it exits at once
# without a signora-wifi profile (Ethernet-only players), while NetworkManager is connecting
# or connected, and while the radio is off. Backoff: after 3 failures in a row it tries only on every 5th tick
# (about every 5 min); one attempt waits up to 45 s. The id comes from firstboot-wifi.sh, which
# forces id=signora-wifi in the keyfile.
set -u

PROFILE=signora-wifi
STATE=/run/signora-wifi-retry

[ -e "/etc/NetworkManager/system-connections/$PROFILE.nmconnection" ] || exit 0
# The first Wi-Fi device's state; "connecting (need authentication)" is not "disconnected".
state=$(nmcli -t -f TYPE,STATE device 2>/dev/null | sed -n 's/^wifi://p' | head -n 1)
if [ "$state" != disconnected ]; then
	rm -f "$STATE" # connected, connecting, unavailable (radio off) or no device
	exit 0
fi

n=$(cat "$STATE" 2>/dev/null || echo 0)
n=$((n + 1))
if [ "$n" -gt 3 ] && [ $((n % 5)) -ne 0 ]; then
	echo "$n" >"$STATE"
	exit 0
fi
if nmcli --wait 45 connection up "$PROFILE" >/dev/null 2>&1; then
	echo "signora-wifi-retry: $PROFILE is up again"
	rm -f "$STATE"
else
	echo "signora-wifi-retry: $PROFILE did not come up (attempt $n)"
	echo "$n" >"$STATE"
fi
exit 0
