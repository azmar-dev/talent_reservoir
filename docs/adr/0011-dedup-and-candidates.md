# ADR 0011 — Dedup and candidate resolution

- Status: Accepted
- Date: 2026-12-04

## Context

Phase 5 (doc 10) builds doc 03 §5: the same-file and same-text shortcuts, SimHash near-duplicates, identity matching, conflicts, the candidate and application model, merge and split, and the `ILlmProvider` interface. Several details are not settled by the specs.

## Decision

1. **Pipeline steps.**
   - `attachment.extract` now also handles doc 03 §5 steps 1–2:
     - **Same file:** a file already in `cv_documents.file_sha256` or `cv_document_files` links to that document with no extraction.
     - **Same text:** a new file whose `text_normalized_sha256` matches an existing document is linked in `cv_document_files`, and no document is created.
     - Only a new document queues `document.llm_extract`, so copies never cause an LLM call.
   - A new step, `attachment.resolve` (attachment `Extracted → Resolved`), handles steps 3–5 and the application.
   - Resolution runs under a per-org transaction advisory lock (`CandidateLocks`, raw SQL allow-listed). Two attachments of one person can never create two candidates at once, and a re-run changes nothing (rule 10).
2. **Short texts are never matched by text.** Same-text and near-duplicate matching need at least 300 normalized characters (`text_normalized_length`). Otherwise every image with no readable text would look like every other.
3. **Near-duplicates.**
   - SimHash Hamming distance ≤ 3 (doc 03).
   - The lookup uses four 16-bit band columns, each with a partial index. Two hashes within 3 bits must share at least one band exactly.
   - In tests, a one-word edit of a 600+ word CV stays within 3 bits about 93 % of the time. Larger edits fall through to identity matching.
4. **Contacts are extracted locally (doc 04 §3), not by the LLM.**
   - Emails, LinkedIn and GitHub links use regular expressions. Phones use libphonenumber with the org's `default_phone_region`; without a region, only `+country` numbers count.
   - Gmail addresses lose their `+tag`, and `googlemail.com` becomes `gmail.com`.
   - **Only the top of the CV (first 2,500 characters) and at most 2 values per kind are used for identity.** Referees' details usually come at the end, and one wrong identifier would join two people.
   - Redaction for the LLM covers the whole text.
5. **Identity.**
   - When identifiers disagree, the strongest wins: email, then LinkedIn, then phone, then GitHub.
   - The other candidate is recorded in `candidate_conflicts` (reason such as `EmailVsPhone`, or `SimilarTextVsEmail` when a near-duplicate already decided). Conflicts are never auto-merged.
   - An identifier belongs to one candidate (`unique(org_id, kind, value_normalized)`, doc 02). A document can only add identifiers nobody owns yet, so a CV cannot take another person's email away from them.
   - **Contradiction rule (review H1):** a near-duplicate, identity or same-email match is *not* taken when the document carries its own email that nobody owns and the matched candidate already has different emails. A new candidate is created and the match recorded as a conflict (`EmailVsPhone`, `EmailVsSimilarText`, ...). This covers an agency phone in many CVs, and someone resending another person's CV under their own address.
   - The org's own mailbox addresses (`mail_sources`, `careers_email`) are never an identity: a cover letter "To: jobs@…" joins nobody.
   - **Shared identifiers:** when an admin splits a document off, the old candidate's identifiers that also appear in it are marked `shared`. They are never matched or claimed again (an agency address that collapsed several people).
6. **One email, one person.** A new document with no near-duplicate and no identity match goes to the candidate of another attachment of the same email (a CV and a cover letter), but only when the email has at most 2 extracted attachments (review H2): a bundle of CVs from an agency stays separate people. Each attachment still has its own application. `times_received` counts distinct messages.
7. **Primary document:** the document first received most recently ("newer version"), computed from the delivering messages, so backlog mail imported out of order picks the right one. A document under an open conflict never becomes primary.
   - **Deliveries:** each `application_messages` row records `from_candidate`: whether the sender was one of the candidate's emails. Others are third-party deliveries (a recruiter, a colleague, or someone resending another person's CV), counted per application for review (review M5).
