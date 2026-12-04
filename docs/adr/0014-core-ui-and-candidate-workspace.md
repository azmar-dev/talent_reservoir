# ADR 0014 — Core UI and the candidate workspace

- Status: Accepted
- Date: 2026-12-05

## Context

Phase 8 (doc 10) builds the screens of doc 08: dashboard, reservoir search, candidate profile with tabs, CV viewer, applications with score breakdown and overrides, the jobs' applicants board, the unassigned inbox and the admin pages. Doc 08 lists the screens. Doc 06 §6 gives who may do what, but neither says how several of these work. This ADR records those choices.

## Decision

1. **Candidate API.**
   - `GET/PUT /api/candidates/{id}` plus `/applications`, `/emails`, `/notes`, `/activity` and `/documents/{documentId}/pdf`.
   - `POST /api/applications/{id}/stage`, `/suggestion` and `/assign`, and `GET /api/applications/unassigned`.
   - `GET /api/jobs/{jobId}/applicants` and `GET /api/dashboard`.
   - Every endpoint has a policy (SignedIn, or RecruiterOrAdmin for changes) and a validator. The service is `CandidateWorkspace`.
2. **HiringManager scope (doc 06 §6).**
   - **Who they see:** a HiringManager sees a candidate only through an application to one of their assigned jobs. Anyone else is 404 (not 403), like a candidate of another org.
   - **What they see of that candidate:** only those applications, the CV versions sent with them and the emails that delivered them.
   - **Hidden:** the general quality score, the activity tab, the unassigned inbox and staff tags.
   - **History:** "received N times" and first/last seen count only the emails that delivered applications to their jobs. Otherwise they would show that the person applied elsewhere in the company.
   - **What they can do:** add notes and suggest a stage. They cannot edit the profile, change a stage or add the candidate to a job.
   - **Dashboard:** counts only their jobs.
3. **Hand edits win.**
   - **What counts as an edit:**
     - A changed header field becomes Manual. These fields are name, headline, location, years of experience and highest education. `candidates.manual_fields` lists them.
     - A skill added by hand is a `Manual` row.
   - **Re-extraction:** `ProfileBuilder` keeps manual fields and manual skills when the CV is extracted again (doc 02: "Manual rows win").
   - **Undo:** "Use AI value" on the profile resets a field and queues `candidate.profile`.
   - **Removing skills:** only Manual skills can be removed. An AI skill would come back with the next extraction.
   - **Audit:** edits record the names of the changed fields, never their values.
4. **Notes.**
   - **Table:** `candidate_notes(id, org_id, candidate_id, author_id, body ≤ 4,000, created_at)`, replacing the unused `candidates.notes_md`. Merges still append `notes_md`, which existing rows may hold.
   - **Who writes:** anyone who can see the candidate can add a note. The author or an Admin can delete it.
   - **Who reads:** staff see every note. A HiringManager sees only their own notes, because a staff note can be about another job they have no access to. Notes shared per job could come later (a nullable `job_id`).
   - **Audit and merges:** the audit records the note id, never its text. A merge moves notes to the surviving candidate.
5. **Stages.**
   - **Who changes stages:** Recruiters and Admins.
   - **HiringManager suggestions:** stored on the application (`suggested_stage`, `suggested_by`, `suggested_at`). They show on the profile, the board and the dashboard. Any stage change by a Recruiter or Admin settles the suggestion.
   - **Unassigned applications:** have no stage workflow until they are assigned.
6. **Assigning and adding to a job.**
   - **Assigning:** gives an unassigned application a job, with attribution Manual, and queues scoring.
     - **Same CV already applied to that job:** the two applications become one. It keeps every email and the earliest delivery (doc 02).
   - **"Add to job":** creates a Manual application from the candidate's primary CV and the latest email that delivered it.
     - **Unassigned application of that CV exists:** it is assigned instead of creating a second one.
     - **Same CV and job already exist:** 409.
7. **Concurrency.**
   - **Lock:** hand edits, skill changes, assigning and add-to-job take the org's candidate lock inside a transaction. This is the lock `ProfileBuilder` and merges take, so a re-extraction never overwrites an edit made while it ran.
   - **Conflicts:** two assigns at once, or an assign racing a score write, return 409, never 500.
   - **Archived jobs** take no new applications (409). Legacy jobs do, for the backlog import.
8. **CV viewer (rule 2).**
   - **What is served:** `GET …/documents/{documentId}/pdf` returns only the extractor's sanitized PDF, as an attachment with `Content-Security-Policy: default-src 'none'; sandbox` and `no-store`. Every view is audited as `candidate.cv_viewed`.
   - **How it is shown:** the app fetches the bytes and paints the pages on canvases with pdf.js. Links, forms and scripts in the file are never used. pdf.js is its own chunk, loaded only with the CV tab.
   - **Unavailable files:**
     - Purged: 410, shown as "File removed by policy — data retained".
     - Archived: 409 until Phase 11 adds transparent restore.
9. **Search screen.**
   - **State:** kept in the URL with short keys (`q`, `skills`, `yMin`…). Values are validated on parse, so a hand-edited link cannot break the page.
   - **Requests:** typing updates the URL after 120 ms (replacing the history entry). Each request is cancelled when the next starts, and the previous results stay visible.
   - **Results:** virtualized with `@tanstack/react-virtual`, in pages of 50.
   - **HiringManagers:** no best-fit filter or sort (ADR 0013).
   - **Fair-use notice:** the screen says not to search by protected attributes (ADR 0013 consequence).
10. **Applicants board.**
   - **Layout:** a kanban with one column per stage, ordered by advisory fit.
   - **Moving cards:** buttons and a menu instead of drag-and-drop, so it works from the keyboard and needs no extra dependency.
11. **Demo data.**
    - **The command:** `talent-reservoir seed-demo --org <slug> [--count N]` runs only in the Development environment. It is registered only in the CLI host, never in the API or the Worker.
    - **What it creates:** synthetic candidates (rule 8) with generated text-only PDFs and validated extractions, plus three open demo jobs with rules-only rubrics. The Worker then scores and indexes them.
    - **Once per org:** marked by a disabled demo mail source.
    - **Used by:** local review and the Playwright suite.
12. **Admin → Settings** has skills & synonyms (list, merge). File lifecycle and allowed networks come with Phase 11. The other admin pages (pipeline, sources, AI, users) exist from earlier phases.

## Consequences

- **Not built yet:**
  - "Export" waits for CSV export (Phase 12).
  - "Find similar" waits for embeddings (Phase 7b).
  - Merge and split stay on the Admin candidate API (Phase 5) and have no profile buttons yet.
- **Known gap:** a Recruiter cannot merge yet, although doc 06 §6 allows it.
- **Erase (Phase 11):** `candidate_notes` references candidates with `Restrict`, so "erase candidate" must delete notes explicitly.
- **Dependencies:** `pdfjs-dist` (Apache-2.0) and `@tanstack/react-virtual` (MIT).
- **Search latency:** the Playwright suite checks that results follow typing on the local stack, within 1.5 s including typing. The Meili time shown on the search screen was single-digit milliseconds on the demo data. The 100k-candidate targets are measured in Phase 11.
