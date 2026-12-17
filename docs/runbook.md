# Runbook

Day-to-day operations for the server administrator (doc 09 §7). Commands run in the `deploy/` folder on the VM.
`trcli` stands for the CLI inside the API container:

```bash
alias trcli='docker compose exec -T api dotnet TalentReservoir.Api.dll'
```

The CLI prints IDs and counts, never personal data. Every admin action in the web app is recorded in Admin → **Audit log**.

---

## Mail sources

**Add a mail source.** For Microsoft 365, follow `deploy/README-graph.md`: the app registration, the certificate and the Exchange scope that limits the app to the CV mailboxes. Then go to Admin → **Mail sources** → *Add*, fill in the form and click *Test connection*. A new source starts from the time it is added. To import older mail, use Admin → **Backlog** (doc 03 §9).

**Rotate the Graph certificate** (every 2 years, or at once if the key leaks):

1. Create a new certificate (`README-graph.md` §3) and upload its public part to the app registration. Keep the old one for now.
2. Admin → **Mail sources** → *Change credentials*: upload the new `.pfx`, then *Test connection*.
3. Delete the old certificate from the app registration.

Credentials are stored encrypted with Data Protection, never in files or logs.

**A source shows "failing".** Check the last error on the source card.
- 401 or 403: the credential expired, or the Exchange scope changed. Re-test, then change the credentials.
- Timeouts: check the Worker's egress (`scripts/check-exposure.sh`) and the egress allow-list (doc 09 §1).
- The source retries by itself with back-off. Nothing in the source mailbox is ever changed (rule 6).

## System email

**Set up or change** on Admin → **System email** (ADR 0029): Microsoft 365 (follow the in-app guide *Send system email with Microsoft 365*) or SMTP. Save (password and authenticator code), then *Send test email*. Credentials are stored encrypted in the database; none belong in `.env` or `deploy/secrets/`.

**Renew the Microsoft 365 client secret** (at most every 24 months): create a new secret on the app registration, paste it on Admin → System email, save, *Send test email*, then delete the old secret.

**Invitations do not arrive.** *Send test email* shows what the server answered. A 403 from Graph means the Exchange scope (`Application Mail.Send` for the sending mailbox) is missing or not yet applied (up to an hour). The Worker log names each failed message by id; `system_emails.last_error` holds the reason. Unsent messages expire after 24 hours: invite again once email works.

## AI provider

**Rotate the LLM key.** Admin → **AI** → edit the provider, paste the new key and save, then click *Test*. When the test passes, revoke the old key at the vendor.

**The budget runs out.** The pipeline pauses AI steps and keeps everything else running. When the budget resets or is raised, they continue. Nothing is lost.

## Social publishing

**Reconnect Facebook or LinkedIn** when the token is about to expire or has been revoked. The dashboard warns 7 days ahead. Go to Admin → **Social** → *Connect* and sign in again with an account that manages the Page. Posts that were waiting continue. App review and tokens are covered in `deploy/README-social.md`.

## Pipeline

**Retry a failed step.** Admin → **Pipeline** → *Failed steps*. The table there maps each "last error" to its cause.
1. Fix the cause.
2. Click *Retry*, or *Retry all*. Every stage is idempotent (rule 10), so a retry never processes anything twice.

**ClamAV or extractor down.** `scripts/dev-status.sh` (dev) or `docker compose ps` shows which container is unhealthy. Look at its logs with `docker compose logs --tail 100 clamd` (or `extractor`).
- ClamAV downloads signatures on its first start. It can take several minutes before clamd turns healthy.
- Attachments wait in quarantine until the scanner is back.

**An infected-file alert.** Admin → **Pipeline** → *Infected files*. The file stays in quarantine: it is never parsed, shown or downloaded.
1. Look at the source email and when it arrived.
2. Tell the security team if the sender should be blocked.
3. Click *Acknowledge*.

The bytes are purged 90 days after detection. The alert row stays.

## Search

**Reindex** (after a restore, after a Meilisearch volume loss, or when results look wrong):

```bash
trcli reindex
```

The Worker builds a new index and swaps it in, so search keeps working during the rebuild. It takes under 10 minutes at 100k candidates (doc 05 §1). Postgres is the source of truth (rule 11). The Meilisearch volume is not backed up.

## Candidates

