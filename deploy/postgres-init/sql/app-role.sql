-- Creates the runtime role (DML only). Migrations run as talent_reservoir_owner (CLAUDE.md, doc 02).
-- Run by 10-app-role.sh on first database init; :app_password is set by \set from the Docker secret.
-- Idempotent: safe to run again (also used by the integration tests).
SELECT format('CREATE ROLE talent_reservoir_app LOGIN PASSWORD %L', :'app_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'talent_reservoir_app') \gexec
ALTER ROLE talent_reservoir_app PASSWORD :'app_password';
ALTER ROLE talent_reservoir_app NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;

REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT CONNECT ON DATABASE talent_reservoir TO talent_reservoir_app;
GRANT USAGE ON SCHEMA public TO talent_reservoir_app;

-- Tables and sequences created later by the owner (migrations) get DML grants automatically.
-- Tables that must be stricter (audit_log: INSERT/SELECT only) revoke in their migration.
ALTER DEFAULT PRIVILEGES FOR ROLE talent_reservoir_owner IN SCHEMA public
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO talent_reservoir_app;
ALTER DEFAULT PRIVILEGES FOR ROLE talent_reservoir_owner IN SCHEMA public
    GRANT USAGE, SELECT ON SEQUENCES TO talent_reservoir_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO talent_reservoir_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO talent_reservoir_app;

-- Re-running this script must not hand back what migrations took away (review L2).
DO $$
BEGIN
    IF to_regclass('public.audit_log') IS NOT NULL THEN
        REVOKE UPDATE, DELETE, TRUNCATE ON audit_log FROM talent_reservoir_app;
    END IF;
END $$;
