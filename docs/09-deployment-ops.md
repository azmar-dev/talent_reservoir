# 09 — Deployment & Operations

## 1. Host

- Proxmox VM on the on-premise server: Debian 13, 8 vCPU (more speeds up backlog extraction and OCR), 16 GB RAM, 100 GB system disk plus a separate ZFS-backed data disk (`compression=zstd`, native encryption on), mounted at `/srv/talent-reservoir`.
- Docker Engine plus the Compose plugin. Unattended security upgrades on. SSH key-only, from the admin VLAN or VPN.
- Firewall (on the VM, plus your network firewall if you have one): inbound 8080 only from the reverse proxy host (Caddy in the examples; any HTTPS proxy works, see docs/getting-started.md).
- **Docker bypasses the VM's INPUT chain for published ports.** Enforce the rules in the `DOCKER-USER` chain (Docker evaluates it first), and bind the API port to the VM's LAN IP (`TALENT_RESERVOIR_BIND_IP`), never `0.0.0.0`:
  - allow `tcp dport 8080` to the API only from the Caddy host IP; drop the rest;
  - drop all traffic from the `edge` subnet (`TALENT_RESERVOIR_EDGE_SUBNET`) to anything except the Caddy host (replies) — the API has **no internet egress**. Outbound email, LLM, mail and social calls all run in the Worker.
  - `deploy/scripts/firewall-docker-user.sh` installs these rules into its own chain under DOCKER-USER (idempotent; `deploy/systemd/talent-reservoir-firewall.service` re-applies them at boot after Docker). `deploy/scripts/check-exposure.sh` verifies that the edge network has no egress, that only the API publishes a port, and prints the inbound test to run from a non-Caddy LAN host.
