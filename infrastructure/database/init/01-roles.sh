#!/bin/sh
# Runs once, on the first start of an empty PostgreSQL volume (docker-entrypoint-initdb.d),
# as the superuser. Creates the two login roles and the signora database
# (docs/database-schema.md §1, docs/infrastructure.md §3). Table privileges are set by the
# first migration, which runs as signora_owner.
set -eu

owner_password=$(cat "${SIGNORA_OWNER_PASSWORD_FILE:-/run/secrets/postgres_owner_password}")
app_password=$(cat "${SIGNORA_APP_PASSWORD_FILE:-/run/secrets/postgres_app_password}")

psql -v ON_ERROR_STOP=1 --no-psqlrc --username "$POSTGRES_USER" --dbname postgres \
  -v owner_password="$owner_password" -v app_password="$app_password" <<'SQL'
CREATE ROLE signora_owner LOGIN PASSWORD :'owner_password';
CREATE ROLE signora_app   LOGIN PASSWORD :'app_password';
CREATE DATABASE signora OWNER signora_owner;
\connect signora
-- Hangfire creates and upgrades its own tables at worker start, as signora_app, so it
-- owns this schema and nothing else.
CREATE SCHEMA hangfire AUTHORIZATION signora_app;
SQL
