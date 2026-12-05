# ADR 0015 — Backlog import and attribution

- Status: Accepted
- Date: 2026-12-05

## Context

Phase 9 (doc 10) imports the historical mailbox. Those emails mostly carry no Job ID. Doc 03 §7 describes:
- a low-priority lane;
- subject clustering with cluster → job mapping and legacy aliases;
- LLM attribution with a 0.8 threshold;
- the provider's Batch API;
- a progress view.

Doc 03 §7 leaves several points open:
- when the backlog actually starts (the acceptance asks for the ETA and cost *before* starting);
- how clustering works without the optional embedding model (Phase 7b);
- what happens to answers below the threshold;
- how batch results get back into the pipeline.

## Decision

1. **The backlog waits for an admin.**
   - **What is held:** pipeline jobs at Backlog priority of the AI-costing and file-handling kinds (`PipelineKinds.BacklogHeld`): attachments, fetch, scan, extract, resolve, `document.llm_extract` and `application.attribute`.
   - **When they are claimed:** only while the org's `backlog_imports.status = 'Running'`.
   - **With no row:** the import is `NotStarted`, so mail synced from a source in Backfill or Both mode is listed and counted, but costs nothing until someone starts it.
   - **Live mail is never held.**
   - **Later steps:** profile and scoring steps are not held. They only follow an extraction that already ran.
   - **Start and Pause** are audited (`backlog.started`, `backlog.paused`).
2. **Estimate before starting.** Admin → Backlog shows the number of emails with files, the files still to process, the AI extraction cost and a duration.
   - **Calls:** one extraction per file.
   - **Tokens:** the org's own average over the last 90 days, used once there are ≥ 20 valid backlog-or-live extraction calls. Otherwise the defaults are 3,500 in and 1,200 out per CV, and 900 in and 80 out for attribution.
   - **Prices:** from the routed provider configuration.
   - **Batch discount:** halved when that provider is in batch mode.
   - **Duration:** the larger of 4 s per CV and CVs ÷ RPM, plus "up to 24 h" in batch mode.
   - **While running:** the ETA comes from the measured rate since the last start or resume. Processed and total counts and the AI spend so far (`llm_usage` rows with `backlog = true`) are shown too.
3. **Subject keys and clusters.**
   - **Key normalization** (`SubjectKey.From`):
     - strip reply and forward prefixes, emails, links and digits;
     - strip the sender's name words and a small list of boilerplate words ("application", "cv", "position" …);
     - lowercase, and drop a plural "s".
   - **Where keys are stored:** on `mail_messages.subject_key` when a message is synced, and filled in lazily for older rows.
   - **Similarity:** the larger of word Jaccard and character-trigram Dice.
   - **Clustering:** leader clustering at 0.6, largest keys first. It is deterministic, runs in memory over distinct keys only, and needs no embedding model. An empty key ("CV attached") forms no cluster.
   - **Cluster id:** the first 12 hex characters of the SHA-256 of the leader key, so it is stable across reloads.
   - **What the admin sees:** clusters of unattributed backlog mail, each with its email count, date range and member spellings. Members can be unticked before mapping.
   - **Suggested job:** the job whose title or alias is most similar to the cluster.
   - **Spec deviation:** doc 03 §7 proposed agglomerative clustering, and embeddings once Phase 7b exists. Leader clustering on these similarity measures met the acceptance (below) without them.
4. **Mapping a cluster** (`POST /api/admin/backlog/map`, Admin):
   - sets `job_id` (`JobMatch.Manual`) on the cluster's unprocessed backlog messages;
   - assigns its existing unassigned applications through `CandidateWorkspace.AssignAsync` (Manual, audited);
   - adds the keys to the job's `legacy_aliases` (at most 50).
   - **Which jobs:** Draft and Archived jobs are refused with 409.
   - **"Create legacy job and map":** creates a Legacy job named after the cluster, covering its date range, through the normal jobs API.
   - **Later mail:** backlog mail whose key exactly equals an alias of exactly one job gets `JobMatch.Probable` as it is synced. An alias shared by two jobs matches neither.
