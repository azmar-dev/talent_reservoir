#!/usr/bin/env bash
# Production only, run as root after gen-secrets.sh: give each secret file to the service that reads it,
# with no world-readable files. Compose (non-swarm) mounts secret files with their host owner and mode.
#   app UID/GID 10001 (api, worker, migrate) · postgres 999 · garage and meilisearch run as root
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $EUID -eq 0 ]] || { echo "Run as root." >&2; exit 1; }
command -v setfacl >/dev/null || { echo "Install the 'acl' package (setfacl)." >&2; exit 1; }
APP_GID="${TALENT_RESERVOIR_APP_GID:-10001}"
PG_UID=999

chown root:root secrets && chmod 0711 secrets   # traversable for the mounts, not listable

own() { # own <file> <group> <mode>
  chown "root:$2" "secrets/$1"; chmod "$3" "secrets/$1"; setfacl -b "secrets/$1"
}
own garage_rpc_secret       root       0600
own garage_admin_token      root       0640; setfacl -m "g:${APP_GID}:r" secrets/garage_admin_token   # + migrate
own garage_metrics_token    root       0600
own meili_master_key        "$APP_GID" 0640   # meilisearch reads it as root; the worker uses it
own meili_search_key        "$APP_GID" 0640   # api (search-only key)
own s3_access_key           "$APP_GID" 0640
own s3_secret_key           "$APP_GID" 0640
own s3_api_access_key       "$APP_GID" 0640
own s3_api_secret_key       "$APP_GID" 0640
own dp-cert.pfx             "$APP_GID" 0640
own dp_cert_password        "$APP_GID" 0640
own recovery_pepper         "$APP_GID" 0640
own graph_mail_client_secret "$APP_GID" 0640   # worker (system email via Graph)
own smtp_password           "$APP_GID" 0640   # worker (system email via SMTP)
own postgres_bootstrap_password "$PG_UID" 0600
own postgres_owner_password "$PG_UID"  0640; setfacl -m "g:${APP_GID}:r" secrets/postgres_owner_password  # + migrate
own postgres_app_password   "$APP_GID" 0640; setfacl -m "u:${PG_UID}:r" secrets/postgres_app_password     # + postgres init
ls -l secrets
