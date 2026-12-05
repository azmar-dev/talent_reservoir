-- Creates the schema owner role, which is NOT a superuser (review P1 L1): migrations run as talent_reservoir_owner,
-- while the image's superuser (talent_reservoir_bootstrap) is used only here, at first init.
-- Run by 05-owner-role.sh as the bootstrap superuser; :owner_password is set by \set from the Docker secret.
-- Idempotent: safe to run again (also used by the integration tests).
SELECT format('CREATE ROLE talent_reservoir_owner LOGIN PASSWORD %L', :'owner_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'talent_reservoir_owner') \gexec
ALTER ROLE talent_reservoir_owner PASSWORD :'owner_password';
ALTER ROLE talent_reservoir_owner NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS NOREPLICATION;

ALTER DATABASE talent_reservoir OWNER TO talent_reservoir_owner;
ALTER SCHEMA public OWNER TO talent_reservoir_owner;
-- The extensions the schema needs (doc 02). All three are trusted, so the owner could create them too.
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE EXTENSION IF NOT EXISTS citext;
CREATE EXTENSION IF NOT EXISTS pgcrypto;
