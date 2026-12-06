# 05 — Search (fast is a hard requirement)

## 1. Targets (tested in Phase 11)

| Metric | Target |
|---|---|
| Search-as-you-type, server time (Meili) | p95 < 30 ms at 100k candidates |
| End-to-end API (proxy + auth + Meili) | p95 < 80 ms on LAN |
| Facet counts refresh on filter change | < 100 ms end-to-end |
| Index freshness after a CV is processed | < 5 s |
| Full reindex of 100k candidates | < 10 min |

## 2. Engine

**Meilisearch** (Community Edition), single instance, data on SSD. Postgres stays the source of truth. The Meili index is derived and fully rebuildable.

The API proxies all search calls. The Meili master key never leaves the server, and the browser never talks to Meili. Every query gets a server-enforced filter `org_id = X` (plus job access for HiringManagers). Search requests are logged at aggregate level only (no query text, since it may contain names).

## 3. Index `candidates` (one document per candidate)

```json
{
  "id": "uuid",
  "org_id": "uuid",
  "code": "C-000123",
  "full_name": "…",
  "headline": "Senior Accountant · 8 yrs · IFRS, ERPNext",
  "current_title": "Senior Accountant",
  "titles": ["Senior Accountant", "Accountant", "Accounts Payable Clerk"],
  "titles_normalized": ["accountant"],
  "target_roles": ["Finance Manager"],
  "skills": ["IFRS", "ERPNext", "Microsoft Excel"],
  "companies": ["…"],
  "education_level": "Bachelor",
  "education_level_rank": 3,
  "degree_fields": ["Accounting"],
  "institutions": ["Example University"],
  "languages": ["English", "Kurdish", "Arabic"],
  "certifications": ["ACCA"],
  "years_experience": 8.5,
  "location_city": "Sulaymaniyah",
  "applied_job_ids": ["…"],
  "applied_job_titles": ["Accountant (2024)", "Finance Officer"],
  "best_fit_score": 82,
  "general_quality_score": 74,
  "times_received": 3,
  "first_seen_at": 1704067200,
  "last_seen_at": 1733200000,
  "status": "Active",
  "tags": ["refinery-experience"],
  "has_file": true,
  "summary_text": "first ~1500 chars of CV text, contact details stripped"
}
```

Settings:
- `searchableAttributes` (ranked): `full_name`, `code`, `current_title`, `titles`, `skills`, `target_roles`, `certifications`, `degree_fields`, `companies`, `institutions`, `headline`, `summary_text`.
- `filterableAttributes`: `org_id`, `skills`, `titles_normalized`, `education_level`, `education_level_rank`, `degree_fields`, `languages`, `certifications`, `years_experience`, `location_city`, `applied_job_ids`, `best_fit_score`, `general_quality_score`, `times_received`, `first_seen_at`, `last_seen_at`, `status`, `tags`, `has_file`.
- `sortableAttributes`: `last_seen_at`, `first_seen_at`, `years_experience`, `best_fit_score`, `general_quality_score`, `times_received`.
- `rankingRules`: default plus `general_quality_score:desc` as the last tie-breaker.
- `synonyms`: generated from the `skills` canonical table plus a curated title synonym list (`accountant ⇄ accounting officer`, `js ⇄ javascript`, `hr ⇄ human resources` …), synced on change.
- `typoTolerance`: on, with `disableOnAttributes: ["code"]` and `minWordSizeForTypos {oneTypo: 4, twoTypos: 8}`.
- `faceting.maxValuesPerFacet`: 200. `pagination.maxTotalHits`: 5000.
- `proximityPrecision: byAttribute` (faster indexing; good enough here).

Do **not** index raw full CV text (bloat and PII). `summary_text` is enough for relevance. Full-text "find this exact phrase in any CV" is a separate, slower Postgres search (§5).

## 4. Sync

- Any change to a candidate or its children inserts into `search_outbox` in the **same transaction**.
- `SearchIndexerService` (Worker) polls the outbox every 500 ms, coalesces by `entity_id`, builds documents from Postgres in batches of up to 500, calls `addOrUpdateDocuments`, waits for the task, then deletes the outbox rows.
- `talent-reservoir reindex` CLI and Admin button: build into `candidates_tmp`, then `swapIndexes`, for zero downtime.
- On startup, the indexer verifies the index settings hash and reapplies settings if they changed.

## 5. Deep text search (secondary)

Postgres `tsvector` on `cv_documents.text_content` (GIN index, `english` config) plus `pg_trgm` for substrings. Exposed in the UI as an "Exact phrase in CV text" toggle. It's acceptable for this to be slower (target < 500 ms). Results are joined back to candidates.

## 6. Semantic search (Phase 7b, optional)

