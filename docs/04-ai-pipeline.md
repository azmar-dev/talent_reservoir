# 04 — AI Pipeline (hosted LLM, no GPU)

## 1. Provider abstraction

```csharp
public interface ILlmProvider {
    string Id { get; }                        // e.g., "gemini-paid", "openrouter-free"
    LlmDataPolicy DataPolicy { get; }         // NoTraining | TrainingAllowed
    Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest req, CancellationToken ct); // JSON-schema constrained
    Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> reqs, CancellationToken ct); // optional; keyed requests (ADR 0015)
    Task<BatchStatus> PollBatchAsync(BatchHandle h, CancellationToken ct);
}
```

Each provider translates the canonical `schemas/*.json` into the JSON Schema subset it accepts, and every response is validated against the canonical schema (ADR 0001). As built (ADR 0012): every call goes through `LlmGateway` (budget, validation, one repair, `llm_usage`); provider errors map to "wait" (429, 5xx, timeouts) or "needs an admin" (other 4xx); keys are decrypted only in the Worker.

Implementations:
- `GeminiProvider`: native Gemini API with `responseMimeType = application/json` and `responseSchema` (structured output). Batch mode supported:
  - It is switched on per provider ("Use batch mode for the backlog import") and used for backlog extraction and attribution only, at 50 % of the price.
  - A lost or invalid batch answer falls back to a direct call. See ADR 0015.
- `OpenAiCompatibleProvider`: any `/v1/chat/completions` endpoint with `response_format: {type: "json_schema", ...}` (OpenAI, OpenRouter, Groq, DeepSeek, Mistral, or a future local llama.cpp/Ollama server if a GPU is added).

