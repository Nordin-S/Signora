#!/usr/bin/env bash
# Nightly encrypted PostgreSQL backup (docs/infrastructure.md §8, security.md OPS-3).
#
#   backup.sh [config-file]        default config: /etc/signora/backup.env (root, 0600)
#
# pg_dump (custom format) runs inside the postgres container and is encrypted to a public age
# recipient on the way out, so the plaintext never touches a disk. It is staged as ciphertext and
# uploaded only when pg_dump succeeded, so a failed dump leaves no truncated object in the bucket
# (which the host could not delete). The upload credential can only write objects: the script never
# lists, reads or deletes. Needs docker compose, age and the AWS CLI.
set -euo pipefail

config=${1:-/etc/signora/backup.env}
[ -r "$config" ] || { echo "error: cannot read $config" >&2; exit 1; }
# The credential must not be readable by others.
[ "$(stat -c %a "$config")" = 600 ] || { echo "error: $config must have mode 0600" >&2; exit 1; }
set -a
# shellcheck disable=SC1090
. "$config"
set +a

: "${SIGNORA_DIR:?}" "${BACKUP_ENDPOINT:?}" "${BACKUP_BUCKET:?}" "${AGE_RECIPIENT:?}"
: "${AWS_ACCESS_KEY_ID:?}" "${AWS_SECRET_ACCESS_KEY:?}"
project=${COMPOSE_PROJECT:-signora}
state_dir=${BACKUP_STATE_DIR:-/var/lib/signora-backup}

# R2 and Garage do not accept the SDK's default CRC checksums on every operation.
export AWS_DEFAULT_REGION=auto AWS_REQUEST_CHECKSUM_CALCULATION=when_required \
  AWS_RESPONSE_CHECKSUM_VALIDATION=when_required AWS_PAGER=""
# compose interpolates the version even for `exec`; no image is touched.
export SIGNORA_VERSION=${SIGNORA_VERSION:-unused}

umask 077
install -d -m 0700 "$state_dir"
staged=$(mktemp "$state_dir/dump.XXXXXX")
trap 'rm -f "$staged"' EXIT

stamp=$(date -u +%Y%m%dT%H%M%SZ)
name="signora-$stamp.dump.age"

# The superuser over the container's local socket (no password): signora_owner cannot read the
# hangfire schema, which signora_app owns, and the dump must be complete.
docker compose --project-directory "$SIGNORA_DIR" -p "$project" exec -T postgres \
  pg_dump -Fc --username postgres --dbname signora \
  | age -r "$AGE_RECIPIENT" > "$staged"

[ -s "$staged" ] || { echo "error: the dump is empty" >&2; exit 1; }

put() { # put <prefix>
  aws s3 cp "$staged" "s3://$BACKUP_BUCKET/$1/$name" --endpoint-url "$BACKUP_ENDPOINT" --only-show-errors
}
put daily
# The first of the month also goes to monthly/ (kept ~12 months by the bucket's lifecycle rule).
if [ "$(date -u +%d)" = 01 ]; then put monthly; fi

printf '%s %s %s bytes\n' "$stamp" "$name" "$(stat -c %s "$staged")" > "$state_dir/last-success"
echo "uploaded $name"
