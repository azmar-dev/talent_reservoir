#!/usr/bin/env bash
# Talent Reservoir backups (doc 09 §4, ADR 0018). Runs in the `backup` compose service (profile "backup").
#   backup                      database dump + configuration + file mirror, all encrypted with age to the recipients
#   restore-db FILE             decrypt a dump (identity in /identity) and restore it into an EMPTY database
#   restore-files               decrypt the file mirror into Garage (only objects that are missing)
#   list                        what the backup folder holds
# Everything is encrypted to the age recipients in /recipients (public keys); the identity (private key) is kept
# OFF the server and is only mounted for a restore. Logs name files and counts, never content.
set -euo pipefail

BACKUP=/backup
STAMP="$(date -u +%Y-%m-%dT%H%MZ)"
BUCKETS=(cv-quarantine cv-clean cv-archive media)
log() { printf '%s %s\n' "$(date -u +%H:%M:%S)" "$*"; }

pg_env() {
  export PGHOST="${PGHOST:-postgres}" PGDATABASE="${PGDATABASE:-talent_reservoir}" PGUSER="${PGUSER:-talent_reservoir_owner}"
  export PGPASSFILE=/tmp/pgpass
  umask 077
  printf '%s:5432:*:%s:%s\n' "$PGHOST" "$PGUSER" "$(cat /run/secrets/postgres_owner_password)" > "$PGPASSFILE"
}

s3_env() {
  : > /tmp/rclone.conf; export RCLONE_CONFIG=/tmp/rclone.conf   # all settings come from the environment
  export RCLONE_CONFIG_GARAGE_TYPE=s3 RCLONE_CONFIG_GARAGE_PROVIDER=Other RCLONE_CONFIG_GARAGE_REGION=garage
  export RCLONE_CONFIG_GARAGE_ENDPOINT="${TALENT_RESERVOIR_S3_ENDPOINT:-http://garage:3900}" RCLONE_CONFIG_GARAGE_FORCE_PATH_STYLE=true
  RCLONE_CONFIG_GARAGE_ACCESS_KEY_ID="$(cat /run/secrets/s3_access_key)"
  RCLONE_CONFIG_GARAGE_SECRET_ACCESS_KEY="$(cat /run/secrets/s3_secret_key)"
  export RCLONE_CONFIG_GARAGE_ACCESS_KEY_ID RCLONE_CONFIG_GARAGE_SECRET_ACCESS_KEY
}

recipients() {
  [[ -s /recipients ]] || { echo "No age recipients: set TALENT_RESERVOIR_BACKUP_RECIPIENTS (see the runbook)." >&2; exit 2; }
  echo /recipients
}

