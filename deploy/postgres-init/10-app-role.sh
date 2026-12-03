#!/bin/sh
# Postgres entrypoint hook (first init only). Reads the app role password from the Docker secret.
set -eu
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
     -v app_password="$(cat /run/secrets/postgres_app_password)" \
     -f /docker-entrypoint-initdb.d/sql/app-role.sql