8. **Applications.**
   - Unique `(org_id, candidate_id, job_id, document_id)` with `NULLS NOT DISTINCT`.
   - An older delivery that arrives later moves the application's `received_at` back.
   - Attribution copies the message's job match.
   - Called `JobApplication` in code (the table is `applications`) to avoid a clash with the Application layer's namespace.
9. **Merge and split (Admin, audited).**
   - **Merge** moves documents, identifiers, applications and conflicts, then sets `merged_into_id`.
   - Two applications that become identical (same job, same document) are combined: every message moves to the surviving row, which keeps the furthest stage and the most certain attribution, and the duplicate row is removed. This is the "merge `application_messages` into it" of doc 02. No message, document or candidate is deleted (rule 13). Once later phases add rows keyed by application (scores, notes), the merge must move those too.
   - The target keeps the stricter status (Blacklisted, DoNotContact, Hired, Active), so a merge never makes a person contactable again.
   - The audit entry is a journal: both statuses, the moved document and application ids, the combined applications with their stages, and the moved identifiers.
   - Earlier merges into the source are re-pointed, so there are no chains.
   - **Split** moves one document, its applications and the identifiers first found in it to a new candidate. A candidate's only document cannot be split off.
   - **Conflicts** can be dismissed. API only (`/api/admin/candidates/...`); the screens come in Phase 8.
10. **LLM extraction step (`document.llm_extract`).**
    - Phase 5 defines `ILlmProvider` (doc 04 §1) and `ILlmProviderRouter`. Until Phase 6 adds providers, the router has none, and the step re-queues itself hourly **without using up attempts** (`StageOutcome.Later`).
    - When a provider exists, the step sends `LlmInputBuilder` output only. That output always removes:
      - emails, including spaced and spelled-out forms ("name (at) domain (dot) com");
      - phones (libphonenumber plus a phone-shape fallback, slashes included, that leaves dates and year ranges alone);
      - URLs (LinkedIn and GitHub become markers; "Node.js", "ASP.NET" and "B.Sc" are not URLs);
      - long ID-like numbers;
      - labelled values anywhere on a line (date of birth, address, passport, ID, messenger handles), "born" followed by a date, street addresses and UK-style postcodes.
    - **Redaction fails closed (review M1):** a regex timeout or phone-parser error stops the call; the step retries and then fails. Nothing partially redacted is sent.
    - The stored JSON is **not validated yet**. Phase 6 must validate (or redo) it before any field feeds the profile or search (review L6).
    - The raw JSON is stored with model, prompt and schema version (rule 5). Validation and the profile tables are Phase 6.
    - Prompts are embedded from `/prompts` into the Infrastructure assembly.
11. **Search outbox.** `search_outbox` is created now and written with every candidate change (an upsert, or a delete for a merged candidate). Phase 7 consumes it.
12. **Upgrade from Phase 4.** The migration fills the SimHash bands of existing documents and queues resolution and AI extraction for attachments already extracted. Their normalized text was not stored, so `text_normalized_length` is 0 and they take no part in text matching (identity matching still links them).
13. **Security review (2026-12-04):** no Critical. H1, H2, M1–M5 and L1–L5, L7 fixed as above (L1: the URL pattern only starts at a label boundary; L5: the near-duplicate pool is ordered, newest first, up to 2,000). L6 is a Phase 6 requirement.
    - **Residual risk:** someone who puts *only* another person's email in a CV still attaches it to that person. HR sees it as a third-party delivery (`from_candidate = false`) and can split it off. Phase 8 shows the sender for every delivery.

## Consequences

- The Phase 5 acceptance criteria are tested against Postgres with a recording fake provider:
  - the same file 3× to 2 jobs from 2 mailboxes gives 1 candidate, 1 document, 2 applications, `times_received = 3` and no extra LLM call;
  - a one-word edit gives a new version on the same candidate.
- **New dependency:** `libphonenumber-csharp` 9.0 (Apache-2.0), as named in doc 03.
- The name, headline and profile fields stay empty until Phase 6 fills them from the LLM extraction.
