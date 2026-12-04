# ADR 0013 — Search: index, sync, scoping and keys

- Status: Accepted
- Date: 2026-12-04

## Context

Phase 7 (doc 10) builds doc 05: the Meilisearch `candidates` index fed from Postgres through `search_outbox`, the search API with org and HiringManager scoping, saved searches, and the Postgres deep text search. This records what doc 05 leaves open and where the build deviates from it. Phase 7b (local embeddings, hybrid search, similar candidates) is optional and not built yet.

## Decision

1. **One index for every org.**
   - `candidates` holds every org's documents. Every query carries `org_id = <tenant>` as its first condition, added on the server (doc 05 §2).
   - **Filter strings:** user values are always quoted with `\` and `"` escaped and control characters removed. Numbers are formatted invariantly. Statuses, facets and sorts come from allow-lists.
   - **Synonyms are index-wide:** curated generic groups (`js ⇄ javascript`, `hr ⇄ human resources`…) plus every org's skill-synonym groups (skill merges, ADR 0012). This is vocabulary only and never returned, but one org's merges expand another org's queries. Revisit when a second org is added.
   - **Fields:**
     - The document adds `indexed_at` (filterable), which a per-org rebuild uses.
     - It also adds `applied_jobs`, a list of `{id, label}`, so a job id and its label can never be paired wrongly.
     - `id` and `code` are filterable.
2. **Sync (doc 05 §4).**
   - **Outbox claim:** the Worker's `SearchIndexer` reads `search_outbox` across orgs with raw SQL (allow-listed in `SystemJobs`: routing columns and ids only), grouped by candidate. It builds each org's documents under that org's tenant context and writes them.
   - **Cleanup:** it then deletes exactly the outbox rows it read. Rows committed meanwhile wait for the next pass.
   - **Idempotent:** a document is always built from the candidate's current state. A candidate that is merged or gone is deleted from the index by `org_id` and `id` together.
   - **Rejected documents:** a document Meili rejects for a document-specific reason (`invalid_document_*`, `missing_document_*`…) is logged by id and skipped until the next rebuild. Any other failure is retried, so nothing is silently dropped.
   - **Timing:** a pass runs every 500 ms when idle and back to back while busy, backing off up to 30 s on errors. The measured freshness in the integration test is well under the 5 s target.
   - **Settings:** index settings, synonyms included, are applied on Worker start and re-checked every minute by hash, so a skill merge reaches the synonyms within a minute. Doc 05 said "on startup". The hash is kept in memory, and Meili treats an unchanged settings update as a no-op.
   - **Job renames:** renaming a job queues its applicants, whose documents show the job title.
3. **One writer at a time.**
   - **The lock:** indexing and rebuilds take a Postgres session advisory lock, held on an unpooled connection and released explicitly.
   - **During a rebuild:** the indexer skips its passes while a rebuild holds the lock. Outbox changes therefore wait and are applied to the new index after the swap, never lost to the old one.
   - **A busy lock:** a rebuild waits up to 10 s for it, then its job runs again later. A rebuild job never gives up because Meili or the database is briefly unavailable.
4. **Rebuilds (deviation from doc 05 §4).**
   - **`talent-reservoir reindex` (CLI):**
     - Queues `search.rebuild_all`, which the Worker runs: every org into `candidates_tmp`, then `swap-indexes`, then the old index is deleted. The CLI waits for the result.
     - The Worker runs it because only the Worker holds the master key (§5).
     - The queue row belongs to one org because the table requires one, but the job covers all orgs, each under its own tenant.
   - **Admin → Pipeline "Rebuild index":**
     - Queues `search.reindex` for the admin's own org. It rewrites that org's documents in the live index, then deletes that org's documents with an older `indexed_at`.
     - No downtime and no effect on other orgs. Doc 05 had the Admin button do the full swap.
