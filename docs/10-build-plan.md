# 10 — Phased Build Plan

> **History.** This is the plan the product was built by, kept as a record of scope and acceptance criteria. Phases are not releases. To install or use the product, see [getting-started.md](getting-started.md).

Work strictly in order. Each phase ends with its acceptance criteria passing, a short summary of what changed, and a commit. Ask before starting the next phase if anything in the specs had to change.

---

## Phase 0 — Scaffolding & infrastructure
**Read:** CLAUDE.md, 01, 09
- Create the solution and projects per the repo layout. Central package management (`Directory.Packages.props`), nullable on, warnings as errors in Domain and Application.
- `deploy/docker-compose.yml` with all services, networks, volumes and health checks. A dev override that exposes ports locally.
- Extractor skeleton (FastAPI `/health`, Dockerfile with LibreOffice and Tesseract, non-root).
- Web skeleton (Vite + React + TanStack Router + Tailwind + shadcn), served by the API in production builds.
- Serilog, health endpoints, OpenAPI, GitHub Actions CI (build + test all three stacks).
- UUIDv7 generator, `org_id` global filter infrastructure, `IClock`.

**Accept:** `docker compose up` brings everything to healthy. CI is green. `/health/ready` reports all dependencies.

## Phase 1 — Auth & users
**Read:** 06, 02 (identity tables)
- Identity with email usernames, invite flow, password policy, mandatory TOTP enrolment, recovery codes, lockout, rate limits.
- Cookie BFF, antiforgery, session table plus revoke, step-up re-auth.
- Profile and security page: email change (two-sided notifications), password change, 2FA re-enrol, sessions.
- Roles plus policies, the architecture test that every endpoint has a policy, audit log.
- Setup: `talent-reservoir init-org --name --slug --time-zone --phone-region` creates the first organization with its settings; `talent-reservoir create-admin --org --email` prints a one-time invite link. Admin → Organization page edits branding, careers email and job code prefix.
- `IEmailSender` (Graph sendMail and SMTP).

**Accept:** e2e: invite → set password → enrol TOTP → login → change email (confirm) → logout others. Lockout works. Unauthorized endpoints return 401/403. Audit rows exist.

## Phase 2 — Jobs
**Read:** 02 (jobs), 04 §6 (rubric)
- Job CRUD, status lifecycle, Job code generator with check character, regex matcher (exhaustive unit tests with real-world subject variants: `RE: FW: job-2026-42 accountant`, `[JOB 2026 0042 K]`, `JOB-2026-0042 Accountant` (the "A" must not be read as a check character), Arabic text around the code, and so on).
- Rubric builder UI and validation. Legacy job type.

**Accept:** codes are unique and validate. The matcher passes ≥ 40 test subjects. The rubric round-trips.

## Phase 3 — Mail sources (Graph first)
**Read:** 03 §1, 02 (mail)
- `IMailSource` plus `GraphMailSource` (delta sync, attachments incl. large and itemAttachment, throttling).
- Admin UI to add, test and enable sources, with encrypted config.
- `MailPollingService`, `mail_messages` persistence, cross-source dedup by `internet_message_id`, live job matching.
- `deploy/README-graph.md` with the app registration and RBAC for Applications PowerShell.
- Stubs: `GmailMailSource`, `ImapMailSource` (implemented in Phase 12).

**Accept:** against a test M365 mailbox: new emails appear within 2 min, re-runs create no duplicates, and the delta state persists across restarts. Integration tests use a fake Graph server (WireMock.Net).

## Phase 4 — Threat pipeline & extraction
**Read:** 03 §2–4, 06 §9–10
- `pipeline_jobs` queue with SKIP LOCKED, retries, stage workers and concurrency settings.
- Streaming download to quarantine with SHA-256, magic-byte detection, allow-list, size limits.
- ClamAV scan (clamd INSTREAM) with infected handling and alerts.
- Extractor: DOC/DOCX/RTF/ODT/PDF/images/TXT → text, sanitized re-rendered PDF, OCR fallback, timeouts, normalized text, simhash input.
- Store the sanitized PDF in `cv-clean` and create `cv_documents`.

