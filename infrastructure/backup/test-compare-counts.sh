#!/usr/bin/env bash
# Exercises compare-counts.sh with canned counts: the outcomes restore-drill.sh must tell apart.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

base='public.audit_log 10
public.device_heartbeat 21
public.playback_event 100
public.playback_event_2026_11 100
public.playback_event_default 0
public.device_access_token 4
public.device_pairing 2
public.media_asset 7
public.organization 1'
echo "$base" >"$work/live"

check() { # label expected-exit expected-output-pattern restored-counts
  local label=$1 expected=$2 pattern=$3 status=0 output
  echo "$4" >"$work/restored"
  echo "=== $label (expect exit $expected)"
  output=$("$here/compare-counts.sh" "$work/live" "$work/restored") || status=$?
  echo "$output"
  if ((status != expected)); then echo "UNEXPECTED exit $status for: $label" >&2; exit 1; fi
  if ! grep -qE "$pattern" <<<"$output"; then echo "missing expected output: $pattern" >&2; exit 1; fi
}

check "identical" 0 '^drill passed: 9 tables, identical row counts' "$base"
check "continuous tables behind live" 0 '^ok    public.device_heartbeat: live 21, restored 20 \(-1' \
  "$(sed -e 's/heartbeat 21/heartbeat 20/' -e 's/playback_event_2026_11 100/playback_event_2026_11 98/' -e 's/audit_log 10/audit_log 9/' <<<"$base")"
check "churn table differs either way" 0 '^ok    public.device_access_token: live 4, restored 6 \(\+2, churn' \
  "${base/access_token 4/access_token 6}"
check "pairing churn" 0 '^ok    public.device_pairing: live 2, restored 1 \(-1, churn' \
  "${base/device_pairing 2/device_pairing 1}"
check "other table differs" 1 '^FAIL  public.media_asset: live 7, restored 6 \(-1\)' \
  "${base/media_asset 7/media_asset 6}"
check "continuous table has more restored" 1 '^FAIL  public.device_heartbeat: live 21, restored 22 \(\+1\)' \
  "${base/heartbeat 21/heartbeat 22}"
check "table missing from restore" 1 '^FAIL  public.organization: missing' \
  "$(grep -v organization <<<"$base")"
check "extra table in restore" 1 '^FAIL  public.extra: only in the restored' \
  "$base
public.extra 1"
echo "compare-counts test OK"
