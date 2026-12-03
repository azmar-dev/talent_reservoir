#!/bin/sh
# Postgres entrypoint hook (first init only). The app role password is read inside psql from the
# Docker secret, so it never appears on a command line (visible in `ps`).
set -eu
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
\set app_password `cat /run/secrets/postgres_app_password`
\i /docker-entrypoint-initdb.d/sql/app-role.sql
SQL
