#!/usr/bin/env bash
# Restores one backup into a new, empty database (docs/infrastructure.md §8).
#
#   restore.sh <object-key> <age-identity-file> [project] [database]
#
#   object-key  e.g. daily/signora-20261202T020000Z.dump.age
#   project     compose project whose postgres receives the data (default: signora-restoretest,
#               the drill's throwaway project; for the live project, drop its `signora` database first)
#   database    default: signora (created here, owned by signora_owner; an existing one is refused)
#
# The READ credential is supplied by the owner at restore time and is never stored on the host:
#   AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY, BACKUP_ENDPOINT, BACKUP_BUCKET (environment)
# The age identity is copied to the host only for the restore and removed afterwards (shred -u); it
# never stays there.
# SIGNORA_DIR (default: the repository root) holds docker-compose.yml and secrets/.
set -euo pipefail

key=${1:?usage: restore.sh <object-key> <age-identity-file> [project] [database]}
identity=${2:?usage: restore.sh <object-key> <age-identity-file> [project] [database]}
project=${3:-signora-restoretest}
database=${4:-signora}
: "${BACKUP_ENDPOINT:?}" "${BACKUP_BUCKET:?}" "${AWS_ACCESS_KEY_ID:?}" "${AWS_SECRET_ACCESS_KEY:?}"
dir=${SIGNORA_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)}
[ -r "$identity" ] || { echo "error: cannot read $identity" >&2; exit 1; }

export AWS_DEFAULT_REGION=auto AWS_REQUEST_CHECKSUM_CALCULATION=when_required \
  AWS_RESPONSE_CHECKSUM_VALIDATION=when_required AWS_PAGER="" SIGNORA_VERSION=${SIGNORA_VERSION:-unused}
pg() { docker compose --project-directory "$dir" -p "$project" exec -T postgres "$@"; }

exists=$(pg psql -qtA --username postgres --dbname postgres -v "db=$database" \
  <<<"SELECT 1 FROM pg_database WHERE datname = :'db'")
[ -z "$exists" ] || { echo "error: database $database already exists in project $project" >&2; exit 1; }

pg psql -q --username postgres --dbname postgres -v ON_ERROR_STOP=1 -v "db=$database" \
  <<<'CREATE DATABASE :"db" OWNER signora_owner'
# A failed restore must not leave a half-filled database behind (the next try would be refused).
ok=0
cleanup() {
  [ "$ok" = 1 ] && return
  echo "restore failed: dropping $database" >&2
  pg psql -q --username postgres --dbname postgres -v "db=$database" <<<'DROP DATABASE IF EXISTS :"db"' \
    || echo "drop it by hand: DROP DATABASE $database (project $project)" >&2
}
trap cleanup EXIT

# Ownership and grants come back as dumped (signora_owner owns, signora_app has its privileges), so the
# restore runs as the superuser. --exit-on-error: a partial restore is a failed restore.
aws s3 cp "s3://$BACKUP_BUCKET/$key" - --endpoint-url "$BACKUP_ENDPOINT" --only-show-errors \
  | age -d -i "$identity" \
  | pg pg_restore --username postgres --dbname "$database" --exit-on-error
ok=1
echo "restored $key into $project/$database"
echo "reminder: remove the age identity from the host now (shred -u $identity)"