5. **Keys (doc 05 §2).**
   - **The API:** holds only a search-only key (action `search`, index `candidates`), never the master key. The Worker holds the master key.
   - **How the API gets its key:**
     - Meilisearch derives a key's value as `hex(HMAC-SHA256(master key, uid))`. The key uid is fixed in the code (`MeiliKeys.SearchKeyUid`, not organization-specific).
     - `gen-secrets.sh` writes the value as the `meili_search_key` secret, and the Worker creates the key in Meilisearch on start.
     - An integration test checks the derivation against a real Meilisearch.
   - **Both Meili HTTP clients** refuse redirects.
6. **Search API (doc 05 §7).**
   - **Endpoints:** `POST /api/search/candidates` for anyone signed in.
   - **Highlights:** returned as text segments `{text, match}` built from private-use markers. They are never HTML, and the markers are stripped from indexed text, so a CV cannot forge a highlight.
   - **Code lookups:** a query shaped like a candidate code (`C-000123`) is an exact `code` filter. Meili would otherwise split it and match every code on "C".
   - **Errors and logging:** Meili errors become 503 `search_unavailable`. Only hit counts and timings are logged, never the query text.
   - **Limits:**
     - `q` ≤ 200 characters.
     - Up to 20 values per filter list.
     - `pageSize` ≤ 100.
     - `page × pageSize` ≤ 5,000 (`maxTotalHits`).
     - Dates between 1990 and 2200.
   - **`semanticRatio`** is not accepted until Phase 7b.
7. **HiringManagers (doc 06 §6).**
   - **What they see:** only candidates who applied to their assigned jobs (an `applied_job_ids IN […]` condition). A HiringManager with no jobs gets nothing.
   - **Job filters:** a job filter is intersected with their jobs, so another job's id reveals nothing.
   - **Scores:** `best_fit_score` spans every job, so HiringManagers never see it and cannot filter or sort by it.
   - **Hits:** list only their own jobs.
   - **Deep text search:** uses the same scope.
8. **Deep text search (doc 05 §5).**
   - **Index:** `cv_documents.search_vector` is a stored generated `tsvector` (english) of the first 100,000 characters (a tsvector is limited to 1 MB), with a GIN index. A trigram GIN index on `text_content` serves substrings.
   - **`POST /api/search/text`:**
     - `phrase` mode (default) uses `phraseto_tsquery`, ranked, with a `ts_headline` snippet.
     - `contains` mode is a literal case-insensitive substring of at least 4 characters, with LIKE wildcards escaped.
   - **Protecting Postgres:** each command may run 3 s; past that the answer is 422 `search_too_broad`. Each user may run 30 searches a minute.
   - **Results:** candidates, with a marked snippet.
9. **Saved searches:**
   - **Table:** `saved_searches(id, org_id, user_id, name citext, query jsonb, created_at, updated_at)`. A name is unique per user, and each user can keep up to 100.
   - **Owner only:** they are private to their owner. Other users get 404, never 403.
   - **Validation:** the stored query is validated like a live search. A duplicate name is 409, also when two saves race.
10. **Admin.** `GET /api/admin/search` returns availability, changes waiting in the outbox, the org's indexed candidates and whether a rebuild is queued. Admin → Pipeline shows these with a "Rebuild index" button. Requesting a rebuild is audited as `search.reindex_requested`.

## Consequences

- Search keeps working while either kind of rebuild runs. Outbox changes are applied after a rebuild, so freshness pauses for its duration.
- **Protected attributes:** `summary_text` (the start of the CV, contacts removed) and deep text search make words in CVs searchable, including words about protected attributes. Rule 4 covers scoring only. The search UI (Phase 8) should say that search terms must not target protected attributes.
- **Dependencies:** none added. Meilisearch is called over plain HTTP.
- **Left for later:**
  - Phase 7b (embeddings, hybrid, similar candidates);
  - the search UI (Phase 8);
  - the 100k-candidate benchmark (`tools/SearchBench`, Phase 11);
  - saved-search alerts (Phase 12).