Configured in Admin → AI Providers: base URL, model, API key (encrypted), **data policy** (set by the admin after reading the provider's terms), RPM/TPM limits, cost per 1M tokens (in/out), and enabled. **Routing** assigns a provider per purpose: `extraction`, `scoring`, `attribution`, `post_writing`, `job_writing` (ADR 0024; falls back to the `post_writing` route). Each purpose has a fallback provider.

As built: **extra request settings**, an optional JSON object per provider, merged into each live request (OpenAI-compatible: the body; Gemini: `generationConfig`). Use it for token limits or to switch a reasoning model's thinking off (e.g. `{"chat_template_kwargs":{"enable_thinking":false}}`). Only an allowlist of sampling, token-limit and reasoning keys is accepted (security review: gateway keys could reroute CV text or override retention); changing them needs step-up and is audited with old and new values. Not applied to Gemini batch requests. Gemini's thinking tokens (`thoughtsTokenCount`) are billed as output and are counted as output tokens in `llm_usage`, so Admin → AI matches the bill; to limit them set e.g. `{"thinkingConfig":{"thinkingBudget":0}}` (2.5 models) or `{"thinkingConfig":{"thinkingLevel":"low"}}` (3.x models). 5xx answers are reported as the provider's side (503 = overloaded). A provider can be deleted when no route or batch refers to it.

### Recommended configuration

- **Primary: Gemini paid tier** (pay-as-you-go, with a current Flash-class model). On paid services Google states it does not use prompts or responses to improve its products. It's cheap. The whole backlog of a few thousand CVs should cost roughly tens of USD at most, and less with Batch mode. Verify current pricing when configuring.
- **Free tiers** (Gemini free, OpenRouter `:free` models, and so on) may only be configured with `DataPolicy = TrainingAllowed`, which **forces redaction** (§3). Free-tier rate limits make them suitable for light live traffic, not the backlog.
- Rate limiting: a per-provider token bucket in the Worker. On 429, honour `Retry-After` and back off. The queue simply waits; nothing is lost. (As built: a 60-second sliding window for requests and tokens per provider; waits over 20 s return the job to the queue.)

## 2. Purposes and budgets

| Purpose | Input | Output schema | Model tier | Notes |
|---|---|---|---|---|
| `extraction` | CV text (≤ 24k chars, truncated by section priority) | `schemas/cv_extraction.v1.json` | Flash-class | Once per new document. |
| `scoring` | Redacted profile JSON plus job rubric | `schemas/fit_assessment.v1.json` | Flash-class | Per Application; re-run on rubric change. |
| `attribution` | Subject, snippet, headline, job list | `schemas/job_attribution.v1.json` | Flash-lite class | Backlog only. |
| `post_writing` | Job fields | plain text per channel | Flash-class | Doc 07. |
| `job_writing` | Job title, department, location, type, seniority | `schemas/job_text.v1.json` | Flash-class | "Write with AI" on the job form (ADR 0024). |

Every call writes `llm_usage` (tokens and computed cost). Admin → AI shows spend per day and month and per purpose, with a **monthly budget cap** setting. When the cap is reached, live items continue and backlog items pause.

## 3. Data minimization and redaction

Applied in `LlmInputBuilder` before **every** call, regardless of provider:

1. **Always removed** (contact details aren't needed by the LLM; they're extracted deterministically by regex and libphonenumber): emails, phone numbers, URLs except a LinkedIn/GitHub host marker, street addresses (heuristic), national ID-like numbers, dates of birth. On an "Address:" or "Residence:" line (also Arabic and Kurdish labels) only the city stays, plus a country or region after it, so the city of residence can be extracted ("Address: 100m Street, Erbil, Iraq" → "Address: [ADDRESS], Erbil, Iraq"). It fails closed: the whole value is removed when the last part is not letters-only and place-like, when it follows a spaced dash or slash (a "Label - value") and is not a country, when anything another rule removes touches it, or when the value is over 120 characters. The city then stays empty.
2. **Removed for `scoring`** (fairness, rule 4 in CLAUDE.md): name, gender, age or DOB, marital status, nationality, religion, photo references, health. Scoring receives only the structured profile (skills, experience, education, languages, certifications, years).
3. **Extra for `TrainingAllowed` providers:** replace the person's name with `[CANDIDATE]` (names are detected from the first lines and the email local part), and replace company names in current employment with `[EMPLOYER_n]` only if the admin enables "strict redaction".
4. As built (ADR 0012 §5): names come from a name-shaped line near the top and the email local parts; strict redaction catches "… at Company" on lines marked Present/Current, a heuristic. The fallback pair of providers is redacted for the stricter policy of the two.
5. The name for the candidate record comes from deterministic heuristics (top-of-document large-font line from extractor metadata, cross-checked with the email display name) when the provider is `TrainingAllowed`. With `NoTraining` providers the LLM may extract the name.

Unit tests must prove that no email or phone string ever reaches `ILlmProvider` (a fake provider that asserts on its inputs).

## 4. Extraction

- System prompt: `prompts/extraction.v1.md` (stored in the repo, versioned, loaded at startup, hash recorded).
- Rules in the prompt: extract only what is present, never invent; dates as `YYYY-MM` or null; normalize job titles to a short canonical form plus keep the original; skills as atomic items (e.g., "Microsoft Excel", not "Excel and Word"); compute `total_years_experience` from non-overlapping ranges; `target_roles` from objective or summary; `language_of_cv`.
- Validate the output against the JSON Schema (NJsonSchema). If invalid: one repair attempt (send the validation errors back), then mark `Failed`. (As built: `cv_documents.extraction_status` Pending | Done | Failed; Failed is not retried automatically. The prompt receives the current month in a `<context>` tag for "Present" periods.)
- **Skills canonicalization:** after extraction, map each skill to `skills` via exact match, then the synonym table, then trigram similarity ≥ 0.85. Unknown skills are created as new rows. Admin → Skills lets admins merge synonyms (e.g., "MS Excel" → "Microsoft Excel"). Changes trigger a reindex of affected candidates. (Phase 6 provides the merge API, `POST /api/admin/skills/merge`; the page comes with the candidate UI.)

## 5. General profile quality (job-independent)

`general_quality_score` 0–100 is computed **deterministically** (no LLM) from completeness and signal: has contact (10), has experience entries with dates (25), has education (15), skills ≥ 5 (15), certifications (5), languages (5), text quality/length sane (10), recency of last role (15). It is used for reservoir sorting. The formula lives in `Domain/Scoring/ProfileQuality.cs` with unit tests (exact point bands in ADR 0012 §8).

## 6. Job fit assessment

### Rubric (stored on `jobs.rubric`, edited in the job form)

```json
{
  "version": 3,
  "criteria": [
    { "id": "c1", "kind": "skill", "value": "IFRS", "importance": "must", "weight": 3 },
    { "id": "c2", "kind": "years_experience", "min": 5, "importance": "must", "weight": 3 },
    { "id": "c3", "kind": "education", "min_level": "Bachelor", "fields": ["Accounting","Finance"], "importance": "must", "weight": 2 },
    { "id": "c4", "kind": "skill", "value": "ERPNext", "importance": "nice", "weight": 2 },
    { "id": "c5", "kind": "language", "value": "English", "min_level": "Professional", "importance": "nice", "weight": 1 },
    { "id": "c6", "kind": "custom", "text": "Experience in oil & gas or refinery environment", "importance": "nice", "weight": 2 }
  ],
  "knockout": ["c1","c2"]
}
```

Kinds: `skill` and `certification` (`value`), `years_experience` (`min`, 0–50), `education` (`min_level` HighSchool | Diploma | Bachelor | Master | PhD, optional `fields`), `language` (`value`, `min_level` Basic | Intermediate | Professional | Fluent | Native) and `custom` (`text`). Importance is `must` or `nice`, weight 1–5, at most 40 criteria, and knockouts must be `must` criteria. Criterion text naming a protected attribute is rejected (rule 4, ADR 0008). Each save names the version it edited and stores version + 1.

The admin can click "Suggest rubric from job description" (LLM, `post_writing` route), then edit.

### Scoring = deterministic + LLM

1. **Deterministic pass** (`Domain/Scoring/RubricMatcher.cs`): evaluate `skill`, `years_experience`, `education`, `language` and `certification` criteria against normalized candidate data, using the skill synonym graph and title normalization. Each criterion gets `met | partial | unmet | unknown`.
2. **LLM pass** only for `custom` criteria and for `unknown` ones, plus a short evidence-based summary. Output follows `fit_assessment.v1.json`, and each criterion must quote short evidence from the CV or answer `unknown`.
3. **Final score:** `fit_score = 100 × Σ(weight × credit) / Σ(weight)` with credit met = 1, partial = 0.5, unmet or unknown = 0. If any knockout criterion is `unmet`, cap at 40 and set the `knockout_failed` flag. `fit_rating` = 1–5 stars from score bands (0–39, 40–54, 55–69, 70–84, 85–100).
4. Store `fit_breakdown` (per-criterion status, evidence and source), the rubric version, model and prompt version.
5. The UI always shows the breakdown, and recruiters can override any criterion (audited). An override recomputes the score with `source = Manual`.

As built (ADR 0012 §9): the LLM sees the profile without name, location, CV language or links, with instruction-like sentences removed; a verdict whose evidence is not found in the profile becomes `unknown`; `fit_breakdown` stores `source` (`Rules | Llm | Manual`) and each criterion's definition hash, and the score is recomputed from it alone. A job without criteria is not scored; without a scoring provider the rule-based score is stored with `llm_status: NoProvider`.

### Re-scoring

- A rubric version change enqueues background re-scoring of that job's applications. The deterministic pass is instant. LLM calls happen only for custom criteria.
- As built: re-scoring keeps manual overrides and LLM answers for criteria whose definition did not change on the same CV. Overrides: `PUT /api/jobs/{job}/applications/{id}/fit/criteria/{criterion}` (Recruiter/Admin, audited).
- **"Find matches in reservoir":** on any job, run the deterministic pass across the **whole candidate pool** (fast, no LLM). Show the top N. Optionally LLM-score the top 50 on demand.

## 7. Prompts and versions

```
/prompts
  extraction.v1.md
  scoring.v1.md
  attribution.v1.md
  post_writing.v1.md
```

Never edit a released prompt in place. Create `v2` and bump `*_prompt_version`. Keep an eval set: `tests/fixtures/eval/` (30 synthetic CVs as text, generated by `generate.py`, with expected JSON, plus injection CVs with clean twins), and `LlmEvalTests`, which runs against the real provider only when `TALENT_RESERVOIR_LLM_EVAL=1` (provider from `TALENT_RESERVOIR_LLM_EVAL_KIND`, `_BASE_URL`, `_MODEL`, `_API_KEY`, `_DATA_POLICY`), reporting field-level accuracy (ADR 0012 §12).

## 8. Future languages

- `language_of_cv` is detected in the extractor.
- The extraction prompt is told to return English-normalized values (titles, skills) and to keep originals in `*_original` fields.
- Tesseract language packs, Meili localized attributes and skills synonyms per language are configuration only. No schema change is needed to add Arabic or Kurdish later.
