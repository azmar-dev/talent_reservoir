#!/usr/bin/env bash
# Creates deploy/secrets/* with random values. Never overwrites an existing file.
# Production: run as root, then scripts/secure-secrets.sh (install.sh runs both; re-run them after an upgrade adds a secret).
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
mkdir -p secrets
chmod 0700 secrets

rand_hex() { openssl rand -hex "$1"; }
put() { # put <name> <value>
  local f="secrets/$1"
  if [[ -s "$f" ]]; then echo "  keep   $1"; return; fi
  printf '%s' "$2" > "$f"; echo "  create $1"
}

echo "Secrets in deploy/secrets:"
put postgres_bootstrap_password "$(rand_hex 24)"   # Postgres superuser: first init only
put postgres_owner_password "$(rand_hex 24)"
put postgres_app_password   "$(rand_hex 24)"
put meili_master_key        "$(rand_hex 32)"
# The API's search-only Meilisearch key. Meilisearch derives a key's value as hex(HMAC-SHA256(master key, uid)); the Worker
# creates the key with this uid (MeiliKeys.SearchKeyUid in the code), so the API never needs the master key.
MEILI_SEARCH_KEY_UID="6e7f2a3c-5b1d-4c8e-9a0f-3d2b1c4e5f60"
put meili_search_key        "$(printf '%s' "$MEILI_SEARCH_KEY_UID" | openssl dgst -sha256 -hmac "$(cat secrets/meili_master_key)" | awk '{print $NF}')"
put s3_access_key           "GK$(rand_hex 12)"       # Garage key id format: GK + 24 hex
put s3_secret_key           "$(rand_hex 32)"
put s3_api_access_key       "GK$(rand_hex 12)"       # the API's narrower key (ADR 0018)
put s3_api_secret_key       "$(rand_hex 32)"
put garage_rpc_secret       "$(rand_hex 32)"
put garage_admin_token      "$(rand_hex 32)"
put garage_metrics_token    "$(rand_hex 32)"
put dp_cert_password        "$(rand_hex 24)"
put recovery_pepper         "$(rand_hex 32)"       # HMAC key for recovery-code hashes (API only)
# System email credentials (Worker only): created empty, filled by the operator for the chosen transport
# (deploy/.env.example). An empty file counts as "not set".
for f in graph_mail_client_secret smtp_password; do
  if [[ -e "secrets/$f" ]]; then echo "  keep   $f"; else : > "secrets/$f"; echo "  create $f (empty: fill in if you use it)"; fi
done

if [[ ! -s secrets/dp-cert.pfx ]]; then
  tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
  openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes -subj "/CN=talent-reservoir-data-protection" \
    -keyout "$tmp/key.pem" -out "$tmp/cert.pem" 2>/dev/null
  openssl pkcs12 -export -inkey "$tmp/key.pem" -in "$tmp/cert.pem" -out secrets/dp-cert.pfx \
    -passout "file:secrets/dp_cert_password"
  echo "  create dp-cert.pfx (self-signed, Data Protection key encryption)"
else
  echo "  keep   dp-cert.pfx"
fi

# Compose (non-swarm) secrets keep host owner and mode, and the containers run as other UIDs.
# Production: run scripts/secure-secrets.sh as root next (per-service owners, no world-readable files).
# Local review without root: files must be readable by the container UIDs, so they are 0644 inside
# a 0700 directory that other host users cannot enter.
chmod 0644 secrets/*
