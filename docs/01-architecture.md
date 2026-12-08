# 01 — Architecture

## 1. Context

- About 8 internal users (HR, management). Access only via LAN or WireGuard VPN, never exposed to the internet.
- Host: an on-premise server (Proxmox VM). Plenty of CPU and RAM, **no usable GPU**.
- Inbound CVs arrive by email to 2+ mailboxes (Exchange Online today; Gmail or IMAP later).
- Initial backlog of a few thousand historical CV emails with **no Job IDs** in the subjects.
- Product ambition: may become a multi-tenant SaaS later, so keep the boundaries clean and `org_id` everywhere.

## 2. Components

```
                    ┌──────────────── Office LAN / WireGuard ────────────────┐
 Browser ──HTTPS──► Caddy (existing) ──► talent-reservoir-api (ASP.NET Core + React SPA)
                                              │        │           │
                                              │        │           └─► Meilisearch (search queries, proxied)
                                              ▼        ▼
                                         PostgreSQL   Garage S3 (quarantine / clean / archive / media)
                                              ▲        ▲
 Exchange Online (Graph) ◄──poll── talent-reservoir-worker ──────┘
 Gmail API / IMAP       ◄──poll──      │  │  │
                                       │  │  └──► LLM API (Gemini / OpenAI-compatible)  [egress]
                                       │  └─────► clamd (ClamAV)                         [internal]
                                       └────────► extractor (Python, NO egress)          [internal]
 Facebook Graph / LinkedIn API ◄── talent-reservoir-worker (publisher)                              [egress]
```

| Service | Role | Network |
|---|---|---|
| `talent-reservoir-api` | HTTP API, auth, serves SPA, search proxy, admin actions. **No internet egress.** | `edge`, `backend` |
| `talent-reservoir-worker` | Mail polling, pipeline stages, outbox → Meili, archiving, social publishing, scheduled jobs | `backend`, `sandbox-av`, `sandbox-extract`, `egress` |
| `extractor` | Converts untrusted files to sanitized PDF and text, plus OCR | `sandbox-extract` (internal: true) |
| `clamd` | Malware scanning. No egress. Runs as `clamav`. | `sandbox-av` (internal: true) |
| `freshclam` | ClamAV signature updates into the volume clamd reads | `egress` |
| `postgres` | System of record | `backend` |
| `meilisearch` | Search index | `backend` |
| `garage` | Object storage | `backend` (the extractor gets bytes from the worker, not from Garage: ADR 0010) |

## 3. Pipeline (state machine per attachment)

```
Discovered → Downloaded(quarantine) → TypeChecked → Scanned ──infected──► Quarantined (terminal)
                                                     │
                                                     ▼
                                              Extracted (sanitized PDF + text → cv-clean)
                                                     │
                                                     ▼
                                              Deduplicated ──duplicate file──► Linked (new Application only)
                                                     │
                                                     ▼
                                              Parsed (LLM extraction → candidate profile)
                                                     │
                                                     ▼
                                              Scored (per job application)
                                                     │
                                                     ▼
                                              Indexed (outbox → Meilisearch)
```

- Each transition is a row in `pipeline_jobs` (doc 02). Workers claim with `SKIP LOCKED`, retry with exponential backoff (max 6), and send failures to `Failed` with an error stored. Failures are visible in the admin UI with a retry button.
- Stage concurrency is configurable. Defaults: download 4, scan 4, extract 2 (CPU- and memory-bound; the extractor has 1.5 GB, ADR 0010), LLM 2 (bounded by provider rate limits), index 1 (batched).
- As built (Phase 4, ADR 0010): job kinds `message.attachments`, `attachment.fetch`, `attachment.scan`, `attachment.extract`; attachment states `Pending → Downloaded → Scanned → Extracted`, terminal `Rejected`, `Infected` (doc's "Quarantined") and `Failed`. Phase 5 (ADR 0011) adds `attachment.resolve` (`Extracted → Resolved`: candidate and application) and `document.llm_extract` (once per new document; waits while no AI provider is configured). Phase 6 (ADR 0012) adds `candidate.profile` (profile rows from the primary CV), `application.score` (job fit), `job.rescore` (after a rubric change) and `llm.provider_test` (Admin → AI "Test"); only the Worker calls providers. Phase 7 (ADR 0013) adds `search.reindex` (Admin → Pipeline "Rebuild index", one org) and `search.rebuild_all` (the `reindex` CLI); the Worker's `SearchIndexerService` drains `search_outbox` into Meilisearch every 500 ms, and the API holds only a search-only Meili key. Phase 9 (ADR 0015) adds `application.attribute` (AI job attribution for historical mail). Backlog-priority jobs of the file and AI kinds are claimed only while the org's backlog import is Running. The Worker's `LlmBatchService` submits and polls Gemini batches for backlog LLM work when a provider is in batch mode.

## 4. Key design decisions

1. **One process for API, one for Worker.** It's simple, and the worker can be scaled or restarted independently.
2. **Postgres queue rather than a broker.** Volume is small (thousands per year), and it means one fewer moving part to back up and secure.
3. **Meilisearch for search, Postgres for truth.** Postgres full-text search can't reliably hit the latency target with typo tolerance and facet counts. Meili does that at sub-50 ms.
4. **Python extractor sidecar.** It has the best document tooling, and isolating the parsing of untrusted files in its own container is the main security boundary.
5. **Hosted LLM, provider-agnostic.** There's no GPU. Every provider is configured with a data policy that controls redaction (doc 04).
6. **Content-addressed storage.** Object key = `org/<org_id>/sha256/<first2>/<sha256>`. Dedup is automatic within an org, orgs never share bytes, and archiving and restore are deterministic.
7. **Candidate ≠ Document ≠ Application.** A person (Candidate) can have many CV versions (Documents) and many submissions to jobs (Applications). This is the core of "no re-categorizing duplicates".

## 5. Cross-cutting

- **Multi-tenancy:** `org_id uuid not null` on all business tables, with an EF global query filter fed by a scoped `ITenantContext`: from the user's org in the API, and from each queue row's `org_id` in the Worker. If no tenant is set, the query fails (fail closed). Cross-org access is limited to allow-listed system jobs (ADR 0002). Meili documents carry `org_id`, and every search is filtered by it server-side.
- **Time:** store `timestamptz` in UTC and display in the user's time zone (falls back to the org default).
- **IDs:** UUIDv7 primary keys (time-ordered, good for B-trees). Human-facing codes are separate (Job code `JOB-2026-0042-K`, Candidate code `C-000123`).
- **Egress:** only the Worker (and `freshclam`) reach the internet. API actions that need an outbound call (system email, test connection, OAuth code exchange, rubric suggestion, on-demand scoring) are queued for the Worker; the SPA polls for the result (ADR 0003).
- **Config:** `appsettings.json` for non-secret defaults, environment variables or Docker secrets for secrets. Runtime-editable settings (mail sources, LLM provider, archive age) live in the DB, editable by admins.
- **Observability:** Serilog JSON to stdout plus optional Seq. `/health/live` and `/health/ready` cover DB, Meili, S3, clamd, extractor and LLM reachability; clamd, extractor and LLM are probed by the Worker and read from `service_health` (ADR 0004). Dashboard counters per pipeline stage.
