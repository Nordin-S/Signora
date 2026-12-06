#!/usr/bin/env bash
# Restore drill (docs/infrastructure.md §8): restores a backup into a throwaway compose project and
# compares row counts per table with the live database.
#
#   restore-drill.sh <object-key> <age-identity-file>
#
# The age identity is copied to the host only for the drill and removed afterwards (shred -u).
# Takes the environment of restore.sh (read credential, BACKUP_ENDPOINT, BACKUP_BUCKET). Run it
# right after a fresh backup: compare-counts.sh accepts the continuously written tables (audit_log,
# heartbeats, proof of play, ...) having fewer rows restored than live (the rows written since the
# dump) and requires every other table to match exactly. The throwaway project
# (signora-restoretest, own volume, no published ports) is removed at the end; KEEP=1 keeps it.
# SOURCE_PROJECT (default: signora) is the live project to compare with.
set -euo pipefail

key=${1:?usage: restore-drill.sh <object-key> <age-identity-file>}
identity=${2:?usage: restore-drill.sh <object-key> <age-identity-file>}
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
dir=${SIGNORA_DIR:-$(cd "$here/../.." && pwd)}
source_project=${SOURCE_PROJECT:-signora}
drill=signora-restoretest
[ "$source_project" != "$drill" ] || { echo "error: source and drill project are the same" >&2; exit 1; }
export SIGNORA_DIR=$dir SIGNORA_VERSION=${SIGNORA_VERSION:-unused}

cleanup() {
  if [ "${KEEP:-0}" = 1 ]; then
    echo "kept project $drill"
  else
    docker compose --project-directory "$dir" -p "$drill" down -v --remove-orphans >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

docker compose --project-directory "$dir" -p "$drill" up -d --wait postgres
# The fresh project's init created an empty `signora` (with the hangfire schema); restore.sh makes its own.
docker compose --project-directory "$dir" -p "$drill" exec -T postgres \
  psql -q --username postgres --dbname postgres -v ON_ERROR_STOP=1 <<<'DROP DATABASE IF EXISTS signora'
"$here/restore.sh" "$key" "$identity" "$drill" signora

# One "schema.table count" line per user table (hangfire's job tables are transient and skipped).
counts() { # counts <project>
  local psql=(docker compose --project-directory "$dir" -p "$1" exec -T postgres
    psql -qtA --username postgres --dbname signora -v ON_ERROR_STOP=1)
  local q
  q=$("${psql[@]}" <<'SQL'
SELECT string_agg(format('SELECT %L AS t, count(*) AS n FROM %I.%I', schemaname || '.' || tablename, schemaname, tablename), ' UNION ALL ')
FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema', 'hangfire')
SQL
  )
  [ -n "$q" ] || { echo "error: no tables in $1" >&2; return 1; }
  "${psql[@]}" <<<"SELECT t || ' ' || n FROM ($q) AS c ORDER BY t"
}

work=$(mktemp -d)
trap 'rm -rf "$work"; cleanup' EXIT
counts "$source_project" >"$work/live"
counts "$drill" >"$work/restored"
"$here/compare-counts.sh" "$work/live" "$work/restored"
