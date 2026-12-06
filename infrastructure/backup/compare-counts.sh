#!/usr/bin/env bash
# Compares row counts of a restore drill (docs/infrastructure.md §8.2):
#
#   compare-counts.sh <live-counts> <restored-counts>
#
# Both files hold one "schema.table count" line per table (restore-drill.sh produces them).
# Exit 0 when every table has the same count, except that
#   - GROWING tables (written all the time, rows only added; see docs/database-schema.md) may have
#     fewer rows restored than live: the rows written since the dump;
#   - CHURN tables (rows added and pruned within minutes) may differ either way.
# Anything else exits 1: another table differing, a growing table with MORE rows restored than
# live, or a table present on one side only. Every difference is printed with its size.
set -euo pipefail

live=${1:?usage: compare-counts.sh <live-counts> <restored-counts>}
restored=${2:?usage: compare-counts.sh <live-counts> <restored-counts>}

# Names are matched after the schema ("public."). Growing: audit_log (append-only), device_heartbeat
# (a sample per device per 5 min), playback_event and its partitions (proof of play),
# device_log_upload (a row per log upload). Churn: device_access_token (15-minute tokens),
# device_auth_challenge (60-second challenges) and device_pairing (unclaimed codes, dropped after 24 h),
# all pruned by PruneAuthArtifacts every 15 minutes.
awk '
  BEGIN {
    n = split("audit_log device_heartbeat playback_event device_log_upload", g, " ")
    for (i = 1; i <= n; i++) growing[g[i]] = 1
    churn["device_access_token"] = churn["device_auth_challenge"] = churn["device_pairing"] = 1
  }
  FNR == 1 { file++ }
  { if (file == 1) l[$1] = $2; else r[$1] = $2; names[$1] = 1 }
  END {
    bad = 0; tolerated = 0; total = 0
    for (t in names) {
      total++
      base = t; sub(/^[^.]*\./, "", base)
      if (base ~ /^playback_event_/) base = "playback_event"
      if (!(t in l)) { printf "FAIL  %s: only in the restored database (%s rows)\n", t, r[t] | "sort"; bad++; continue }
      if (!(t in r)) { printf "FAIL  %s: missing from the restored database (live %s rows)\n", t, l[t] | "sort"; bad++; continue }
      d = r[t] - l[t]
      if (d == 0) continue
      if ((base in growing) && d < 0) { printf "ok    %s: live %s, restored %s (%d, written since the dump)\n", t, l[t], r[t], d | "sort"; tolerated++ }
      else if (base in churn)         { printf "ok    %s: live %s, restored %s (%+d, churn)\n", t, l[t], r[t], d | "sort"; tolerated++ }
      else { printf "FAIL  %s: live %s, restored %s (%+d)\n", t, l[t], r[t], d | "sort"; bad++ }
    }
    close("sort")
    if (bad) { printf "drill failed: %d of %d tables differ\n", bad, total; exit 1 }
    if (tolerated) printf "drill passed: %d tables, %d differ only as continuously written tables do\n", total, tolerated
    else printf "drill passed: %d tables, identical row counts\n", total
  }
' <(sort "$live") <(sort "$restored")
