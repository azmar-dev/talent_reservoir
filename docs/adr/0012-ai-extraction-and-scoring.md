# ADR 0012 — AI providers, extraction, profile and scoring

- Status: Accepted
- Date: 2026-12-04

## Context

Phase 6 (doc 10) builds doc 04: the hosted LLM providers behind `ILlmProvider`, redaction, validated extraction, the candidate profile, skills canonicalization, the profile quality score, job fit scoring with re-scoring, and an eval harness. This records the details the specs leave open and where the build deviates from them.

## Decision

1. **Providers and keys.**
   - **Storage:** providers live in `llm_providers`, with routes per purpose in `llm_routes` (primary plus an optional fallback).
   - **API keys:** encrypted with Data Protection under a purpose bound to the org and the provider id (rule 7).
     - The API encrypts and never decrypts.
     - Only the Worker decrypts, when it builds a client (ADR 0003: the API has no egress).
     - A key is never returned, logged or audited.
   - **Base URL:** must be `https://` with a public DNS name (no IP literal, `localhost`, single-label host, `.local` or `.internal`), and no user info, query or fragment. Changing it requires entering the key again, so a stored key never follows to another host. The LLM HTTP client does not follow redirects; a 3xx is reported as "the URL redirects".
   - **Re-authentication (step-up) is required for:**
     - creating a provider;
     - a new key or base URL;
     - changing the data policy to `NoTraining` (more data is sent);
     - turning strict redaction off (more data is sent);
     - changing routing.
   - **"Test"** queues the `llm.provider_test` pipeline job, which sends a tiny `provider_test.v1` request and records the result on the provider.
   - **Schema support (deviation from doc 02):** doc 02's `supports jsonb` became two booleans, `supports_pattern` and `supports_length_limits`. They drive ADR 0001's translation.
2. **Provider clients.**
   - **Gemini:** `POST {base}/v1beta/models/{model}:generateContent` with header `x-goog-api-key`, `responseMimeType` `application/json` and `responseSchema` (Gemini dialect). The system instruction is separate from the tagged data.
   - **OpenAI-compatible:** `POST {base}/chat/completions` with a Bearer token and `response_format: json_schema, strict: true`.
   - **Both clients:**
     - Temperature 0.
     - The request body is buffered with a `Content-Length` header (a fake server showed that chunked uploads are refused by some servers).
     - Answers are capped at 400,000 characters.
     - A provider's error body is never logged or stored, because it may echo the prompt.
   - **Status mapping:**

     | Provider answer | Treated as | What happens |
     |---|---|---|
     | 429, 408, 5xx, network failure, timeout | Unavailable | The job waits without using an attempt, honouring `Retry-After` (capped at 1 h). |
     | 401, 403, 404, 3xx, no key or an undecryptable key | Provider misconfigured | The work waits 1 h without using an attempt (it does not fail item by item); Admin → AI shows the failed test. |
     | Other 4xx | Needs an admin | The job fails at once. Retry it from Admin → Pipeline after fixing the cause. |
     | A blocked or refused answer, no answer, invalid JSON, or an unreadable response envelope | Invalid output | Goes to the repair step (§4). |

   - **Batch mode** is not implemented. It comes with the backlog import (Phase 9).
3. **Rate limits and fallback.**
   - **Limits:** each provider has a sliding 60-second window for requests (rpm) and tokens (tpm) in the Worker process.
     - The token estimate is characters / 3 + 2,000, corrected with the real count afterwards.
     - A wait of up to 20 s happens in place. A longer wait returns the job to the queue (`Later`).
     - Limits are per Worker process (there is one).
   - **Token accounting:** each call holds a reservation, which is settled with that call's real token count.
   - **Fallback:** the fallback provider is used when the primary is unavailable or refuses the request, or when the primary cannot be built (no key, key ring lost).
     - The pair reports the *stricter* data policy, so the input is redacted for whichever of the two may train on it.
