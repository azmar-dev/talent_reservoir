# ADR 0008 — Jobs: code issuing, subject matching, rubric versions and hiring-manager access

- Status: Accepted
- Date: 2026-12-03

## Context

Phase 2 builds jobs (doc 10). Doc 02 §Job code fixes the code format and the matching regex, and doc 04 §6 fixes the rubric shape. Several details were left open:

- when a code is issued;
- how the per-year sequence is kept unique under concurrency;
- how far the digit-split rule goes;
- how the rubric's mixed `min` field is typed;
- who may change jobs and how concurrent rubric edits behave;
- how hiring managers are limited to their jobs.

## Decision

1. **A code is issued when the job is created**, including drafts and legacy jobs, and is never reused or changed. This means a code can be shared before the job opens.
   - **Year:** comes from the organization's default time zone.
   - **Stored parts:** jobs also store `code_prefix`, `code_year` and `code_seq`.
   - **Uniqueness:** unique on `(org_id, code)` and on `(org_id, code_year, code_seq)`. Year plus sequence identifies a job even after the organization changes its prefix, and codes written with an older prefix still match.
2. **Sequences:** `job_code_sequences(org_id, year, last_seq)` is incremented with an upsert inside the transaction that creates the job.
   - The row lock serializes concurrent creations, so the numbers are consecutive and unique.
   - A rolled-back creation returns its number.
   - The upsert is raw SQL, allow-listed in `SystemJobs`, and takes `org_id` from the tenant context.
3. **Matching** follows doc 02, with these choices:
   - **Normalization first:** NFKC (full-width characters), Arabic-Indic and Persian digits, Unicode dashes, and removal of bidi, zero-width, soft-hyphen and tatweel characters.
   - **Digit splits:** run-together digits are split only when the run has **5 or more** digits, because issued codes always have at least 4 sequence digits. So `JOB-2026-427` is sequence 427, never 42 with check 7. The split is preferred only if its check character validates.
   - **Range:** only years 2000–2099 and sequences 1–999999 are accepted.
   - **Duplicates:** the same code twice in a subject is reported once, preferring a valid check character.
   - **Confidence:** `Exact` needs a valid check character, the job's own prefix and an existing job. A missing or wrong check character gives `Probable`, and only for an **open** job. Anything else does not match.
4. **Rubric shape:** the language criterion uses `min_level` (like education) instead of the `min` string in the doc 04 example. Then `min` is always a number (years) and every level is a string from a closed list (education: HighSchool…PhD; language: Basic…Native, the CV extraction schema's values).
   - **Knockouts** must name `must` criteria.
   - **Limits:** weights are 1–5, at most 40 criteria, and each kind has its own required fields.
   - **Normalization:** the server trims text and drops fields that a kind doesn't use before storing.
5. **Protected attributes (rule 4):** criterion text is checked against a list of English and Arabic terms for age, gender, marital status, religion, nationality or ethnicity, photo and health. A match rejects the criterion and names the term.
   - Words with ordinary job meanings are deliberately allowed: "health" (health and safety), "Arabic" and "Kurdish" (languages), "man-hours", "single sign-on".
   - This is a guard rail. The LLM prompts (Phase 6) carry the same rule.
6. **Rubric versions:** each save sends the version it was based on. The server stores version + 1. If the version moved on in the meantime, it answers `409 rubric_stale` (`rubric_version` is a concurrency token). An unchanged rubric does not bump the version. Re-scoring on a version change arrives with scoring in Phase 6.
7. **Lifecycle:** Draft → Open ⇄ Closed → Archived → Closed. A draft can be archived. Legacy jobs only move between Legacy and Archived. No job returns to Draft.
   - Opening sets `opens_at` if it is empty.
   - Closing an open job sets `closes_at` to now if it is empty or in the future.
   - Reopening clears a `closes_at` that has passed.
   - Archived jobs are read-only.
   - A legacy job needs its date range.
8. **Roles** (doc 06 §6):
   - Recruiters and Admins create and change jobs, rubrics and hiring-manager access.
   - Every signed-in user can read jobs, but Hiring managers see only the jobs listed for them in `user_job_access`.
   - Assigning a job takes a user who is an active Hiring manager.
   - Access is managed on the job page. A per-user view on Admin → Users can follow when the users page grows.
9. **"Test an email subject"** on the job page (`POST /api/jobs/match-subject`) runs the same resolver that mail ingestion will use (Phase 3).

## Consequences

- Draft and archived jobs use up sequence numbers, so gaps in the visible numbering are normal.
- Expiring an open job automatically when its closing date passes is left to a later scheduler; today closing is a manual action.
- Subject phrases (`legacy_aliases`) are stored and edited now. They are used by backlog attribution (doc 03) and, if wanted, live matching later.