# Keep everything from the last 30 days, and the newest file of each of the last 12 months (doc 09 §4).
prune() {
  local dir="$1" keep_days=30 keep_months=12 cutoff month_cutoff f name day month
  cutoff="$(date -u -d "-${keep_days} days" +%Y-%m-%d)"
  month_cutoff="$(date -u -d "-${keep_months} months" +%Y-%m)"
  local -A newest_of_month=()
  shopt -s nullglob
  local files=("$dir"/*-20??-??-??T????Z.*.age)   # glob order is sorted: the last of a month wins
  for f in "${files[@]}"; do
    name="${f##*/}"; day="${name#*-}"; day="${day:0:10}"
    newest_of_month["${day:0:7}"]="$f"
  done
  for f in "${files[@]}"; do
    name="${f##*/}"; day="${name#*-}"; day="${day:0:10}"; month="${day:0:7}"
    [[ "$day" < "$cutoff" ]] || continue
    if [[ "${newest_of_month[$month]}" == "$f" && ! "$month" < "$month_cutoff" ]]; then continue; fi
    rm -f -- "$f"; log "pruned $name"
  done
}

backup_db() {
  pg_env
  mkdir -p "$BACKUP/postgres"
  local out="$BACKUP/postgres/talent_reservoir-$STAMP.dump.age"
  pg_dump -Fc --no-owner --no-privileges | age -R "$(recipients)" -o "$out.part"
  mv "$out.part" "$out"
  log "database: $(basename "$out") ($(stat -c %s "$out") bytes)"
  prune "$BACKUP/postgres"
}

backup_config() {
  mkdir -p "$BACKUP/config"
  local out="$BACKUP/config/config-$STAMP.tar.age"
  # The erasure journal goes in every backup: a restore re-applies it (doc 06 §8). The Data Protection key ring is
  # useless without its certificate, which is in deploy/secrets: those are backed up by root with
  # scripts/backup-secrets.sh on change (runbook), not here.
  tar -C / -cf - journal dpkeys | age -R "$(recipients)" -o "$out.part"
  mv "$out.part" "$out"
  [[ -s /journal/erasures.jsonl ]] && cp /journal/erasures.jsonl "$BACKUP/config/erasures-latest.jsonl.tmp" \
    && age -R "$(recipients)" -o "$BACKUP/config/erasures-latest.jsonl.age" "$BACKUP/config/erasures-latest.jsonl.tmp" \
    && rm -f "$BACKUP/config/erasures-latest.jsonl.tmp"
  log "configuration: $(basename "$out")"
  prune "$BACKUP/config"
}

# Objects are content-addressed and never change, so each is encrypted once. Objects deleted from storage (purge,
# erasure) are deleted from the mirror too: the mirror is the latest state; ZFS snapshots keep history (doc 09 §4).
backup_files() {
  s3_env
  local added=0 removed=0
  for bucket in "${BUCKETS[@]}"; do
    local dir="$BACKUP/files/$bucket"
    mkdir -p "$dir"
    rclone lsf -R --files-only "garage:$bucket" | sort > /tmp/remote.txt
    (cd "$dir" && find . -type f -name '*.age' | sed 's|^\./||; s|\.age$||' | sort) > /tmp/local.txt
    while IFS= read -r key; do
      mkdir -p "$dir/$(dirname "$key")"
      rclone cat "garage:$bucket/$key" | age -R "$(recipients)" -o "$dir/$key.age.part"
      mv "$dir/$key.age.part" "$dir/$key.age"
      added=$((added + 1))
    done < <(comm -23 /tmp/remote.txt /tmp/local.txt)
    while IFS= read -r key; do
      rm -f -- "$dir/$key.age"; removed=$((removed + 1))
    done < <(comm -13 /tmp/remote.txt /tmp/local.txt)
  done
  date -u +%Y-%m-%dT%H:%M:%SZ > "$BACKUP/files/.last-sync"
  log "files: $added added, $removed removed"
}

restore_db() {
  local file="${1:?usage: restore-db FILE (relative to the backup folder)}"
  [[ -s /identity ]] || { echo "Mount the age identity (private key) at /identity for a restore." >&2; exit 2; }
  pg_env
  local tables
  tables="$(psql -Atc "select count(*) from pg_tables where schemaname = 'public'")"
  [[ "$tables" == "0" ]] || { echo "The target database is not empty ($tables tables); restore only into a new one." >&2; exit 2; }
  age -d -i /identity -o /tmp/db.dump "$BACKUP/$file"
  # Extensions are created at database init by the superuser (ADR 0018); their entries would need ownership.
  pg_restore -l /tmp/db.dump | grep -v -E ' (EXTENSION|COMMENT) - ' > /tmp/db.list
  pg_restore --exit-on-error --no-owner --no-privileges -L /tmp/db.list -d "$PGDATABASE" /tmp/db.dump
  rm -f /tmp/db.dump
  log "database restored from $file"
}

restore_files() {
  [[ -s /identity ]] || { echo "Mount the age identity (private key) at /identity for a restore." >&2; exit 2; }
  s3_env
  local restored=0
  for bucket in "${BUCKETS[@]}"; do
    local dir="$BACKUP/files/$bucket"
    [[ -d "$dir" ]] || continue
    rclone lsf -R --files-only "garage:$bucket" | sort > /tmp/remote.txt
    (cd "$dir" && find . -type f -name '*.age' | sed 's|^\./||; s|\.age$||' | sort) > /tmp/local.txt
    while IFS= read -r key; do
      age -d -i /identity "$dir/$key.age" | rclone rcat "garage:$bucket/$key"
      restored=$((restored + 1))
    done < <(comm -13 /tmp/remote.txt /tmp/local.txt)
  done
  log "files restored: $restored"
}

case "${1:-}" in
  backup) backup_db; backup_config; backup_files; log "backup complete" ;;
  restore-db) shift; restore_db "$@" ;;
  restore-files) restore_files ;;
  list) find "$BACKUP" -maxdepth 2 -type f -not -path '*/files/*' | sort; echo "files mirror: $(find "$BACKUP/files" -type f -name '*.age' 2>/dev/null | wc -l) objects, last sync $(cat "$BACKUP/files/.last-sync" 2>/dev/null || echo never)" ;;
  *) sed -n '2,8p' "$0"; exit 2 ;;
esac
