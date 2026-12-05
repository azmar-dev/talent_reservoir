#!/usr/bin/env bash
# Encrypted copy of deploy/secrets and deploy/.env (doc 09 §4: "on change", kept forever). Run as root after
# gen-secrets.sh, a certificate renewal or any .env change. Needs only Docker (age runs in the backup image).
set -euo pipefail
cd "$(dirname "$0")/.."
set -a; source .env; set +a
dir="${TALENT_RESERVOIR_BACKUP_DIR:-/srv/talent-reservoir-backups}/secrets"
recipients="$(realpath "${TALENT_RESERVOIR_BACKUP_RECIPIENTS:-./backup-recipients.txt}")"
mkdir -p "$dir"
out="$dir/secrets-$(date -u +%Y-%m-%dT%H%MZ).tar.age"
tar -cf - secrets .env | docker run --rm -i --network none -v "$recipients:/recipients:ro" --entrypoint age \
  "talent-reservoir/backup:${TALENT_RESERVOIR_TAG:-latest}" -R /recipients > "$out"
chmod 0600 "$out"
echo "Wrote $out"