5. **AI attribution** (`application.attribute`, Backlog priority, requested by an admin, at most 10,000 per request):
   - **What is sent:** text redacted like every other LLM input (rule 3): subject, body snippet, headline, target roles and recent titles. Names are also removed for TrainingAllowed providers.
   - **Jobs offered:** up to 40 non-draft, non-archived jobs open within ±45 days of the received date, under the short refs J1…J40. A ref the model invents counts as no answer.
   - **Confidence ≥ 0.8:** the job is assigned (`Inferred`, with the confidence).
   - **Below 0.8:** the job is kept as `suggested_job_id` with confidence and reason. The application stays Unassigned, and a person accepts or ignores the suggestion in the inbox.
   - **Recorded either way:** `attribution_model`, `attribution_prompt_version` (`attribution.v1`) and `attribution_reason` (rule 5). The prompt version also marks the application as tried, so asking again queues nothing.
   - **The AI never rejects anyone.**
6. **Inbox.**
   - `GET /api/applications/unassigned` takes `filter` (All, Backlog, Live, Suggested) and `offset`, and returns pages of 200 with a total.
   - `POST /api/applications/bulk-assign` and `/bulk-accept` take at most 500 ids. They are Recruiter or Admin only, like single assignment, and each assignment is audited.
   - Accepting a suggestion records `Manual`: a person decided.
7. **Batch mode** (Gemini only, per provider, off by default: `llm_providers.use_batch_for_backlog`):
   - **Queuing:** a Backlog-priority extraction or attribution for a batch-mode provider stores its request in `llm_batch_items`, already redacted exactly as a live call would be, together with the data policy it was redacted for and the stage's context. The stage then waits; it is woken when the answer is in.
   - **Submitting:** the Worker's `LlmBatchService` submits queued items per org and provider once 100 have gathered or the oldest has waited 15 minutes. Each batch holds at most 1,000 requests and stays under 80 % of the 20 MB inline limit. An advisory lock per org ensures nothing is submitted twice.
   - **Polling:** submitted batches are polled every 5 minutes.
   - **Results:** each answer is validated through `LlmGateway.AcceptBatchAsync` and recorded in `llm_usage` at the batch price (50 %).
   - **Failures:** a missing or invalid answer, a failed or expired batch (after 50 h), or batch mode being switched off all mark the item Failed. Its stage then calls the provider directly, with the usual repair attempt, so nothing is lost.
   - **Cleanup:** applied items are deleted.
   - **Reading the poll response:** the Gemini batch state and inline answers are read from any of the documented shapes (`metadata.state` or `state`, with a `BATCH_STATE_` or `JOB_STATE_` prefix; answers under `response`, `dest` or `metadata.output`, as `inlinedResponses`, possibly nested). The batch name must match `^batches/[A-Za-z0-9_-]+$` before it is used in a URL.
8. **Synthetic backlog** (Development only): `talent-reservoir seed-backlog --org <slug> [--count N]` creates a disabled Backfill source and N historical emails with candidates and CV PDFs, spread over 13 months and 8 hidden jobs. About 8 % of the subjects name no job; the rest vary prefixes, synonyms, typos and casing.

9. **Limits and safeguards (security review).**
   - **Clustering:** at most the 5,000 most frequent subject keys per request; trigrams are computed once per key.
   - **Mapping:** at most 2,000 applications per request, and the reply says how many emails are left. Only keys that real historical mail carries become aliases.
   - **Bulk actions:** a failed assignment clears the change tracker, so it cannot ride along with the next save.
   - **Batch submit:**
     - Items are re-checked against the provider's current data policy. Text redacted for a stricter policy than the provider has now is sent directly with fresh redaction.
     - A timed-out submit fails its items (direct calls) instead of resubmitting, so nothing is paid twice.
   - **Batch processing:** submit and poll each take a per-org advisory lock. Finished items no stage reads again are deleted after 7 days.
   - **Name redaction for TrainingAllowed providers:** attribution input also redacts names guessed from the candidate's emails and CV text, and follows the org's strict-redaction setting.

## Acceptance

- **Unit level:** on 2,000 synthetic emails with 8 hidden jobs, mapping every cluster with ≥ 1 % of the emails attributes 91.5 % correctly (15 clusters).
- **API level (integration test):** on 400 emails, mapping the clusters through `/api/admin/backlog/map` gives ≥ 85 %.
- The estimate (cost, duration) is shown before Start (integration and e2e tests).

## Consequences

- An admin must press Start once per org. Until then, historical mail is listed but costs nothing.
- Batch mode is checked against WireMock with the documented response shapes, not against a live Gemini key. It stays off until an admin turns it on for a provider.
- Below-threshold suggestions are visible to Recruiters and Admins only. The inbox is not shown to Hiring Managers (ADR 0014).