- Local CPU embedding model through ONNX Runtime in the Worker, e.g., `bge-small-en-v1.5` or `all-MiniLM-L6-v2` class (384 dims). Tens of milliseconds per document on CPU, free and private.
- Embed `headline + titles + skills + summary`. Store in Meili as user-provided vectors (`embedders: { default: { source: "userProvided", dimensions: 384 } }`) and use **hybrid search** (`semanticRatio` 0.3 by default, with a "Smart match" slider in the UI).
- Query embedding is done in the API (the model is loaded once, as a singleton).
- The same embeddings power subject clustering for backlog attribution (doc 03 §7) and "similar candidates".

## 7. Query API

`POST /api/search/candidates`

```json
{
  "q": "ifrs accountant",
  "filters": {
    "skills": ["ERPNext"], "skillsMode": "all",
    "educationMinRank": 3, "degreeFields": ["Accounting"],
    "yearsMin": 3, "yearsMax": 10,
    "languages": ["English"], "jobIds": [], "status": ["Active"],
    "receivedFrom": "2024-01-01", "receivedTo": null,
    "minFitScore": null, "tags": []
  },
  "sort": "relevance" | "<sortable field>:desc" | "<sortable field>:asc",   // e.g. "years_experience:asc"; empty values last
  "facets": ["skills", "education_level", "languages", "location_city", "titles_normalized"],
  "page": 1, "pageSize": 25,
  "semanticRatio": 0
}
```

Response: hits (with `_formatted` highlights), facet distribution, total estimate, and `processingTimeMs`. Saved searches per user (`saved_searches` table: name and JSON). Alerts ("email me new matches daily", Phase 12): a daily digest of counts and links, no names, plus an in-app "new" count; see ADR 0020.

## 8. Tests

- Integration tests (Testcontainers Meili) for filter correctness, org isolation (a candidate from org B is never returned to org A), and HiringManager job scoping.
- SearchBench (Phase 11, ADR 0018): generates 100k synthetic candidates, runs 1,000 random queries and reports p50/p95/p99. Must meet §1.
  - It is a gated integration test, `SearchBenchTests`, not a separate `tools/` program. That way it reuses the real API pipeline and the Testcontainers Postgres and Meilisearch.
  - Run it with `TALENT_RESERVOIR_SEARCH_BENCH=1 dotnet test tests/TalentReservoir.IntegrationTests --filter SearchBench` (optionally `_COUNT`). The report goes to the test output and `$TMPDIR/talent-reservoir-searchbench.txt`.
  - Result on 2026-12-05 (development workstation, 100,000 candidates):

    | Metric | Measured | Target |
    |---|---|---|
    | Meilisearch p95 | 7 ms | < 30 ms |
    | API p95 | 16.9 ms | < 80 ms |
    | Facet refresh p95 | 32 ms | < 100 ms |
    | Freshness, max | 1.7 s | < 5 s |
    | Full reindex | 211 s | < 600 s |

    Re-run it on the production VM after deployment.

## 9. As built (Phase 7, ADR 0013)

- **Keys:** the API holds a search-only Meili key (`meili_search_key`, derived from the master key). Only the Worker holds the master key.
- **`talent-reservoir reindex`:** queues a full rebuild (into `candidates_tmp`, then a swap) that the Worker runs. The CLI waits for it.
- **The Admin button** (Admin → Pipeline) rewrites only the admin's own org in the live index.
- **One writer at a time:** indexing and rebuilds share a Postgres advisory lock, so changes made during a rebuild are applied after it.
- **Settings and synonyms:** applied on Worker start and re-checked every minute by hash.
- **Extra document fields:** `indexed_at` and `applied_jobs` (`{id, label}`). `id` and `code` are filterable.
- **Code queries:** a query shaped like a candidate code is an exact code lookup.
- **Highlights:** returned as text segments, never HTML.
- **HiringManagers:** see only applicants to their jobs. Job filters are intersected with their jobs, and `best_fit_score` is hidden from them and not filterable or sortable.
- **Deep text search** (`POST /api/search/text`):
  - `phrase` mode (english tsvector of the first 100,000 characters) or `contains` mode (trigram, at least 4 characters);
  - 3 s per command, then 422 `search_too_broad`;
  - 30 searches a minute per user.
- **Saved searches:** `GET`, `POST`, `PUT` and `DELETE` on `/api/search/saved`, private to their owner, up to 100 per user. `POST /api/search/saved/{id}/seen` clears a search's "new" count; alerts on up to 20 per user (ADR 0020).
- **Export:** `POST /api/candidates/export` takes the search body and returns CSV (Admins and Recruiters; ADR 0020).
- **Not built yet:** Phase 7b (§6).