**Erase a candidate on request.** Admin, on the candidate's page: *Erase*. It needs the reason, the candidate code typed back, and re-authentication. Doc 06 §8 lists what is deleted.
- The audit log keeps the candidate code, the reason, who erased it and when. It keeps no personal data.
- The Worker deletes the file bytes within seconds and adds a line to the erasure journal (`$DATA_DIR/journal/erasures.jsonl`).
- **Backups:** copies taken before the erasure hold the data until they age out. Database dumps are kept 12 months; ZFS snapshots 6 months. Tell the person this when you confirm the erasure.
- A restore re-applies every erasure (see the restore steps below), so an erased person never comes back.

**Missing files** ("file not available" on a CV):
- *Purged* means the storage policy removed the file (Admin → **Storage**). That is expected.
- Anything else means the bytes are missing from Garage. Restore that bucket from the file mirror: `docker compose run --rm -v ~/backup-identity.txt:/identity:ro backup restore-files` copies only missing objects back. Then run `trcli verify-restore --sample 200`.

**Worker warning "… CV objects have no stored_files row; … none were deleted."** The nightly orphan sweep found more unexplained files than failed stages could leave behind. Usually the database was restored from an older dump than the files. Re-apply erasures and check the restore (`trcli verify-restore`). The sweep deletes nothing until the numbers look normal again.

---

## Backups

What is backed up (doc 09 §4):

| What | How | Where |
|---|---|---|
| Database | `pg_dump -Fc`, encrypted with age | `$BACKUP_DIR/postgres/`. Kept: 30 daily and 12 monthly |
| Erasure journal + Data Protection key ring | tar, encrypted with age | `$BACKUP_DIR/config/`. Same retention |
| Files (all 6 buckets) | one age file per object (content-addressed, so each object is encrypted once). Objects that were purged or erased move to `files/.removed/<date>/` and are deleted after 30 days | `$BACKUP_DIR/files/` |
| Garage data | ZFS snapshots (`scripts/zfs-snapshot.sh`), optionally `zfs send` to a backup pool | 14 daily, 6 monthly |
| `deploy/secrets` and `.env` | `scripts/backup-secrets.sh` (root), encrypted with age | `$BACKUP_DIR/secrets/`. Run it on every change; kept forever |
| Meilisearch | not backed up: rebuilt with `reindex` | — |

`$BACKUP_DIR` (`TALENT_RESERVOIR_BACKUP_DIR`, default `/srv/talent-reservoir-backups`) is a local folder. Sync it off the server, for example to a NAS, Nextcloud or a USB disk. Everything in it is encrypted, so the sync target never sees plain data.

### Backups: first setup

1. On an **admin workstation, not the server**, create the age key pair:
   ```bash
   age-keygen -o backup-identity.txt      # private: keep offline (password manager + a printed copy in the safe)
   ```
   It prints the public key (`age1…`). Create a second key for a second person, so that losing one key is not a disaster.
2. On the server, put the public keys, one per line, in `deploy/backup-recipients.txt`. Or set `TALENT_RESERVOIR_BACKUP_RECIPIENTS` to its path. Set `TALENT_RESERVOIR_BACKUP_DIR` in `.env`.
3. Build or pull the backup image (`talent-reservoir/backup`). Then run `scripts/backup.sh` once by hand and check `$BACKUP_DIR`.
4. Schedule it nightly, after the 02:00 file lifecycle pass. For example, in root's crontab:
   ```
   30 3 * * *  /opt/talent-reservoir/deploy/scripts/backup.sh >> /var/log/talent-reservoir-backup.log 2>&1
   ```
   Schedule `scripts/zfs-snapshot.sh <dataset> [<target>]` the same way where the ZFS datasets live.
5. Run `scripts/backup-secrets.sh` as root now, and again after every secret or `.env` change.
6. Run the restore test (below) the same week.

**Before every upgrade**, run `scripts/backup.sh`.

**"N of M mirrored objects are no longer anywhere in storage."** The backup exits 3. It has saved the new objects, but it refuses to remove more than 5% of a bucket's mirror in one run. Files moved by the lifecycle archive do not count.
1. Check that the data disk is mounted (`df $DATA_DIR`) and that Garage shows its objects. Do not "fix" this by forcing.
2. Only when the removal is expected (a large purge that the storage policy started), run it once with `TALENT_RESERVOIR_BACKUP_FORCE_PRUNE=1 scripts/backup.sh`.
3. Removed objects stay in `files/.removed/` for 30 days either way.

### Monthly restore test

```bash
scripts/restore-test.sh --identity ~/backup-identity.txt [--journal $DATA_DIR/journal/erasures.jsonl]
```