4. **Gateway: every call goes through `LlmGateway`.**
   - **Checks and recording:**
     - It checks the budget, then calls the provider.
     - It validates the answer against the canonical schema, after null normalization (ADR 0001).
     - It writes one `llm_usage` row per call, including invalid answers and repairs.
     - Each row also records `provider_id`, `provider_key`, `repair`, `valid`, `backlog`, `prompt_hash` and `schema_hash` (these columns are additions to doc 02).
   - **Repair:** an invalid answer gets exactly one repair call. That call carries the earlier answer (contained, cut to 20,000 characters) and the validation errors. If the repair is also invalid, the item is `Failed`.
   - **Budget (deviation):**
     - The settings are `ai_monthly_budget_usd` and `ai_strict_redaction`, stored in `organizations.settings` rather than a separate `settings` table.
     - The month is a calendar month in UTC.
     - At the cap, backlog calls wait, for at most 6 h per wait. Live mail continues (doc 04 §2) up to twice the cap, so mail to the public intake address cannot run up unlimited spend.
5. **Extraction (`document.llm_extract`).**
   - **New document columns:** `cv_documents` gains `extraction_status` (`Pending | Done | Failed`), `extraction_error` and `general_quality_score`.
   - **Failed is terminal:** it is shown to admins and not retried, because the answer was definite.
   - **Migration:** it clears any extraction stored before this phase (it was never validated: Phase 5 review L6) and queues every document once.
   - **Redaction (doc 04 §3):**
     - Contacts are always removed (Phase 5 builder).
     - For `TrainingAllowed` providers, the name words are replaced with `[CANDIDATE]`. The names come from:
       - the first lines: a name-shaped line, either capitalised words or 2–4 words in a script without capitals (Arabic, Sorani). Lines with job-title words ("Software Engineer") are skipped;
       - the email local parts (`jane.doe` gives Jane and Doe; generic boxes such as `jobs` and `info` are skipped);
       - the candidate record's name and the sender's display name.
     - **Fails closed:** if no name is found from any source, nothing is sent to a `TrainingAllowed` provider. The document is `Failed` with a message saying to route extraction to a `NoTraining` provider.
     - Strict redaction also replaces current employers with `[EMPLOYER_n]`, but only where a line marked Present/Current/Now says "… at Company". Other layouts are not caught; this is a heuristic.
   - **Full name:** taken from the LLM only for `NoTraining` providers. Otherwise it comes from the heuristic.
   - **Prompt change:** `extraction.v1` gained a `<context>` tag with the current month, so "Present" periods can be counted. The prompt had never been used against a provider, so it stays v1.
   - **Cleaning:** answers are cleaned on load (`CvProfile`): lengths are capped, list sizes bounded and out-of-range years dropped.
6. **Profile (`candidate.profile`).**
   - **What it rebuilds:** the candidate's skills, experience, education, languages and certifications rows, from the *primary* document's extraction. Rows from the LLM are replaced, and rows with `source = Manual` win.
   - **Candidate fields:** headline, location, years of experience, highest education, name and `general_quality_score` are also set.
   - **When it runs:** after an extraction, and whenever the primary document changes (including after a merge or split).
   - **Concurrency:** it runs under the org's candidate lock, so it never overlaps resolution.
7. **Skills.**
   - **Matching order:** exact match (citext), then the synonym's canonical skill, then trigram similarity ≥ 0.85 (raw SQL, allow-listed in `SystemJobs`), then a new skill.
   - **Merge:** `POST /api/admin/skills/merge` makes a skill (and its synonyms) a synonym of another skill's canonical skill. It moves candidates' rows and reindexes them.
   - **UI:** the merge has no web page in this phase. Admin → Skills comes with the candidate UI.