- Egress allow-list: `graph.microsoft.com`, `login.microsoftonline.com`, `gmail.googleapis.com` and `oauth2.googleapis.com` (Gmail sources, if used; the admin's browser also reaches `accounts.google.com`, the server does not), the IMAP host of each IMAP source (TCP 993/143, ADR 0022), the LLM provider host(s), `graph.facebook.com`, `api.linkedin.com`, `www.linkedin.com`, ClamAV mirror (`database.clamav.net`), OS and package mirrors.

## 2. Compose services

See `deploy/docker-compose.yml`. `deploy/docker-compose.build.yml` adds the image builds from source, and `deploy/scripts/install.sh` runs the whole install. Networks:
- `edge`: Caddy ↔ api
- `backend`: api, worker, postgres, meilisearch, garage
- `sandbox-av` (`internal: true`): worker, clamd
- `sandbox-extract` (`internal: true`): worker and extractor only. The extractor cannot reach clamd, Garage or anything else (ADR 0005, ADR 0010).
- clamd reads `deploy/clamav/clamd.conf` (mounted read-only): scan and alert options per doc 03 §3, as adjusted in ADR 0010.
- `egress`: worker and `freshclam` only. `clamd` (which parses untrusted bytes) has no egress; a separate `freshclam` container from the same image updates the shared signature volume, which clamd mounts read-only and reloads (`SelfCheck`).
- `edge`: fixed subnet; not `internal` because Docker cannot publish ports from internal networks, so egress is blocked by DOCKER-USER rules instead (§1).
- The Postgres container gets only its own variables and secrets, not the app `.env`. Secrets live in `deploy/secrets/` (git-ignored), created by `deploy/scripts/gen-secrets.sh` and, in production, given per-service owners with no world-readable files by `deploy/scripts/secure-secrets.sh` (see `deploy/README.md`).
- Every container drops all capabilities (only the image init steps that must chown get a minimal set back), runs with a read-only root filesystem where the image allows it, and `clamd` runs as the unprivileged `clamav` user with memory and process limits.

Volumes under `/srv/talent-reservoir/{postgres,meili,garage,dpkeys,clamav,logs}`.

System email (doc 06 §1) is set by an admin on **Admin → System email** (Microsoft 365 or SMTP, secret stored encrypted; ADR 0029); only the Worker sends. `TALENT_RESERVOIR_EMAIL_TRANSPORT` = `smtp` | `none` with `TALENT_RESERVOIR_SMTP_HOST`/`PORT`/`SECURITY`/`FROM` only sets a server default without credentials (Mailpit in development, or a relay that trusts the host); `TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS` lists private SMTP hosts admins may enter (and `TALENT_RESERVOIR_LLM_PRIVATE_HOSTS` private AI provider servers, ADR 0030); `TALENT_RESERVOIR_EMAIL_SENDING=off` stops all system email from this server (restore tests, staging copies). Add the SMTP host or `graph.microsoft.com` and `login.microsoftonline.com` to the egress allow-list. Links in emails are built from `TALENT_RESERVOIR_PUBLIC_URL`, which must be set in production. Before sign-in, the login pages use the branding of the only organization; with several organizations, set `TALENT_RESERVOIR_PUBLIC_ORG` to the slug whose branding they should show (the local stack defaults it to `demo`). The local review stack (`docker-compose.dev.yml`) adds Mailpit to catch all email.

License (ADR 0023): the product is AGPL-3.0-or-later. Every page links to `TALENT_RESERVOIR_SOURCE_URL` (default: the project's home); a deployment running modified code must point it at that modified source. Each image carries `LICENSE` and `THIRD_PARTY_NOTICES.md` in `/licenses/`.

## 3. Caddy (existing reverse proxy)

```
cv.company.internal {
    tls internal            # or company cert
    @allowed remote_ip <office-lan-cidr> <wireguard-cidr>
    handle @allowed {
        reverse_proxy <vm-ip>:8080
    }
    respond 403
}
```

Request body limit: 30 MB (uploads only come via manual "Add CV" in the UI).

## 4. Backups

| What | How | Frequency | Retention |
|---|---|---|---|
| PostgreSQL | `pg_dump -Fc`, encrypted with `age`, to the backup folder (`TALENT_RESERVOIR_BACKUP_DIR`, synced to Nextcloud/NAS) | nightly + before each migration | 30 daily, 12 monthly |
| Garage objects (portable copy) | a mirror in the backup folder, one age-encrypted file per object; deletions follow storage | nightly | latest state (history: ZFS) |
| Erasure journal + Data Protection key ring | tar, encrypted with `age` | nightly | 30 daily, 12 monthly |
| Garage data | ZFS snapshots of `/srv/talent-reservoir/garage`, plus `zfs send` to the backup pool | nightly | 14 daily, 6 monthly |
| Secrets and `.env` | `scripts/backup-secrets.sh` (age) | on change | forever |
| Meilisearch | not backed up (rebuild with `talent-reservoir reindex`) | — | — |

After any restore, re-apply `erasure_log` (doc 06 §8) before the app goes live, so erased candidates stay erased.

As built (ADR 0018):
- `scripts/backup.sh` runs the `backup` compose service (profile `backup`, image `talent-reservoir/backup`: the Postgres image plus age and rclone).
- `scripts/zfs-snapshot.sh` handles the snapshots.
- `deploy/scripts/restore-test.sh` restores into a scratch stack on the same host or a scratch VM: its own compose project, data folder and secrets. It then re-applies erasures, reindexes and runs `verify-restore`.
- Run the restore test monthly (checklist in `docs/runbook.md`).

## 5. Monitoring

- `/health/ready` is polled by the existing monitoring (or Uptime Kuma).
- Serilog to Seq (optional container), with alerts on: a mail source failing for over 15 min, pipeline failures over 5 per hour, ClamAV signatures older than 24 h, the LLM budget at 80 %, disk at 80 %, and social token expiry within 7 days.
- Admin dashboard shows the same signals.

## 6. Releases

- GitHub Actions: build, test, image build (multi-stage, non-root), Trivy scan, push to a private registry (or `docker save` artifact).
- On the server: `deploy/scripts/deploy.sh` does pull, backup DB, `docker compose run --rm api migrate`, `docker compose up -d`, then a health check, with rollback to the previous tag on failure.
- Migrations are forward-only and must be backward compatible with the previous app version for one release.

## 7. Runbook topics (`docs/runbook.md`)

Add a mail source, rotate the Graph certificate, rotate the LLM key, reconnect Facebook or LinkedIn, retry a failed pipeline, reindex search, restore from backup (including re-applying `erasure_log`), handle an infected-file alert, erase a candidate on request (and how long the data stays in backups), and rebuild after host loss.
