#!/bin/sh
# Runs the migration bundle as signora_owner. MIGRATE_CONNECTION is the connection string without
# the password, MIGRATE_PASSWORD_FILE the secret file that holds it (no secret in the environment).
set -eu

: "${MIGRATE_CONNECTION:?}" "${MIGRATE_PASSWORD_FILE:?}"

# GSS Encryption Mode=Disable: Npgsql would otherwise probe for libgssapi_krb5 (absent here, not needed) and log an error.
# Quote the password for the connection string: wrap it in double quotes, doubling any inside it.
password=$(sed -e 's/"/""/g' "$MIGRATE_PASSWORD_FILE" | head -n 1)
exec /app/efbundle --connection "${MIGRATE_CONNECTION};GSS Encryption Mode=Disable;Password=\"${password}\""