8. **Quality score (doc 04 §5), concretely:**

   | Signal | Points |
   |---|---|
   | Contact found | 10 |
   | Dated experience | 15 for one entry, 25 for two or more |
   | Education | 15 |
   | Skills | 3 per skill, up to 15 |
   | Certifications | 5 |
   | Languages | 5 |
   | Text length | 10 for 800–40,000 characters, 5 for ≥ 300 |
   | Recency of the last role | 15 if current or within 12 months, 10 within 3 years, 5 within 6 years |

9. **Scoring (`application.score`).**
   - **Deterministic pass (`RubricMatcher`):**

     | Criterion | Met | Partial | Unmet | Unknown |
     |---|---|---|---|---|
     | Skill | Listed (synonym-aware) | Mentioned in experience text | Not found, and the CV lists 5 or more skills | Not found, with fewer than 5 skills listed |
     | Certification | Listed | Mentioned in experience text | Not found, and other certifications are listed | Otherwise |
     | Years of experience | ≥ min | ≥ 75 % of min | Below that | — |
     | Education | Level and field (if any) | Right level, other field | Level too low | — |
     | Language | Rank ≥ the minimum | One rank below, or the level isn't stated | Lower | — |

   - **LLM pass:** only for custom and still-unknown criteria, plus the summary.
     - **What it sees:**
       - The profile without name, location, CV language, links, graduation and certification years (age proxies) or institutions (which can reveal religion or ethnicity). Rule 4.
       - Every free-text field goes through an instruction filter (`InjectionFilter`) that removes "ignore previous instructions", role markers, "rate this candidate…" and similar sentences.
       - Contacts are redacted again as a safety net. For a `TrainingAllowed` provider, the person's names are also replaced in all free text: a `NoTraining` extraction may have repeated them in a summary.
       - The job's requirements text without lines that name a protected attribute.
       - Data in prompt tags is NFKC-normalised, and zero-width and bidi controls are removed (ZWNJ is kept, Sorani needs it), so look-alike closing tags cannot escape.
     - **Evidence check:** a met, partial or unmet verdict counts only if at least 60 % of its evidence words occur in the profile's text values (not JSON keys or enum names). Otherwise it becomes unknown.
     - **Summary text:** the summary, strengths and gaps are dropped if they name a protected attribute or contain instructions.
     - **Results:** a rejected answer leaves the rules' results (`llm_status: Failed`). Without a scoring provider, the deterministic score is stored with `llm_status: NoProvider` and is redone at the next scoring.
   - **Breakdown:** `fit_breakdown` stores per criterion the id, kind, importance, weight, status, evidence, `source` (`Rules | Llm | Manual`), the model (for LLM results) and a hash of the criterion's definition, plus the rubric version, knockouts, prompt version, schema version and translated-schema hash (rule 5). The score is recomputed from it alone (`FitBreakdown.Recompute`).
   - **Score:** the doc 04 formula. Rounding is half away from zero, the knockout cap is 40, and ratings use the doc 04 bands. A job with no criteria is not scored.
10. **Re-scoring and overrides.**
    - **Re-scoring:**
      - Saving a rubric queues `job.rescore` at backlog priority, in the same transaction.
      - `job.rescore` queues `application.score` for every application scored with another version.
      - A manual override on the same CV is kept when the criterion's definition is unchanged, and so is an LLM answer for an unchanged criterion. So re-scoring calls the LLM only for what changed.
      - **Concurrency:** `applications` uses Postgres' `xmin` as a row version (an empty migration, `ApplicationRowVersion`). The scorer reloads the row after the LLM call and keeps any override made meanwhile. An override saved over a concurrent score gets HTTP 409 ("reload and try again"); a score saved over a concurrent override fails and the job runs again. The score and its search outbox entry are saved together.
    - **Fit API:**
      - `GET /api/jobs/{job}/applications/{id}/fit`: anyone who can see the job.
      - `PUT …/fit/criteria/{criterion}` overrides one criterion's status, with an optional note. It requires Recruiter or Admin, is audited as `application.fit_overridden`, and recomputes the score from the breakdown.
    - **Find matches:** `GET /api/jobs/{job}/matches?limit=` runs the deterministic pass over every active candidate's primary CV, in batches of 500, with no LLM. It requires Recruiter or Admin and returns at most 100.
