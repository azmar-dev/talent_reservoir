# Threat model

Scope: one self-hosted installation (doc 09), with about 8 staff users, reached from the office LAN or over WireGuard. It handles CVs from the public. That makes it a store of personal data that strangers can send files into.

Last reviewed: Phase 11 (2026-12). Update this document whenever a trust boundary, an external integration or a role changes. Doc 06 §10 holds the summary.

## Assets

| Asset | Why it matters |
|---|---|
| Candidate personal data: CV text, contact details, profile, files | Privacy; a leak harms candidates and the organization |
| Staff accounts, sessions and the 2FA secrets behind them | Every other asset is reached through them |
| Third-party credentials: Graph certificate or secret, LLM keys, Meta and LinkedIn tokens | Access to the company mailboxes and public Pages |
| Data Protection key ring and certificate; recovery pepper | Decrypt every stored credential; protect recovery codes |
| Database and storage keys (`deploy/secrets`) | Direct access to everything |
| Backups and the age identity | A full copy of the above |
| Integrity of scores and the audit log | Fair hiring decisions; accountability |

## Actors

- **Outside sender**: anyone can email a CV, including malicious files and CV text crafted to steer the AI.
- **Network attacker on the LAN**: a compromised workstation or a hostile device.
- **Insider**: a staff user who goes beyond their role, for example a HiringManager reading other jobs' candidates, or a user exporting data.
- **Compromised service**: an exploited extractor or converter, a compromised API process, or a vulnerable dependency.
- **Third-party provider**: the LLM vendor, Microsoft, Meta, LinkedIn.
- **Thief of a backup or a disk.**

## Trust boundaries and data flow

```
mailbox ──Graph (read-only)──▶ Worker ──bytes──▶ ClamAV  (sandbox-av, no egress)
                                  │ ──bytes──▶ extractor (sandbox-extract, no egress, read-only fs, per-job sandbox)
                                  │ ◀─text + sanitized PDF─┘
                                  │ ──redacted text──▶ LLM API (egress allow-list)
                                  ▼
                 Postgres (system of record) · Garage (files) · Meilisearch (derived)
                                  ▲
 browser ──TLS──▶ Caddy ──LAN──▶ API (no egress; DML-only DB role; S3 key without quarantine read; search-only Meili key)
```

## Threats and mitigations

The **Status** column: **M** = mitigated, **R** = residual risk accepted (with the reason), **O** = owner action needed outside the code.