**Accept:** EICAR is detected and never reaches the extractor. A DOCM is rejected. A scanned-image PDF gets OCR text. The sanitized PDF contains no JS or attachments (test with a crafted PDF). The extractor container has no internet (test).

## Phase 5 — Dedup & candidates
**Read:** 03 §5, 02 (candidates, applications)
- Exact-file and same-text shortcuts, simhash near-dup, identity matching (email/phone/LinkedIn normalization), conflict flagging.
- Candidate, Document and Application model, `application_messages`, times_received, jobs-aimed tags.
- Merge and split use cases (audited).
- Define the `ILlmProvider` interface (Application layer) and a `FakeLlmProvider` test double that records calls, so the "zero LLM calls" criterion can be asserted. Real providers come in Phase 6.

**Accept:** the same file sent 3× to 2 jobs from 2 mailboxes gives 1 candidate, 1 document, 2 applications, times_received = 3, and **zero** extra LLM calls (assert on a fake provider). A near-identical CV gives a new version on the same candidate.

## Phase 6 — AI extraction & scoring
**Read:** 04 (all), schemas/*
- Gemini and OpenAI-compatible implementations of `ILlmProvider` (interface from Phase 5) with per-provider schema translation (ADR 0001), routing, rate limiting, usage and cost tracking, budget cap.
- `LlmInputBuilder` redaction plus tests proving no contact data reaches providers.
- Extraction with schema validation and one repair attempt; skills canonicalization.
- Profile quality score (deterministic). Rubric matcher (deterministic) plus LLM custom criteria plus final scoring and knockouts. Background re-scoring.
- Prompt files v1, and an eval harness behind `TALENT_RESERVOIR_LLM_EVAL=1`.
- Prompt-injection fixtures.

**Accept:** a synthetic corpus of 30 CVs extracts with ≥ 90 % field accuracy (eval). Injection CVs don't change scores. Scores are reproducible from stored breakdowns.

## Phase 7 — Search
**Read:** 05
- Outbox, indexer, settings and synonyms sync, reindex with index swap.
- Search API with filters, facets, sort, highlights and org/job scoping. Saved searches.
- Postgres deep-text search.
- **7b (optional):** ONNX embeddings, hybrid search, similar candidates.

**Accept:** a freshness of < 5 s. Org isolation tests pass. Facet correctness tests pass.

## Phase 8 — Core UI
**Read:** 08
- Dashboard, reservoir search screen (full spec), candidate profile with tabs, CV viewer, applications with score breakdown and overrides, jobs list and applicants kanban, unassigned inbox, admin pipeline, sources, AI, users and settings pages.

**Accept:** Playwright suite green. Search feels instant (typing shows results with no visible lag on LAN).

## Phase 9 — Backlog import & attribution
**Read:** 03 §7
- Backfill mode in sources, a low-priority lane, Batch API usage for LLM steps.
- Subject normalization and clustering, cluster → job mapping UI, legacy aliases.
- LLM attribution with a confidence threshold, plus bulk actions in the unassigned inbox.
- Progress view (processed/total, ETA, spend so far).

**Accept:** on a synthetic backlog of 2,000 emails with 8 hidden "jobs", ≥ 85 % end up attributed correctly after mapping the top clusters, with an ETA and cost shown before starting.

## Phase 9b — In-context help (user request, 2026-12-05)
**Read:** 08
- **Help buttons:** a "?" button next to every field, and anywhere else something could be ambiguous, on every screen.
- **Help sidebar:** the "?" opens a sidebar at most half the page wide (narrower when the content allows) with help for the current page:
  - what each field and each value means;
  - step-by-step guides for what must be done on other platforms: Microsoft 365 / Entra app registration for Graph mail, Gmail / Google Cloud, the AI providers (Gemini, OpenAI-compatible), and later Facebook and LinkedIn.
- **Images:**
  - annotated screenshots of Talent Reservoir's own screens, regenerated by the Playwright suite so they never go stale;
  - drawn diagrams for steps on external platforms;
  - external portals are described in text with exact menu names and links to the vendor's official docs, with no third-party screenshots.
- **Language:** English only for now, through i18n.
- **Content:** help text lives in versioned content files, not in components, and is company-agnostic (rule 15). The sidebar is keyboard accessible and opens at the field whose "?" was clicked.

**As built (ADR 0016):** content in `web/src/help/en/*.md` with a small safe renderer; guides for Microsoft 365 / Entra, Gemini and OpenAI-compatible providers. The Gmail guide ships with the Gmail connector (Phase 12), because until then there is nothing to configure; the Facebook and LinkedIn guides ship with Phase 10.

**Accept:**
- Every form field and setting has a "?" with help text.
- Every external-setup flow (Graph, Gmail, each AI provider kind) has a step-by-step guide.
- A test fails when a field has no help entry.
- The screenshot images are generated by the e2e suite.

## Phase 10 — Social publishing
**Read:** 07
- Publisher abstraction, post composer, LLM text, SkiaSharp job card, scheduling.
- Facebook connect and publish. LinkedIn connect and publish behind a feature flag. ManualOnly fallback.
- `deploy/README-social.md`.

**Accept:** a Facebook post publishes to a test Page. The LinkedIn ManualOnly flow works end to end. A post without the Job ID is blocked.

**As built (ADR 0017):** the job card is drawn in the extractor sandbox (Pillow) instead of with SkiaSharp. Posts are in English, Arabic or Kurdish (Sorani). Facebook and LinkedIn are tested against simulated APIs (WireMock); the live post on a test Page is done once the organization's Meta app exists (deploy/README-social.md, "Checking the first live post").

## Phase 11 — Hardening, lifecycle, performance
**Read:** 03 §8, 05 §1, 06 §9, 09
- File lifecycle: archive (zstd 19 + verify), transparent restore, optional purge, storage report.
- Security headers, network allow-list, Data Protection cert, container hardening, Trivy in CI.
- SearchBench: 100k synthetic candidates must meet the targets.
- Backup and restore scripts plus a restore test. Runbook and threat model docs.
- Run the `security-reviewer` subagent across the codebase and fix its findings.

**Accept:** all targets met. The restore test passes. No high or critical findings open.

## Phase 12 — Extra mail sources & polish
- Gmail API source. (The generic IMAP source moved to Phase 13.)
- Passkeys (WebAuthn) as an additional sign-in method.
- CSV export, saved-search alerts.

**Accept:** a Gmail test mailbox ingests correctly with no duplicates.

## Phase 13 — Generic IMAP mail source (user request, 2026-12-04)
**Read:** 03 §1.3, ADR 0009
- `ImapMailSource` (MailKit) behind `IMailSource`: TLS only (993 or STARTTLS), app password or XOAUTH2 where offered, `UIDVALIDITY` + last `UID` state, optional IDLE with polling fallback.
- Read-only (rule 6): `EXAMINE`, `BODY.PEEK[...]` only; never `STORE`, `COPY`, `MOVE` or `EXPUNGE`.
- Admin → Sources: an IMAP form (host, port, security, username, app password, folder) with presets for common providers (Gmail, Outlook.com, Yahoo, Zoho, Fastmail) and a "Test connection" that runs in the Worker.
- Proton Mail through Proton Mail Bridge (paid plan) running beside the stack; document the setup. SMTP is not needed (reading only).

**Accept:** an IMAP test mailbox (GreenMail container) ingests correctly with no duplicates, and its flags are unchanged after a sync.

