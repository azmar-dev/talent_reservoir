#!/usr/bin/env bash
# Restore test (doc 09 §4, runbook "Monthly restore test"): restores the newest backup into a SCRATCH stack (its own
# compose project, data folder, networks and fresh secrets), re-applies erasures, rebuilds the search index and
# verifies it. The live stack is not touched. Exit code 0 = the backup restores and checks out.
#
#   deploy/scripts/restore-test.sh --identity ~/backup-identity.txt [--backup DIR] [--journal FILE] [--keep]
#
#   --identity  the age identity (private key) for the backups; never stored on the server
#   --backup    the backup folder (default TALENT_RESERVOIR_BACKUP_DIR)
#   --journal   also re-apply this erasure journal (e.g. the live one, newer than the backup)
#   --keep      leave the scratch stack running for a look (API on 127.0.0.1:8490); stop it with the printed command
set -euo pipefail
caller="$(pwd)"
cd "$(dirname "$0")/.."
deploy="$(pwd)"
set -a; source .env; set +a

identity="" backup="${TALENT_RESERVOIR_BACKUP_DIR:-/srv/talent-reservoir-backups}" journal="" keep=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --identity) identity="$2"; shift 2 ;;
    --backup) backup="$2"; backup_given=1; shift 2 ;;
    --journal) journal="$2"; shift 2 ;;
    --keep) keep=1; shift ;;
    *) sed -n '2,13p' "$0"; exit 2 ;;
  esac