The script restores the newest backup into a **scratch stack**. That stack has its own compose project, data folder, networks and freshly generated secrets, and its API is on 127.0.0.1:8490. The live stack is not touched. The script then:
1. restores the database and the files;
2. runs pending migrations;
3. re-applies erasures from the backup's journal, plus `--journal` if given;
4. rebuilds the search index;
5. runs `verify-restore`: per organization, the index holds exactly the live candidates, no erased candidate is back, and 50 sampled CV PDFs open with the right hash.

It exits 0 when everything checks out. Add `--keep` to look around in the scratch stack. Log the date and result in the operations log.

The scratch stack has new Data Protection keys. Stored third-party tokens (Graph, AI, social) therefore do not decrypt there, which is expected. A real restore restores the key ring and secrets too.

### Restore from backup (real incident)

1. Stop the app: `docker compose stop api worker`.
2. Restore `deploy/secrets` and `.env` from `$BACKUP_DIR/secrets/` if the server was lost:
   ```bash
   age -d -i ~/backup-identity.txt secrets-….tar.age | tar -x
   ```
   Then run `scripts/secure-secrets.sh` as root.
3. Restore the Data Protection key ring: decrypt `config/config-….tar.age` and copy `dpkeys/` to `$DATA_DIR/dpkeys/`, owned by 10001. Keep the `journal/erasures.jsonl` it contains.
4. Database: move the old `$DATA_DIR/postgres` aside, then `docker compose up -d postgres`. A fresh, empty database initialises. Then:
   ```bash
   docker compose run --rm -v ~/backup-identity.txt:/identity:ro backup restore-db postgres/talent_reservoir-<stamp>.dump.age
   docker compose exec -T postgres sh /docker-entrypoint-initdb.d/10-app-role.sh   # grants, audit_log append-only
   docker compose run --rm migrate
   ```
5. Files: if Garage's data is intact or comes back from a ZFS snapshot, skip this step. Otherwise:
   ```bash
   docker compose run --rm -v ~/backup-identity.txt:/identity:ro backup restore-files
   ```
6. **Re-apply erasures before anyone uses the app.** Use the union of the restored `erasure_log`, the journal from the backup, and the live journal if it survived:
   ```bash
   docker compose up -d api
   cat journal-from-backup.jsonl $DATA_DIR/journal/erasures.jsonl 2>/dev/null | trcli apply-erasures --journal -
   ```
7. `docker compose up -d worker`, then `trcli reindex`, then `trcli verify-restore --sample 200`.
8. Mail sources resume from their stored cursors. Mail that arrived during the outage is imported normally, and erased people's emails are skipped.

## Rebuild after host loss

1. Build a new VM (doc 09 §1): Debian, Docker, the ZFS data disk, and `sysctl/90-talent-reservoir.conf`.
2. Copy `deploy/` from git at the release tag. Restore `secrets/` and `.env` (Restore, step 2).
3. Run the firewall script and install the systemd unit (`deploy/README.md`, production steps 4 and 7). Then run `check-exposure.sh`.
4. If the ZFS backup pool survived, `zfs receive` the Garage dataset. Otherwise use the file mirror.
5. Follow *Restore from backup*, steps 3–8.

---

## Upgrade notes

### From pre-release builds (installs made before version 0.1)

New installs skip this section.

New secrets: `recovery_pepper`, `postgres_bootstrap_password`, `s3_api_access_key` and `s3_api_secret_key`.
1. Run `scripts/gen-secrets.sh`. It only adds missing files.
2. Run `scripts/secure-secrets.sh` as root.

New volume: create `$DATA_DIR/journal`, owned by 10001:10001.

**Demote the owner role** (existing installations only; new ones are created this way).

On older installs, `talent_reservoir_owner` is the role initdb created, and Postgres never lets that role lose SUPERUSER. So the script moves ownership instead:
- a new NOSUPERUSER role takes over the database, the schema and every object in it;
- the names are swapped, so the old role becomes `talent_reservoir_bootstrap`.

After pulling the new images and running `gen-secrets.sh`:

```bash
scripts/backup.sh                       # first
docker compose up -d postgres           # mounts the new postgres_bootstrap_password secret
scripts/upgrade-owner-role.sh           # idempotent; checks the result and says "Nothing to do" on a second run
docker compose up -d
```

`migrate` imports the API's new storage key and sets its bucket grants on start. Garage keeps the Worker's key unchanged.

2FA recovery codes issued before this release keep working. Users who regenerate their codes get the peppered form.

Install `sysctl/90-talent-reservoir.conf` (`deploy/README.md`, production step 7), then run `scripts/check-exposure.sh`.
