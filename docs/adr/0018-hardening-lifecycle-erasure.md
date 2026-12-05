# ADR 0018: Phase 11 hardening, file lifecycle and candidate erasure

- Status: Accepted
- Date: 2026-12-05

## Context

Phase 11 (doc 10) covers the file lifecycle (doc 03 §8), "erase candidate" (doc 06 §8), backups and restore (doc 09 §4), and the security items deferred from earlier reviews. This ADR records where the build differs from the docs, and what each deferred item became.

## Decision

### 1. File lifecycle (doc 03 §8)

- **Where the setting lives:** on a new **Admin → Storage** page, next to the usage report, and not under Admin → Settings.
  - Turning on purging, or making it purge more, needs step-up.
  - The Organization `PUT` therefore keeps the stored `fileLifecycle` value, so it cannot be used to skip the step-up.
- **Archive codec:**
  - zstd level 19 with long-distance matching (window 2^27) and a frame checksum, via **ZstdSharp.Port 0.9.1 (MIT, managed)**.
  - Every archive copy is read back, decompressed and checked against the file's SHA-256 before the hot copy is deleted.
  - A re-run after a crash finishes from the archive copy.
- **Transparent reads:** when a user opens an archived CV, the API decompresses it. This is not parsing in the sense of rule 1: the codec is ours, its output is size-capped, and the result must hash to the stored SHA-256 before a byte is served.
- **Sanitized PDFs** are archived at twice the originals' age, because they are compact and they are what people open.
- **Infected files** are purged 90 days after detection in either mode. Their alert rows stay.
- **Schedule:** one pass per organization from 02:00 in its time zone, once per local day, in 4-minute slices every 5 minutes. The state is kept on `organizations` (`file_lifecycle_run_on`, `file_lifecycle_last_run`), so no cross-org query is needed.
- **Re-received files:** if a purged file arrives again, its bytes come back (rehydrated). An archived file never gets a second hot copy.
- **Branding objects** (review Branding L7):
  - Upload sources leave quarantine once processed or rejected.
  - Clean PNGs that no active image uses are deleted 30 days after they were replaced.
  - The rows stay.

### 2. Erase candidate (doc 06 §8)

- **Endpoint:** `POST /api/admin/candidates/{id}/erase`, for Admins, with step-up and the candidate code typed back.
  - The reason is a **fixed list**, so the audit log never holds free text about a person.
  - A merged record returns 409. Erasing the surviving candidate also erases the duplicates merged into it.
- **What it deletes, in one transaction under the org lock:**
  - everything reachable from the candidate;
  - emails that carried only this person's CVs, and their copies from other mailboxes;
  - from an email that also carried someone else's CV, only this person's attachments (the email stays);
  - queued jobs and AI batch items, because a batch request holds CV text;
  - stored-file rows that no one else uses.
