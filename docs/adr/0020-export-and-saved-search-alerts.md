# ADR 0020 — Candidate CSV export and saved-search alerts

- Status: Accepted
- Date: 2026-12-05

## Context

Phase 12 adds "CSV export, saved-search alerts" (doc 10). Doc 06 §4 allows Admins and Recruiters to export, with Recruiters capped at 500 rows. Doc 05 §7 leaves "alert me when new candidates match" for later. The owner decided on 2026-12-05:

- Exports include email and phone, for both roles.
- Alerts are a daily email digest with counts and links only, no candidate names, plus an in-app "new" count.

## Decision

### Export

1. `POST /api/candidates/export` takes the same body as the search (`SearchRequest`, same validator), so the file is exactly what the screen shows. The policy is `RecruiterOrAdmin`; HiringManagers get 403.
2. Rows come from the search index, page by page. The limit is 500 for Recruiters, and the search's 5,000-result limit for Admins.
   - Email, phone and country come from Postgres, the system of record; contacts are not in the index.
   - The `X-Export-Rows` and `X-Export-Total` headers tell the UI when the file was cut short.
3. The file is CSV (RFC 4180, CRLF, UTF-8 with BOM so Excel reads Arabic and Kurdish). It is built in memory, at most about 5,000 short rows.
   - Every cell is quoted, so a `;` in CV text cannot start a new cell where spreadsheets split CSV on `;`.
   - Every cell goes through `Csv.Cell` (doc 06 §9): a cell whose first visible character is `=`, `+`, `-`, `@`, tab, CR, LF or their full-width forms gets a leading `'`. All leading Unicode whitespace and format characters are looked past.
   - Phone numbers (`+…`) therefore read `'+…`. That is accepted: safety wins over looks.
   - The audit-log export uses the same `Csv` class (one implementation).
4. Each export is audited as `candidate.exported` with rows, total, truncated, whether text was searched, the filter keys used (names, not values) and the sort. It never records names, the query text or filter values (rule 9). The response is `Cache-Control: no-store`.
   - Recruiters may export 10 times in any 24 hours, counted from the audit log, so the 500-row cap cannot be walked round with many small slices. Admins are not limited.

### Alerts

5. A saved search can have `alert_enabled` set, up to 20 per user. New columns:
   - `alert_since`: the digest watermark;
   - `alert_sent_on`: the owner's local date of the last digest pass;
   - `seen_at`: when the owner last opened the search.
   Turning the alert on, or changing the query, resets both counters to now, so older matches are not "new".
6. **"New"** means received (`last_seen_at`) at or after the watermark: a new candidate, or a returning one who sent a CV again.
   - The index keeps whole seconds and the filter is inclusive. A CV arriving in the same second as the watermark may be counted twice, but is never missed.
7. **Counting runs as the owner** (`SearchViewer` from their role). A HiringManager's counts stay within their jobs, and role or job changes apply on the next count.
8. **Digest.** The Worker's `SavedSearchDigestService` runs every 15 minutes. The system query lists the orgs that have alerts; each pass then runs under that org's tenant.
   - It covers active users whose local time (their time zone, else the org's) is past 07:00 and who have alerting searches not yet done today.
   - It counts each search since its watermark, queues **one** email when anything is new (nothing on quiet days), and moves `alert_sent_on` and the watermark. The email and the watermark changes are one transaction, so a re-run sends nothing twice.
   - `alert_sent_on` is a concurrency token: when two passes overlap (two Workers), the second save fails and that user is skipped, so no email goes out twice.
   - Failures are isolated per user: search down, a stored query that no longer reads, a lost race.
   - The watermark stays 1 minute behind now, because the index trails Postgres by seconds.
   - If search fails, that user waits for the next pass.
9. **Email content:** per search, the search's name (the user's own text, HTML-encoded), a count, and a link `/candidates?saved=<id>`. It holds no candidate data.
10. **In the app:** `GET /api/search/saved` adds `newCount` for alerting searches, counted since `seen_at`. If search is down, the counts are null and the list still loads.
    - `POST /api/search/saved/{id}/seen`, owner only, clears the count. The UI calls it when a search is opened from the list or from a digest link.

## Consequences

- Listing saved searches runs one count query per alerting search, at most 20, each a `limit 1` Meili query of a few milliseconds.
- An exported file holds personal data outside the app. Only the audit trail and the in-app help ("keep it on company storage, delete it when done") cover it afterwards.
- Known limits, accepted:
  - Two parallel requests can briefly take a user past 20 alerts (check, then insert). The cost is only extra counting.
  - Listing runs the counts one after another. That is fine at this scale.
- No new dependencies.