done
abs() { [[ -z "$1" || "$1" = /* ]] && printf '%s' "$1" || printf '%s/%s' "$caller" "$1"; }   # paths as the caller typed them
identity="$(abs "$identity")"; journal="$(abs "$journal")"; [[ -z "${backup_given:-}" ]] || backup="$(abs "$backup")"
[[ -s "$identity" ]] || { echo "--identity: the age identity file is required." >&2; exit 2; }
[[ -z "$journal" || -f "$journal" ]] || { echo "--journal: no such file: $journal" >&2; exit 2; }
backup="$(realpath "$backup")"
dump="$(cd "$backup" && ls -1 postgres/*.dump.age 2>/dev/null | sort | tail -1)"
config="$(cd "$backup" && ls -1 config/config-*.tar.age 2>/dev/null | sort | tail -1)"
[[ -n "$dump" ]] || { echo "No database dump in $backup/postgres." >&2; exit 2; }
echo "Restoring $dump (and the file mirror) into a scratch stack."

tag="${TALENT_RESERVOIR_TAG:-latest}"
docker image inspect "talent-reservoir/backup:$tag" >/dev/null 2>&1 \
  || { echo "Image talent-reservoir/backup:$tag is missing (dev: scripts/dev-up.sh builds it)." >&2; exit 2; }
work="$(mktemp -d "${TMPDIR:-/tmp}/tr-restore-test.XXXXXX")"
chmod 0700 "$work"
project="talent-reservoir-restore-test"
mkdir -p "$work/deploy" "$work/data"/{postgres,meili,garage/meta,garage/data,clamav,dpkeys,journal}
cp -R docker-compose.yml garage.toml postgres-init "$work/deploy/"
[[ -f docker-compose.dev.yml ]] && cp docker-compose.dev.yml "$work/deploy/"
[[ -d clamav ]] && cp -R clamav "$work/deploy/"
mkdir -p "$work/deploy/scripts" && cp scripts/gen-secrets.sh "$work/deploy/scripts/"
grep -v -E '^TALENT_RESERVOIR_(DATA_DIR|API_PORT|BIND_IP|EDGE_SUBNET|MAILPIT_PORT|BACKUP_DIR|EMAIL_TRANSPORT|EMAIL_SENDING|SMTP_[A-Z_]*|GRAPH_MAIL_[A-Z_]*|PUBLIC_URL)=' .env > "$work/deploy/.env"
cat >> "$work/deploy/.env" <<ENV
TALENT_RESERVOIR_DATA_DIR=$work/data
TALENT_RESERVOIR_API_PORT=8490
TALENT_RESERVOIR_MAILPIT_PORT=8035
TALENT_RESERVOIR_BIND_IP=127.0.0.1
TALENT_RESERVOIR_EDGE_SUBNET=172.30.29.0/24
TALENT_RESERVOIR_BACKUP_DIR=$backup
# Never send the restored database's pending emails anywhere (review P11 L6), whatever the restored
# Admin → System email settings say (ADR 0029).
TALENT_RESERVOIR_EMAIL_TRANSPORT=none
TALENT_RESERVOIR_EMAIL_SENDING=off
TALENT_RESERVOIR_PUBLIC_URL=http://127.0.0.1:8490
ENV
(cd "$work/deploy" && scripts/gen-secrets.sh >/dev/null)
if [[ $EUID -eq 0 ]]; then cp scripts/secure-secrets.sh "$work/deploy/scripts/" && (cd "$work/deploy" && scripts/secure-secrets.sh >/dev/null); fi
# Reuse the live ClamAV signatures (read-only copy) so the scratch scanner starts without a download.
live_data="${TALENT_RESERVOIR_DATA_DIR:-/srv/talent-reservoir}"
[[ "$live_data" = /* ]] || live_data="$deploy/$live_data"
cp -R --reflink=auto "$live_data/clamav/." "$work/data/clamav/" 2>/dev/null || true
# Meilisearch runs as root without capabilities: its folder must belong to root. ClamAV's signature folder gets the
# owner of the live one (the image's clamav user).
clam_owner="$(stat -c %u:%g "$live_data/clamav" 2>/dev/null || echo 0:0)"
docker run --rm --user 0:0 --network none --entrypoint sh -v "$work/data:/d" "talent-reservoir/backup:$tag" \
  -c "chown -R 0:0 /d/meili && chown -R $clam_owner /d/clamav"
install -m 0444 "$identity" "$work/identity"   # readable by the container user, inside a 0700 folder

files=(-f docker-compose.yml)
[[ "${DOTNET_ENVIRONMENT:-}" == "Development" && -f docker-compose.dev.yml ]] && files+=(-f docker-compose.dev.yml)
# Compose prefers exported variables over .env: drop the live stack's settings (sourced above, or already in the
# caller's shell) so the scratch stack uses only its own .env (data folder, port, subnet).
scrub=()
while IFS= read -r v; do scrub+=(-u "$v"); done < <(compgen -e | grep -E '^(TALENT_RESERVOIR_|ASPNETCORE_|DOTNET_|COMPOSE_)')
dc() { (cd "$work/deploy" && env "${scrub[@]}" docker compose -p "$project" "${files[@]}" "$@"); }
cleanup() {
  rm -f "$work/identity" 2>/dev/null || true
  if [[ $keep == 1 ]]; then
    echo "Scratch stack kept. Stop it with: (cd $work/deploy && docker compose -p $project ${files[*]} down -v) && rm -rf $work"
    return
  fi
  rm -f "$work/identity" 2>/dev/null || true
  dc down -v --remove-orphans >/dev/null 2>&1 || true
  # Postgres and Garage files belong to container users: remove them with a throwaway container.
  docker run --rm --user 0:0 --entrypoint sh -v "$work:/w" "talent-reservoir/backup:$tag" -c 'rm -rf /w/data /w/deploy /w/identity /w/journal.jsonl' >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
backup_run() { dc run --rm -T -v "$work/identity:/identity:ro" backup "$@"; }
cli() { dc exec -T api dotnet TalentReservoir.Api.dll "$@"; }

echo "1/7 Database and storage start (empty)."
dc up -d --no-build --wait postgres garage meilisearch

echo "2/7 Database restore."
backup_run restore-db "$dump"
# pg_restore ran without privileges: put back the app role's grants, and audit_log's append-only revoke (doc 06 §7).
dc exec -T postgres sh /docker-entrypoint-initdb.d/10-app-role.sh >/dev/null

echo "3/7 Newer migrations (if any) and storage bootstrap."
dc run --rm -T migrate

echo "4/7 File restore."
backup_run restore-files

echo "5/7 Erasures re-applied (journal from the backup${journal:+ and $journal})."
journals="$work/journal.jsonl"
: > "$journals"
if [[ -n "$config" ]]; then
  docker run --rm -i --network none -v "$work/identity:/identity:ro" --entrypoint age "talent-reservoir/backup:$tag" -d -i /identity \
    < "$backup/$config" | tar -xOf - journal/erasures.jsonl >> "$journals" 2>/dev/null || true
fi
[[ -n "$journal" && -s "$journal" ]] && cat "$journal" >> "$journals"
# The private key is not needed after this point: it never stays on the server, even with --keep (review P11 L5).
rm -f "$work/identity"
dc up -d --no-build --wait api
cli apply-erasures --journal - < "$journals"

echo "6/7 Worker starts; search index rebuilt."
dc up -d --no-build worker
cli reindex

echo "7/7 Verification."
sleep 10   # let the Worker delete restored bytes of erased candidates (erasure.files) before the file sample
cli verify-restore --sample 50
echo "Restore test passed."
