# ADR 0024 — "Write with AI" for job descriptions and requirements

- Status: Accepted
- Date: 2026-12-06

## Context

The owner asked (2026-12-06) for AI help when creating a job: draft the description and requirements from the job's title, department, location, employment type and seniority. They chose that the person picks the language each time (English, Arabic or Kurdish, Sorani). The API has no egress (ADR 0003), so it cannot call a provider itself, and the job form wants an answer within seconds.

## Decision

1. **A request row the Worker answers.**
   - `POST /api/jobs/text-drafts` (Recruiters and Admins) stores a `job_text_drafts` row (`Pending`) with the five fields and the language, and queues `job.text_draft` at live priority.
   - The Worker stage calls the provider, validates against `schemas/job_text.v1.json` (`descriptionMd`, `requirementsMd`) and stores the texts with the model and prompt version (`job_writing.v1`), or marks the row `Failed` with a safe reason.
   - The form polls `GET /api/jobs/text-drafts/{id}` every 1.5 s, for up to about 90 s. Only the person who asked can read the row; anyone else gets 404.
   - Running the stage again does nothing once the row is no longer `Pending` (rule 10).
2. **Routing.** The new purpose `job_writing` appears in Admin → AI → Routing. Without its own route, the `post_writing` route serves it, so an organization that already writes posts with AI needs no extra setup. With no provider at all, the draft fails at once ("No AI provider is set up…") instead of waiting, because a person is waiting.
3. **Data policy and rule 4.**
   - The fields go through `LlmInputBuilder.ForPolicy`, like every other call (contact details are redacted).
   - The prompt asks for requirements about skills, knowledge, qualifications and experience only, and never an age, gender, marital status, nationality, ethnicity, religion, health, photo or appearance.
   - It must not invent facts about the organization (salary, benefits, history); the recruiter adds those.
4. **Advice only (rule 5).** The draft fills the form's two fields; nothing is saved to the job until the person saves the form. When the fields already hold text, the person is asked before they are replaced.
5. **Cost limit.** Each person may ask for 20 drafts an hour (`429` beyond), and has at most one pending draft (`409` while it is under 2 minutes old; an older one is superseded). Usage is recorded in `llm_usage` under `job_writing` and counts toward the monthly budget cap like any live call.
6. **Security review (2026-12-06):** no Critical or High.
   - M1: a spent budget or any other failure now fails the draft at once, with a safe reason. A draft older than 2 minutes is failed without calling the AI.
   - M2: the pending check, the hourly count and the insert run in one transaction under a per-person advisory lock (`JobTextDraftLock`). A partial unique index allows one pending draft per person. The stage runs 2 at a time.
   - L1: the row and its queued job are stored in that same transaction.
   - L2: the result is written only while the row is still pending.
   - L3: unexpected errors fail the draft at once instead of retrying.
   - L4: answer lines naming a protected attribute are dropped (`ProtectedAttributes.FindTerm`), and their count is shown in the form. The job help no longer says scoring ignores the requirements: scoring reads them as background, with protected lines removed.
   - L6 (post writing): long job text is cut at a line end.
   - L7 (post writing): AI post text holding an address, link or phone number falls back to the template. The Job ID is set aside first, because it looks like a number.
   - L5 is accepted: job drafting cannot be switched off apart from post writing. Route job writing to a provider that is turned off to stop it.

## Consequences

- A new table, `job_text_drafts` (org-scoped, migration `JobTextDrafts`). Its rows are small and hold no candidate data; they are not deleted automatically.
- The Worker registers the stage with the other pipeline stages. The API only stores the request and reads the answer.

## Amendment (2026-12-06): parts, not Markdown (job_writing.v2, job_text.v2)

With strict JSON output, models asked for Markdown inside one string left out line breaks, wrote `<br>`, skipped the Responsibilities section or repeated the requirements in the description (seen with NVIDIA Nemotron models). The answer is now in parts (`schemas/job_text.v2.json`): `summary`, `responsibilitiesHeading`, `responsibilities[]`, `requirements[]`, `niceToHave[]`, `niceToHaveLabel`. The Worker builds the Markdown: summary, a `##` heading with one bullet per duty, then essential requirements followed by nice-to-have ones marked with the label. It also cleans each item (leading bullets or numbers, `<br>`, `**`, line breaks) and removes repeats. The rule-4 line filter runs on the result as before. The output language is repeated at the end of the user message, because some models ignored it in the system part. v1 stays in the repo for drafts already stored.