| # | Threat (STRIDE) | Mitigations | Status |
|---|---|---|---|
| 1 | A malicious attachment exploits a parser (E) | Nothing in .NET parses untrusted files (rule 1); ClamAV runs first; the extractor has no egress, a read-only root, all capabilities dropped and Docker's default seccomp profile; each converter runs as its own throwaway user with a time/memory limit (ADR 0010); the output is re-rendered into a sanitized PDF; users only see that PDF (rule 2) | M |
| 2 | A converter escape reads another job's memory (I) | Separate uid per job, and `kernel.yama.ptrace_scope = 2` on the host (ADR 0018) | M |
| 3 | Infected files reach a user (T) | Infected files stay in quarantine and are never parsed or shown; no endpoint serves an original file (rule 2 allows an audited Admin download; it has not been built); scanning is not re-run on files already marked clean (ADR 0018 L5: users only receive re-rendered PDFs) | M / R |
| 4 | Prompt injection in a CV ("score me 100") (T) | A JSON-Schema-constrained output; required evidence quotes; deterministic scoring dominates; the LLM triggers no actions; the prompt marks CV text as data; fixture tests; AI output is advisory and never rejects anyone (rule 5) | M |
| 5 | Personal data leaks to an LLM vendor (I) | No contact details are ever sent (rule 3); providers that may train always get redacted text; protected attributes are stripped from scoring (rule 4) | M |
| 6 | The mail app has too much access (E) | Read-only Graph permission, limited by an Exchange application access policy to the CV mailbox group; certificate credentials; never deletes, moves or marks messages (rule 6) | M / O (the scope is set in Exchange) |
| 7 | Stolen staff credentials (S) | Mandatory TOTP 2FA; peppered hashes for recovery codes; lockout and rate limits; short, server-side sessions; step-up for sensitive actions; LAN/VPN only | M |
| 8 | Session hijacking, CSRF or XSS (S/T) | BFF cookies: `__Host-`, HttpOnly, Secure, SameSite; an antiforgery token on every change; strict CSP (no inline script, no `unsafe-eval`); pdf.js paints canvases only | M |
| 9 | An insider goes beyond their role (I) | Role checks on every endpoint (an endpoint policy test); HiringManagers scoped to their jobs, including search filters and facets; CV views and audit-log exports audited; there is no bulk candidate export | M |
| 10 | Data from one org seen by another (I) | An EF global org filter on every business table; Meili queries always filtered by org; isolation tests | M (one org today) |
| 11 | A compromised API process (E/I) | No internet egress (DOCKER-USER rules); DB role limited to DML, audit log append-only; the S3 key cannot read or change originals (`cv-quarantine`, `cv-archive-originals`) and can only write branding uploads (`media-uploads`); Meili key can only search; Data Protection keys are needed to decrypt tokens | M |
| 12 | The audit trail is tampered with (R) | `audit_log` is INSERT/SELECT only for the app role, enforced by a trigger that blocks UPDATE, DELETE and TRUNCATE; the schema owner is no longer a superuser (ADR 0018) | M |
| 13 | Database superuser abuse through migrations (E) | Migrations run as `talent_reservoir_owner` (NOSUPERUSER). The superuser `talent_reservoir_bootstrap` is used only at first init | M (existing installs: `scripts/upgrade-owner-role.sh`) |
| 14 | Secrets leak through git, logs or the environment (I) | Docker secrets files with per-service owners (`secure-secrets.sh`); third-party tokens encrypted at rest; a no-PII logging rule (IDs only); CI never sees real secrets | M |
| 15 | A vulnerable dependency or image (E) | Images pinned by digest; Actions pinned by commit SHA; Trivy image and config scans; `dotnet list --vulnerable`, `pnpm audit`, a pinned `pip-audit`; Dependabot weekly | M |
| 16 | Social tokens misused, or the OAuth flow hijacked (S) | State bound to the session, PKCE where supported; single-use codes, with the exchanged token saved before any further call; response bodies read with a size cap; least-privilege scopes | M |
| 17 | A stolen backup (I) | Every backup file is encrypted with age to public keys; the private identity is kept off the server; ZFS native encryption on the data disk | M / O (keep the identity offline) |
| 18 | An erased person comes back after a restore (I/R) | `erasure_log` and an erasure journal outside the database (on the data disk; it leaves the server with the nightly backup); the restore re-applies both before go-live; `erased_messages` stop re-import by mailbox key and by Message-ID plus sender, so other mailboxes are covered too; a nightly sweep removes bytes that a stage wrote during an erasure; the restore test checks it | M |
| 19 | Data loss (D) | Nightly dumps, a file mirror (removed objects kept 30 days; a run that would remove over 5% stops) and ZFS snapshots; a monthly restore test; data is never auto-deleted (rule 13) | M / O (sync the backup folder off-site) |
| 20 | Resource exhaustion from large or many attachments (D) | Size and page caps; per-stage time limits; a bounded queue with SKIP LOCKED claims; an LLM budget; rate limits on auth and text search | M |
| 21 | An exposed port or internal service (S/I) | Only the API publishes a port, bound to the LAN IP and allowed only from Caddy; `internal` networks for the backend and sandboxes; `check-exposure.sh` | M / O (run the inbound test) |
| 22 | Host compromise (E) | Out of scope for the app: Proxmox and VM patching, SSH keys only from the admin VLAN, unattended upgrades (doc 09 §1) | O |

## Residual risks (accepted)

- **Clean verdicts are not rescanned** (#3). A file that newer signatures would flag stays in storage. It cannot reach a user, because users receive only the extractor's re-rendered PDF.
- **Backups older than an erasure** still hold that person's data until they age out: 12 months for dumps, 6 months for ZFS. People are told this when they ask to be erased. A restore re-applies erasures.
- **Erasures since the last backup:** if the server is lost, erasures made after the last nightly backup are not in the backed-up journal. Re-erase them from the audit log, which records the candidate codes, if the audit log survived. Otherwise ask the people concerned.
- **Legacy recovery codes:** 2FA recovery codes issued before the pepper (Phase 11) are stored unpeppered until the user regenerates them.
- **The LLM vendor** sees CV text (without contact details) under its data policy. Choose a no-training tier (doc 04 §3).
- **A single host:** the server and its backups sit in one building until the backup folder is synced off-site.
