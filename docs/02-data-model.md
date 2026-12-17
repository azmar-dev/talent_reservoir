# 02 — Data Model (PostgreSQL)

EF Core code-first. Table names are snake_case (`UseSnakeCaseNamingConvention`). All PKs are `uuid` (v7). All business tables have `org_id uuid not null references organizations(id)`, `created_at timestamptz not null default now()`, `updated_at timestamptz`. Indexes are listed where they matter.

Extensions: `citext`, `pg_trgm`, `pgcrypto`.

## Tenancy and identity

```
organizations(id, name, slug unique, settings jsonb)
  -- settings (typed as OrgSettings, validated):
  --   branding: { display_name, primary_color, accent_color, dark_surface_color, muted_color (hex),
  --               heading_font, body_font (bundled font keys), corner_style, header_style, default_mode }  (ADR 0007)
  --   logos are media_assets rows, not settings
  --   careers_email (shown in job posts), job_code_prefix (default "JOB", 2-6 A-Z),
  --   default_time_zone (default "UTC", e.g. "Europe/Berlin"), default_phone_region (e.g. "DE"),
  --   ui_languages ["en"], cv_languages ["en"]

companies(id, org_id, name, job_code_prefix, settings jsonb, archived, created_at, updated_at)   -- ADR 0026
  -- companies inside the org's group; unique (org_id, name), (org_id, job_code_prefix); prefix 2-6 A-Z and never
  -- the group's job_code_prefix; alternate key (org_id, id) for same-org foreign keys
  -- settings (CompanySettings; null = the group's): display_name, primary_color, accent_color, careers_email,
  --   social_card (its own post image design)
  -- delete only when no job and no shown or pending image refers to it; otherwise archive (no new jobs)

users  -- ASP.NET Identity (AspNetUsers) extended
  id, org_id, email citext unique (also UserName), display_name, phone,
  time_zone null (falls back to org default_time_zone), is_active, last_login_at,
  two_factor_enabled (Identity), security_stamp (Identity) ...
roles: Admin, Recruiter, HiringManager   (Identity roles)
user_job_access(user_id, job_id)          -- HiringManager sees only assigned jobs
user_sessions(id, org_id, user_id, created_at, last_seen_at, step_up_at null, ip, user_agent, revoked_at)
                                          -- checked on every request; step-up lives here (ADR 0006)
audit_log(id, org_id, user_id null, action text, entity_type, entity_id, ip, at timestamptz,
          details jsonb)              -- append-only: app role INSERT/SELECT only, plus a trigger refusing UPDATE/DELETE/TRUNCATE
  idx (org_id, at desc), (entity_type, entity_id)
```

## Jobs

```
jobs
  id, org_id, code text                 -- 'JOB-2026-0042-K' (see §Job code); unique (org_id, code); issued at creation (ADR 0008)
  company_id null                       -- same-org FK to companies; null = a job of the whole group; set once (ADR 0026)
  code_prefix, code_year, code_seq      -- parts of the code; unique (org_id, code_prefix, code_year, code_seq);
                                        -- index (org_id, code_year, code_seq) for codes written with the wrong prefix
  title, department, location, employment_type, seniority,
  description_md, requirements_md,
  status: Draft | Open | Closed | Archived | Legacy
  opens_at, closes_at,
  is_legacy bool default false          -- created for backlog attribution
  legacy_aliases text[]                 -- subject phrases mapped to this job (backlog)
  rubric jsonb                          -- see doc 04 §Rubric; versioned
  rubric_version int default 1         -- concurrency token: a rubric save names the version it edited
  created_by, created_at, updated_at
  idx trgm on title, (org_id, status)

job_code_sequences(org_id, prefix, year, last_seq)   -- pk (org_id, prefix, year): each prefix numbers its own jobs
                                                     -- (ADR 0026); incremented in the creating transaction

job_text_drafts                         -- "Write with AI" on the job form (ADR 0024)
  id, org_id, requested_by (same-org FK to users), language: en | ar | ckb, title, department, location,
  employment_type, seniority, status: Pending | Ready | Failed, description_md, requirements_md,
  model, prompt_version (rule 5), error, created_at, updated_at; index (requested_by, created_at) for the hourly limit

card_previews                           -- Admin → Social → Post image preview (ADR 0025)
  id, org_id, requested_by (same-org FK to users), language, design_json jsonb (the socialCard shape),
  status: Pending | Ready | Failed, image bytea (PNG, at most 4 MB), width, height, error, created_at, updated_at;
  index (requested_by, created_at). A new request clears the older previews' images: one image per Admin.

job_posts                               -- social publishing (doc 07, ADR 0017)
  id, org_id, job_id (same-org FK), channel: Facebook | LinkedIn, kind: Opening | Filled, language: en | ar | ckb,
  status: Draft | Scheduled | Publishing | Published | Failed | ManualPending,
  content text, text_status / image_status: None | Pending | Ready | Failed, text_error (why "Write with AI" gave no text),
  text_model, text_prompt_version (AI author, "template", or null after a person's edit; rule 5),
  image_key (media bucket, content-addressed), scheduled_at, send_started_at (set just before sending; a post
  is never re-sent once set), published_at, external_id, external_url, error, created_by, published_by
```