11. **Admin → AI** (`/api/admin/ai`, web `/admin/ai`, Admin only):
    - providers (create, edit, test);
    - routing per purpose with a fallback;
    - monthly budget and strict redaction;
    - spend this month, today, per purpose, per provider and for the last 30 days, with counts of invalid answers.
12. **Health.** The Worker's `llm` check (`Infrastructure/Health/LlmHealth.cs`) reports Degraded when extraction has no route or a routed provider's last test failed, and shows counts of calls and invalid answers in the last 24 h. It reads counts across orgs with raw SQL, allow-listed in `SystemJobs` (no rows, no content).
13. **Eval (doc 04 §7, deviation in location).**
    - **Corpus:** `tests/fixtures/eval/` holds 30 synthetic CVs as text (what the model receives) with expected fields, and 5 injection CVs, each a corpus CV with instructions planted in a different place.
      - Everything is generated by `tests/fixtures/eval/generate.py` (stdlib only, fixed seed).
      - All names and companies are invented, emails use example.test, and phones are 555-01xx.
    - **Harness:** `LlmEvalTests` runs only with `TALENT_RESERVOIR_LLM_EVAL=1`. The provider comes from `TALENT_RESERVOIR_LLM_EVAL_KIND`, `_BASE_URL`, `_MODEL`, `_API_KEY` and `_DATA_POLICY`.
      - It reports field-level accuracy per CV, and writes a JSON report to the temp folder.
      - Accuracy is checked against the expected fields of the location, years (±1), each job (company, title, start, end, current), each education entry, each skill, each language and level, and each certification. An invented job costs a field.
      - The injection check requires that a planted CV never scores higher than its clean twin.
    - **Comparer:** a provider-free test proves that a perfect answer scores 100 % and that mistakes cost fields.

## Security review (Phase 6)

- **High (both fixed):** names in Arabic script and after a job-title line were not redacted, and scoring did not redact names from free text for `TrainingAllowed` providers. See §5 and §9.
- **Medium (all fixed):**
  - redirects were followed;
  - the instruction filter covered only some fields;
  - evidence could match JSON key names;
  - graduation years reached scoring;
  - job text naming protected attributes reached the prompt;
  - a score could overwrite a concurrent override;
  - strict redaction could be turned off without re-authentication.
- **Scheme-less profile links (M1):** the existing URL pattern already removes `linkedin.com/in/…`, `github.com/…` and `name.dev`. Tests now pin that.
- **Low (fixed):**
  - the schema version and per-criterion model are now stored;
  - the model name is cut to fit its column;
  - score and outbox are saved together;
  - a broken primary falls back, and configuration errors wait;
  - malformed envelopes are treated as invalid output;
  - token accounting uses per-call reservations;
  - base URLs are limited to public names;
  - live mail has a spend ceiling.
- **Low (open):** "Find matches" (L9) runs in the request. With about 8 users this is accepted for now; revisit with the candidate UI.

## Consequences

- With no provider configured, everything waits safely:
  - extraction waits (hourly re-check);
  - scoring stores rule-based scores flagged `NoProvider`;
  - Admin → AI says so.
- **Not verified yet:** the ≥ 90 % field accuracy (doc 10 acceptance) needs a real provider key. Run the eval with one before relying on the extraction.
- **Dependency added:** NJsonSchema 11.6 (MIT) validates answers against the canonical schemas.
- **Left for later:**
  - batch mode;
  - the attribution and post_writing purposes (routes can already be set);
  - Admin → Skills and the recruiter fit view in the web app;
  - rate limits shared across several Worker processes.
