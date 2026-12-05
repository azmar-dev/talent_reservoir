#!/usr/bin/env bash
# One-time upgrade for installations created before Phase 11 (ADR 0018, runbook "Upgrade notes"). There,
# talent_reservoir_owner is the role initdb created: the cluster's bootstrap superuser, which Postgres never lets lose
# SUPERUSER. So ownership moves instead: a new NOSUPERUSER role takes over the database, the schema and every object
# in it, and the names are swapped. The old role becomes talent_reservoir_bootstrap (superuser, first-init only).
# Passwords come from deploy/secrets inside the container, never from the command line. Safe to run again: it stops
# if the owner is already not a superuser. Run with the stack up (`migrate` must not be running).
set -euo pipefail
cd "$(dirname "$0")/.."
set -a; source .env; set +a
files=(-f docker-compose.yml)
[[ "${DOTNET_ENVIRONMENT:-}" == "Development" && -f docker-compose.dev.yml ]] && files+=(-f docker-compose.dev.yml)
psql_as() { local user="$1"; shift; docker compose "${files[@]}" exec -T postgres psql -v ON_ERROR_STOP=1 -X -q -U "$user" -d talent_reservoir "$@"; }

# Who can log in locally decides where we are (local socket connections are trusted inside the container).
if psql_as talent_reservoir_bootstrap -Atc "select 1" >/dev/null 2>&1 \
   && [[ "$(psql_as talent_reservoir_bootstrap -Atc "select rolsuper from pg_roles where rolname = 'talent_reservoir_owner'")" == "f" ]]; then
  echo "Nothing to do: talent_reservoir_owner is not a superuser."
  exit 0
fi

echo "1/3 Temporary superuser for the switch."
psql_as talent_reservoir_owner <<'SQL'
DO $$
BEGIN
    -- A talent_reservoir_bootstrap left by an earlier manual attempt owns nothing; its name is needed.
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'talent_reservoir_bootstrap' AND oid <> 10) THEN
        DROP ROLE talent_reservoir_bootstrap;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'talent_reservoir_upgrade') THEN
        CREATE ROLE talent_reservoir_upgrade LOGIN SUPERUSER;
    END IF;
END $$;
SQL

echo "2/3 New owner takes over the database, the schema and its objects; names swapped."
psql_as talent_reservoir_upgrade <<'SQL'
\set owner_password `cat /run/secrets/postgres_owner_password`
\set bootstrap_password `cat /run/secrets/postgres_bootstrap_password`
BEGIN;
CREATE ROLE talent_reservoir_owner_new LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS NOREPLICATION;
ALTER DATABASE talent_reservoir OWNER TO talent_reservoir_owner_new;
ALTER SCHEMA public OWNER TO talent_reservoir_owner_new;
DO $$
DECLARE r record;
BEGIN
    -- Tables, views and free-standing sequences (indexes, triggers and owned sequences follow their table).
    FOR r IN
        SELECT c.oid::regclass AS name, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'public' AND c.relowner = 10 AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype IN ('e', 'a', 'i'))
        ORDER BY c.relkind = 'S'
    LOOP
        EXECUTE format(CASE WHEN r.relkind = 'S' THEN 'ALTER SEQUENCE %s OWNER TO talent_reservoir_owner_new'
                            WHEN r.relkind = 'v' THEN 'ALTER VIEW %s OWNER TO talent_reservoir_owner_new'
                            WHEN r.relkind = 'm' THEN 'ALTER MATERIALIZED VIEW %s OWNER TO talent_reservoir_owner_new'
                            ELSE 'ALTER TABLE %s OWNER TO talent_reservoir_owner_new' END, r.name);
    END LOOP;
    -- Functions (the audit_log guard) and enum/domain types made by migrations; extension members stay.
    FOR r IN
        SELECT p.oid::regprocedure AS name FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname = 'public' AND p.proowner = 10
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
    LOOP
        EXECUTE format('ALTER ROUTINE %s OWNER TO talent_reservoir_owner_new', r.name);
    END LOOP;
    FOR r IN
        SELECT t.oid::regtype AS name FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
        WHERE n.nspname = 'public' AND t.typowner = 10 AND t.typtype IN ('e', 'd')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_type'::regclass AND d.objid = t.oid AND d.deptype = 'e')
    LOOP
        EXECUTE format('ALTER TYPE %s OWNER TO talent_reservoir_owner_new', r.name);
    END LOOP;
END $$;
ALTER ROLE talent_reservoir_owner RENAME TO talent_reservoir_bootstrap;
ALTER ROLE talent_reservoir_owner_new RENAME TO talent_reservoir_owner;
ALTER ROLE talent_reservoir_owner PASSWORD :'owner_password';
ALTER ROLE talent_reservoir_bootstrap PASSWORD :'bootstrap_password';
COMMIT;
SQL

echo "3/3 Grants for the app role under the new owner; temporary role removed."
docker compose "${files[@]}" exec -T postgres sh /docker-entrypoint-initdb.d/05-owner-role.sh
docker compose "${files[@]}" exec -T postgres sh /docker-entrypoint-initdb.d/10-app-role.sh
psql_as talent_reservoir_bootstrap -c "DROP ROLE talent_reservoir_upgrade"

left="$(psql_as talent_reservoir_bootstrap -Atc "
  SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
  WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p', 'v', 'm', 'S')
    AND c.relowner <> (SELECT oid FROM pg_roles WHERE rolname = 'talent_reservoir_owner')
    AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')")"
super="$(psql_as talent_reservoir_bootstrap -Atc "select rolsuper from pg_roles where rolname = 'talent_reservoir_owner'")"
[[ "$left" == "0" && "$super" == "f" ]] || { echo "Check failed: $left objects not owned by talent_reservoir_owner, superuser=$super." >&2; exit 1; }
echo "Done: talent_reservoir_owner owns the schema and is not a superuser. Restart migrate, api and worker: docker compose up -d"