### Job code

`{PREFIX}-{YYYY}-{seq:4}-{check}` (PREFIX = the job's company's `job_code_prefix`, or the org's for a group-wide job, default `JOB`), where `seq` is a per-org, per-prefix, per-year sequence (ADR 0026) and `check` is a Luhn mod-36 character over `YYYY` + `seq` **zero-padded to at least 4 digits** (so `JOB-2026-42` and `JOB-2026-0042` mean the same job). The ingest regex is case-insensitive and tolerant of brackets, spaces and missing dashes:
`(?i)(?<![A-Z0-9]){PREFIX}[\s\-_]*(\d{4})[\s\-_]*(\d{1,6})(?:[\s\-_]*([0-9A-Z]))?(?![A-Z0-9])`

- The look-behind stops matches inside longer words (`XJOB-…`). The trailing look-ahead means a check character is only taken when it stands alone, so in `JOB-2026-0042 Accountant` the "A" is **not** a check character (the optional group backtracks to empty).
- Digits run together (`JOB202600421`) are ambiguous between `seq=00421` and `seq=0042, check=1`. Try every split; prefer the one whose check character validates.
- Validate the check character when present. If it's absent or wrong but `YYYY+seq` matches exactly one open job, accept it with `match_confidence = 'probable'`.
- Use the .NET regex with `RegexOptions.CultureInvariant` and a match timeout; `\d` must be `[0-9]` (`RegexOptions.ECMAScript` semantics or explicit class) so Arabic-Indic digits don't match by accident. Normalize Arabic-Indic digits to ASCII before matching instead.
- As built (ADR 0008): the input is also NFKC-normalized (full-width characters), Persian digits and Unicode dashes are mapped, and bidi/zero-width marks are removed. A digit run is split only when it has 5+ digits. `Exact` needs a valid check character and the job's own prefix; `Probable` applies to open jobs only.
- With companies (ADR 0026) the same year and number can exist under several prefixes, so a code is looked up by prefix, year and number. A code whose prefix is known but names no such job (an applicant wrote another company's prefix) is `Probable` only when exactly **one** open job has that year and number; otherwise it is not matched and the CV waits in Unassigned.

## Mail ingestion

```
mail_sources
  id, org_id, name (unique per org), kind: Graph | Gmail | Imap,
  address citext, enabled bool,
  tenant_id, client_id                  -- non-secret provider ids (plain, so the API never decrypts, ADR 0009); Gmail: service-account email or OAuth client id
  auth_method: AppCredentials | ServiceAccount | OAuthConsent | Password   -- ADR 0019, 0022
  imap_host, imap_port (1..65535), imap_security: Tls | StartTls, imap_username   -- IMAP only (ADR 0022); check: an Imap source has host, port and security
  imap_certificate_pin varchar(64) null    -- admin-trusted server certificate SHA-256 (hex), step-up + audited
  imap_seen_certificate varchar(64) null   -- fingerprint of the untrusted certificate the last test met (offered for trust)
  auth_state_hash, auth_state_expires_at, auth_state_user_id, auth_pending_encrypted   -- a Google consent in progress (single-use state; PKCE verifier + code, encrypted)
  config_encrypted bytea                -- client secret / certificate OR oauth refresh token OR imap password (Data Protection; decrypted in the Worker only)
  credential_summary text               -- non-secret description shown in the UI
  config_version int                    -- bumped on mailbox/folder/credential change; Worker writes are conditional on it
  folder text default 'Inbox',
  sync_state jsonb                      -- Graph folderId + next/deltaLink / Gmail labelId + phase + historyId + pageToken / IMAP UIDVALIDITY+lastUID
  mode: Live | Backfill | Both,
  backfill_before timestamptz null,     -- set when first enabled; messages before this go through backlog attribution
  next_sync_at, sync_lease_until, last_sync_at, last_success_at, last_error, consecutive_failures,
  test_status: None | Pending | Succeeded | Failed, test_message, test_requested_at, test_completed_at, test_lease_until,
  created_at, updated_at

mail_messages
  id, org_id, source_id, provider_message_id text, internet_message_id text,
  received_at timestamptz, from_address citext, from_name, subject, body_text_snippet (<=2k),
  job_id null, job_match: Exact | Probable | Inferred | Manual | None,
  is_backlog bool, attachment_count int, processed_at, created_at,
  duplicate_of_id null                  -- first copy of the same email from another source (same org); copies are not processed
  subject_key text null                 -- normalized subject for backlog clustering and legacy-alias matching (ADR 0015)
  idx (org_id, subject_key) where is_backlog

backlog_imports                         -- one row per org (ADR 0015); no row = NotStarted
  id, org_id unique, status: NotStarted | Running | Paused,
  started_at, started_by, resumed_at, processed_at_resume int, updated_at
  -- backlog-priority pipeline jobs of the held kinds are claimed only while status = Running
  unique (source_id, provider_message_id)
  idx (org_id, internet_message_id)     -- same email delivered to 2 mailboxes → one logical submission
```

## Files and documents

```
stored_files                            -- content-addressed blobs, per org
  org_id, sha256 bytea, primary key (org_id, sha256),
  -- object key: org/<org_id>/sha256/<aa>/<sha256>  (dedup is per org; orgs never share bytes,
  --  so erasing in one org can never delete another org's file)
  size_bytes, mime_detected, original_ext,
  tier: Quarantine | Clean | Archive | Purged,   -- Purged = bytes deleted by policy, metadata kept
  object_key text null, archived_at, compressed_size_bytes, purged_at,
  av_status: Pending | Clean | Infected | Error, av_signature, av_scanned_at

attachments                             -- an attachment occurrence inside a message
  id, org_id, message_id, provider_attachment_id (Graph attachment path), file_sha256 null (set once downloaded),
  filename, declared_mime, declared_size, nested bool,
  status: Pending | Downloaded | Scanned | Extracted | Rejected | Infected | Failed   (doc 01 §3, ADR 0010)
  reject_reason: UnsupportedType | MacroEnabled | Encrypted | Corrupt | TooLarge | Empty, error,
  document_id null, alert_acknowledged_at, alert_acknowledged_by, created_at, updated_at
  unique (message_id, provider_attachment_id)

cv_document_files                       -- extra files whose normalized text equals an existing document (doc 03 §5.2)
  org_id, document_id, file_sha256, linked_at
  unique (org_id, file_sha256)

cv_documents                            -- one per distinct CV file that passed scanning
  -- as built (ADR 0027): doc_type varchar(12) (Unclassified|Cv|Supporting|Business), doc_type_by varchar(120) ('rules' | 'ai:<model>'); extraction_status adds Skipped (non-CVs); attachments.status adds Ignored (reject_reason NotCv)
  id, org_id, candidate_id null, file_sha256 unique per org,
  sanitized_pdf_sha256, text_sha256, text_normalized_sha256,
  page_count, language, ocr_used bool,
  simhash bigint,                       -- near-dup detection
  text_content text,                    -- extracted plain text (hot, never archived)
  extraction_json jsonb,                -- validated LLM output (schemas/cv_extraction.v1.json)
  extraction_model, extraction_prompt_version, extraction_schema_version, extracted_at,
  general_quality_score smallint null   -- job-independent profile score 0-100
  idx (org_id, simhash), (org_id, text_normalized_sha256)
  -- As built in Phase 4 (ADR 0010): also kind (pdf|docx|doc|odt|rtf|image|txt), pages_processed, extract_warnings text[],
  -- created_at. candidate_id has no foreign key until Phase 5; the extraction_* columns arrive in Phase 6.
```

## Candidates (the reservoir)

```
candidates
  id, org_id, code 'C-000123',         -- unique (org_id, code)
  full_name, primary_email citext, primary_phone_e164, location_city, location_country,
  headline text,                        -- e.g., "Senior Accountant, 8 yrs, ERP"
  years_experience numeric(4,1), highest_education_level,  -- enum: None|HighSchool|Diploma|Bachelor|Master|PhD
  primary_document_id,                  -- latest/best CV version
  first_seen_at, last_seen_at, times_received int,
  status: Active | DoNotContact | Hired | Blacklisted,
  notes_md, tags text[],
  merged_into_id null                   -- soft merge of duplicates
  idx (org_id, primary_email), (org_id, primary_phone_e164), trgm(full_name)

candidate_identifiers(candidate_id, kind: Email|Phone|LinkedIn|Github, value_normalized, unique(org_id, kind, value_normalized))

candidate_conflicts                     -- identity conflicts flagged for manual merge (doc 03 §5.4), never auto-merged
  id, org_id, document_id, candidate_a_id, candidate_b_id, reason (EmailVsPhone|...),
  status: Open | Merged | Dismissed, resolved_by, resolved_at

candidate_skills(candidate_id, skill_id, years null, level null, source: Llm|Manual)
skills(id, org_id, name citext, canonical_id null)      -- synonyms point to canonical
candidate_experience(id, candidate_id, title, title_normalized, company, start_date, end_date, is_current, summary)
candidate_education(id, candidate_id, level, degree, field, institution, graduation_year)
candidate_languages(candidate_id, language, proficiency)
candidate_certifications(candidate_id, name, issuer, year)
```

The normalized child tables are rebuilt from the primary document's `extraction_json`, plus any manual edits (`source = Manual` rows win).

## Applications (submissions)

```
applications
  id, org_id, candidate_id, job_id null, document_id, message_id,
  received_at, source_id,
  attribution: Exact | Probable | Inferred | Manual | Unassigned,
  attribution_confidence real null,
  -- as built (ADR 0015): suggested_job_id null (FK jobs; an AI suggestion below 0.8 for a person to accept),
  --   attribution_model, attribution_prompt_version (set = tried), attribution_reason (<=200)
  stage: New | Shortlisted | Interview | Offer | Hired | Rejected | Withdrawn,
  fit_score smallint null, fit_rating smallint null (1-5), fit_breakdown jsonb,
  scored_with_rubric_version int, scored_model, scored_prompt_version, scored_at
  unique nulls not distinct (org_id, candidate_id, job_id, document_id)
      -- same CV to same job twice = 1 application; bump times_received + keep message link.
      -- NULLS NOT DISTINCT (PG15+) so an unassigned (job_id null) application is not duplicated either.
      -- On later attribution, if the target row already exists, merge application_messages into it.
  idx (org_id, job_id, fit_score desc), (org_id, candidate_id, received_at desc)

application_messages(application_id, message_id)       -- every email that delivered it

As built (ADR 0011):
- `cv_documents` gains `simhash_band0..3` (indexed), `text_normalized_length` and the LLM extraction columns (`extraction_json`, `extraction_model`, `extraction_prompt_version`, `extraction_schema_version`, `extracted_at`).
- `cv_document_files(org_id, document_id, file_sha256)` links further files with the same text.
- `candidate_code_sequences(org_id, last_seq)` issues candidate codes.
- `candidates` gains `code_seq` and `job_ids uuid[]` (jobs aimed, cached).
- `candidate_identifiers` gains `source_document_id`.
- `applications.source_id` is the first delivering message's source.
- `search_outbox(id, org_id, entity, entity_id, op, created_at)` is created here and consumed in Phase 7.

As built (Phase 8, ADR 0014):
- `candidates.manual_fields text[]` lists the header fields edited by hand (`full_name`, `headline`, `location`, `years_experience`, `education_level`). Re-extraction keeps them.
- `candidate_notes(id, org_id, candidate_id, author_id, body ≤ 4000, created_at)` replaces `candidates.notes_md` for new notes. `notes_md` is kept for existing text, and merges still append it.
- `applications` gains `suggested_stage`, `suggested_by` and `suggested_at` (a HiringManager's stage suggestion).

As built (Phase 7, ADR 0013): `cv_documents.search_vector` is a stored generated `tsvector` (english, first 100,000 characters of `text_content`) with a GIN index, plus a trigram GIN index on `text_content` (deep text search, doc 05 §5). `applications` uses Postgres' `xmin` as its row version (ADR 0012).

As built (Phase 6, ADR 0012):
- `cv_documents` gains `extraction_status` (Pending | Done | Failed), `extraction_error` and `general_quality_score`; `candidates` gains `general_quality_score` (cached from the primary document).
- The profile tables carry `org_id` and `source` (Llm | Manual); `candidate_experience` also has `ordinal`, `industry` and `seniority`; dates are `YYYY-MM` or `YYYY` text as extracted.
- `applications` gains `knockout_failed`; `fit_breakdown` is the full breakdown (criteria with status, evidence, source and definition hash, knockouts, summary, model, prompt version, `llm_status`).
```

"Times received" for a candidate is `count(application_messages)` across all applications, cached in `candidates.times_received`. "Jobs aimed" is the distinct `job_id` values across the candidate's applications, shown as tags.

## Pipeline and outbox

```
pipeline_jobs
  id, org_id, kind text, entity_id uuid, payload jsonb,
  status: Pending | Running | Done | Failed, attempts int, run_after timestamptz,
  priority smallint (0 live, 1 backlog), locked_by text, locked_at, last_error, created_at, finished_at
  idx partial (run_after) where status='Pending'
  unique (kind, entity_id) where status in ('Pending','Running')   -- idempotency

erasure_log(id, org_id, candidate_id, file_sha256s bytea[], erased_at, erased_by)   -- IDs/hashes only, no PII; re-applied after restores (doc 06 §8)
  -- as built (ADR 0018): candidate_ids uuid[] (the candidate and its merged duplicates), candidate_codes text[],
  --   message_ids uuid[], message_keys bytea[], files_deleted_at (set by the Worker after the bytes and the journal line)
erased_messages(org_id, key bytea, erasure_id) pk (org_id, key)   -- sha256(mailbox id, provider message id): never ingested again
blocked_senders(id, org_id, address citext-like lower text, cause_subject, cause_received_at, cause_files text[], cause_candidate_code,
                blocked_at, blocked_by, last_skipped_at) unique (org_id, address)   -- ADR 0028: mail syncer skips these senders
search_outbox(id bigserial, org_id, entity: Candidate, entity_id, op: Upsert|Delete, created_at)
llm_usage(id, org_id, provider, model, purpose, input_tokens, output_tokens, cost_usd numeric(10,5), at)
  -- as built: provider_id, provider_key, repair, valid, backlog, prompt_hash, schema_hash (ADR 0012)
settings(org_id, key, value jsonb)      -- file_lifecycle, allowed networks, etc. (the AI budget cap lives in organizations.settings, ADR 0012)
saved_searches(id, org_id, user_id, name, query jsonb, created_at, updated_at,
  alert_enabled bool, alert_since timestamptz, alert_sent_on date, seen_at timestamptz)   -- doc 05 §7; alerts: ADR 0020
  -- as built (ADR 0013): name citext unique per (org_id, user_id), updated_at; FK (org_id, user_id) → users
service_health(name pk, status, description, checked_at, reported_by)  -- system table, no org_id; written by the Worker (ADR 0004)
```

## Integrations and configuration

```
llm_providers
  id, org_id, key text ('gemini-paid'), kind: Gemini | OpenAiCompatible,
  base_url, model, api_key_encrypted bytea (Data Protection),
  data_policy: NoTraining | TrainingAllowed, rpm, tpm,
  cost_in_per_1m numeric, cost_out_per_1m numeric, enabled, supports jsonb  -- schema keyword support (ADR 0001)
  -- as built: supports_pattern, supports_length_limits booleans; test_status, test_message, tested_at (ADR 0012)
  -- as built: use_batch_for_backlog bool (Gemini only, ADR 0015)
  -- as built: extra_request_json varchar(2000) null: an Admin JSON object merged into each live request (OpenAI-compatible: the body; Gemini: generationConfig); only allowlisted sampling, token-limit and reasoning keys are accepted. Providers can be deleted when no route or batch refers to them (audited).
  unique (org_id, key)
llm_batches(id, org_id, provider_id, handle, status: Submitted | Done | Failed, item_count, submitted_at, polled_at, finished_at, error)
llm_batch_items                         -- ADR 0015: one backlog LLM request waiting for or in a provider batch
  id, org_id, kind, entity_id, provider_id, batch_id null, status: Queued | Submitted | Done | Failed,
  request jsonb (already redacted, rule 3), prompt_hash, answer jsonb, model, error, created_at, updated_at
  unique (kind, entity_id) where status in ('Queued','Submitted')
llm_routes(org_id, purpose: extraction|scoring|attribution|post_writing, provider_id, fallback_provider_id)
  primary key (org_id, purpose)

social_accounts                         -- doc 07, ADR 0017
  id, org_id, channel: Facebook | LinkedIn, app_id, app_secret_encrypted bytea,
  external_id (page/org id), display_name, page_url (https on the channel's domain, for manual posting),
  token_encrypted bytea, refresh_token_encrypted bytea null, token_expires_at, refresh_token_expires_at,
  capability: Api | ManualOnly | NotConfigured,
  connect_state: None | Authorizing | Exchanging | ChoosingPage | Connected | Failed,
  state_hash bytea (SHA-256 of the OAuth state), state_expires_at, state_user_id,
  pending_encrypted bytea (PKCE verifier, code, Facebook user token while a Page is chosen), page_choices jsonb,
  last_check_at, last_error
  unique (org_id, channel)                -- one page per channel (as built)

user_invites(id, org_id, email citext, role, token_hash bytea, expires_at, used_at, created_by,
             user_id null)              -- set for a setup link to an existing user (2FA reset, ADR 0006)
media_assets                            -- branding images (ADR 0007): uploaded to quarantine, scanned, re-encoded by the extractor
  id, org_id, company_id null (same-org FK; null = the group's image; companies have logos only, ADR 0026),
  purpose: LogoLight|LogoDark|Icon, status: Pending|Ready|Rejected,
  source_sha256, source_content_type, source_size, result_key (media bucket), result_sha256, width, height,
  active (at most one per org+company+purpose, nulls not distinct; only when Ready), error, attempts, next_attempt_at, created_by, created_at, processed_at
system_emails                           -- outbox for invites/resets/notifications, sent by the Worker (doc 06 §1)
  id, org_id, kind, to_address citext, payload jsonb, status: Pending|Sent|Failed,
  attempts, last_error, created_at, sent_at
email_settings                          -- how an org's system email is sent (Admin → System email, ADR 0029); one row per org
  id, org_id unique, transport: ServerDefault|Graph|Smtp, from_address, graph_tenant_id, graph_client_id,
  smtp_host, smtp_port, smtp_security: StartTls|SslOnConnect|None, smtp_username,
  secret_encrypted bytea (Data Protection; Graph client secret or SMTP password; never returned), secret_updated_at,
  updated_at, updated_by, test_status: None|Pending|Succeeded|Failed, test_requested_at, test_requested_by,
  test_completed_at, test_message, test_lease_until
```

Recovery codes and authenticator keys use the ASP.NET Identity tables. Step-up state is `user_sessions.step_up_at` (ADR 0006). The Identity tables are named `users`, `roles`, `user_roles`, `user_claims`, `user_logins`, `user_tokens`, `role_claims`, and `user_passkeys` (credential id key, user id, JSON data: public key, sign count, name, flags; ADR 0021); they are filtered by org in `UserDirectory`, not by the global query filter (ADR 0006).

## Integrity rules

- Deleting is never cascaded automatically, except through the single `EraseCandidate` use case (doc 06 §8).
- `audit_log`: the app DB role has INSERT and SELECT only, and a trigger refuses UPDATE, DELETE and TRUNCATE for every role.
- The app connects as `talent_reservoir_app` (DML only). Migrations run as `talent_reservoir_owner`, which owns the database and schema but is **not** a superuser. The container superuser `talent_reservoir_bootstrap` runs only the first-init scripts and creates the extensions (ADR 0018).
