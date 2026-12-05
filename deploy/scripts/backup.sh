#!/usr/bin/env bash
# Nightly encrypted backup (doc 09 §4, ADR 0018): database dump, erasure journal + key ring, and the file mirror,
# encrypted with age to TALENT_RESERVOIR_BACKUP_RECIPIENTS into TALENT_RESERVOIR_BACKUP_DIR (a local folder you sync
# off the server). Run nightly from cron (runbook "Backups: first setup") and before every upgrade.
set -euo pipefail
cd "$(dirname "$0")/.."
set -a; source .env; set +a
dir="${TALENT_RESERVOIR_BACKUP_DIR:-/srv/talent-reservoir-backups}"
recipients="${TALENT_RESERVOIR_BACKUP_RECIPIENTS:-./backup-recipients.txt}"
[[ -s "$recipients" ]] || { echo "No age recipients file at $recipients (runbook: 'Backups: first setup')." >&2; exit 2; }
mkdir -p "$dir"
files=(-f docker-compose.yml)
[[ "${DOTNET_ENVIRONMENT:-}" == "Development" && -f docker-compose.dev.yml ]] && files+=(-f docker-compose.dev.yml)
force=()
[[ "${TALENT_RESERVOIR_BACKUP_FORCE_PRUNE:-}" == "1" ]] && force=(-e TALENT_RESERVOIR_BACKUP_FORCE_PRUNE=1)
exec docker compose "${files[@]}" run --rm -T "${force[@]}" backup backup