- **`erasure_log`** records candidate IDs and codes, file hashes, email IDs and email keys. **`erased_messages`** holds the SHA-256 of (mailbox, provider message id). The mail syncer skips those, because rule 6 keeps the emails in the source mailbox.
- **File bytes and the journal:**
  - The Worker deletes the file bytes (stage `erasure.files`). A hash that was received again after the erasure counts as a new submission and is kept.
  - It then appends one JSON line (IDs and hashes only) to the **erasure journal** (`TALENT_RESERVOIR_ERASURE_JOURNAL`, the Worker's `/journal` volume).
  - The journal lives outside the database because a restored database can be older than an erasure. Backups copy it.
- **After a restore:** `talent-reservoir apply-erasures --journal FILE|-` re-applies the union of the restored log and the journal, before the Worker starts. Then run `reindex`.

### 3. Backups and restore (doc 09 §4)

- **Encryption:** everything leaves the server encrypted with **age** (BSD-3-Clause) to public recipient keys. The private identity is kept off the server and is mounted only for a restore.
- **Target:** a local backup folder (`TALENT_RESERVOIR_BACKUP_DIR`) that the operator syncs to a NAS, Nextcloud or a disk. So no backup credentials live on the server.
- **Tools:** a `backup` compose service (profile `backup`) on the Postgres image adds age and **rclone** (MIT). It holds only the owner DB password and the Worker's S3 key.
- **File mirror:** Garage objects are content-addressed and immutable. The mirror therefore encrypts each new object once and removes objects that storage removed (purge, erasure). History comes from ZFS snapshots, so the mirror does not keep erased data alive longer than the snapshots do.
- **Restore test:** `restore-test.sh` restores the newest backup into a scratch compose project with fresh secrets. It then:
  - re-applies `erasure_log` plus the backed-up (and optional live) journal;
  - reindexes;
  - runs the new `verify-restore` CLI: per org, the index matches the live candidates, no erased candidate is back, and sampled PDFs hash correctly.
- **Dumps:** made with `--no-owner --no-privileges`. The restore re-runs the app-role grant script, which also restores `audit_log`'s append-only revoke. It skips the extension entries, which the bootstrap superuser created at init.

### 4. SearchBench and CI

- **SearchBench** is a gated integration test (`TALENT_RESERVOIR_SEARCH_BENCH=1`), not the `tools/SearchBench` console app doc 05 described. It measures through the real API pipeline (auth, antiforgery, scoping) in-process, against Testcontainers Meilisearch and Postgres. It asserts the doc 05 §1 targets. The LAN hop and Caddy are not in the measurement (about 1 ms on the LAN).
- **CI:**
  - every Action is pinned by commit SHA;
  - `pip-audit` is pinned;
  - Trivy scans the three images (fixable High or Critical fails the build) and the `deploy/` configuration;
  - Dependabot keeps Actions, NuGet, npm, uv and Docker pins current.

### 5. Deferred security items

| Item | Outcome |
|---|---|
| P1 L5: recovery codes stored as unsalted SHA-256 | HMAC-SHA256 with a server pepper. New secret `recovery_pepper` (API only); the API refuses to start without it outside Development. Codes issued before still redeem; they are marked by the missing `h1:` prefix. |
| P1 L1: schema owner is the Postgres superuser | The image superuser is now `talent_reservoir_bootstrap` (new secret `postgres_bootstrap_password`), used only by first-init scripts. `talent_reservoir_owner` is `NOSUPERUSER NOCREATEDB NOCREATEROLE` and owns the database and `public` schema; the extensions are created at init (all three are trusted). Integration tests initialise Postgres the same way, so a migration that needs superuser fails in CI. Existing installations: `scripts/upgrade-owner-role.sh`. There, the owner is the initdb role, which can never lose SUPERUSER, so a new NOSUPERUSER role takes over every object and the names are swapped (runbook, "Demote the owner role"). |
| L7 rest: per-service S3 keys | The API has its own Garage key (`s3_api_access_key`, `s3_api_secret_key`): **read** `cv-clean`, `cv-archive`, `media`; **write-only** `cv-quarantine` (branding uploads); nothing else. So even a compromised API cannot read an original attachment (rule 2) or change what the Worker stored. `migrate` imports the key and sets the grants (deny, then allow, on every run). Consequences: the API serves PDFs from `cv-clean` or the archive only (the extract stage now always puts a `cv-clean` copy of a sanitized PDF, even when the same bytes are known as an original), branding uploads are written without a prior existence check, and the storage health check treats "access denied" as "bucket present". |
| L7 rest: Meili search-only key for the API | Already done in Phase 7 (ADR 0013). |
| ADR 0005: S3-only listener in front of Garage | Not needed: since ADR 0010, Garage is no longer on `sandbox-extract`, so neither parsing process can reach it. On `backend`, its admin and RPC ports need their tokens. |
| Queue claims (found in Phase 10) | The mail-source and media claims now use a `MATERIALIZED` CTE like the pipeline queue, so a `LIMIT` subquery can no longer claim more rows than asked. The email outbox already claimed in a separate transaction. |
| P10 L3: unbounded social response bodies | Read with a hard cap even without a Content-Length (`HttpBodies.ReadBoundedAsync`). |
| P10 L4: single-use OAuth code reused on retry | The token bought with the code is saved, encrypted, before any further call. A retry continues from it. |
| ADR 0010 L5: no rescan of stored Clean verdicts | Accepted. Users only ever receive sanitized PDFs re-rendered by the extractor (rule 2), and originals are never served. A newer signature would protect no reader. Infected files found later still could not reach a user. |
| ADR 0010 L7: pdf.js hardening | Already satisfied: pdf.js 6 has no eval path, XFA is off, the viewer runs no PDF scripts, and the CSP has no `unsafe-eval`. |
| ADR 0010 M1 residual: one converter reading another's memory | Closed at the host: `kernel.yama.ptrace_scope = 2` (`deploy/sysctl/90-talent-reservoir.conf`), checked by `scripts/check-exposure.sh`. Every container drops all capabilities, so no process can ptrace, read `/proc/PID/mem` or use `process_vm_readv` on another. |

## Consequences

- New secrets: `recovery_pepper`, `postgres_bootstrap_password`, `s3_api_access_key`, `s3_api_secret_key`. `gen-secrets.sh` adds missing ones without touching existing ones. `secure-secrets.sh` sets their owners.
- New volume: the Worker's `journal` directory. It must be backed up with the database.
- New dependency: ZstdSharp.Port 0.9.1 (MIT). In the backup image: age (BSD-3-Clause) and rclone (MIT), from Debian packages.
- New CLI command: `verify-restore [--sample N]`.
