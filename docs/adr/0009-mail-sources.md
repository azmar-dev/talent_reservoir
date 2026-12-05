# ADR 0009 — Mail sources: Graph sync, credentials, connection tests and duplicates

- Status: Accepted
- Date: 2026-12-04

## Context

Phase 3 connects CV mailboxes (doc 03 §1, doc 10). Several points were open or needed correcting:

- where the "Test connection" call runs, given that the API has no egress (ADR 0003);
- how credentials are split, so that the API never decrypts them;
- how a sync stays consistent when it is interrupted or the settings change mid-way;
- how the "same email in two mailboxes" rule is stored;
- what Graph needs to be limited to the CV mailboxes.

## Decision

1. **Connection tests run in the Worker.**
   - The API marks the source `test_status = Pending`. The Worker's `MailPollingService` claims pending tests every 2 s (`SKIP LOCKED`, with a lease) and writes back the result. The SPA polls the source while the test is pending.
   - A result is stored only if the test request has not changed since it started.
   - This uses columns on `mail_sources` rather than `pipeline_jobs`. The queue arrives in Phase 4, and ADR 0003's `GET /api/jobs/{id}` would collide with the job-openings API anyway. Later queued actions should poll under `/api/tasks/{id}`.
2. **Credentials.**
   - The tenant ID and client ID are plain columns (`tenant_id`, `client_id`). Only the client secret or the PKCS#12 certificate is encrypted with Data Protection (`config_encrypted`).
   - The Data Protection purpose includes the org and source ids, so copied ciphertext does not decrypt.
   - The API only encrypts, and an update with an empty secret keeps the stored one. Decryption happens in the Worker only. An architecture test checks that the API references no mail provider and no decryption.
   - Responses carry a non-secret `credential_summary` ("Certificate 1A2B3C4D…, expires 2027-05-01").
   - Creating a source, or changing its credentials, needs step-up (doc 06 §5).
3. **Certificate authentication** uses a signed client assertion (PS256, `x5t#S256`), so no private key leaves the server. Client secrets are also accepted.
4. **Graph endpoints are server configuration** (`TALENT_RESERVOIR_GRAPH_URL`, `_GRAPH_LOGIN_URL`, https only), never admin input.
   - `@odata.nextLink` and `@odata.deltaLink` are followed only when they point at the configured Graph host and API version (SSRF guard).
   - Only `GET` requests are sent to Graph (rule 6), apart from the token request to the sign-in endpoint.
5. **Sync.**
   - The folder's message delta query uses `Prefer: odata.maxpagesize=100` (delta ignores `$top`) and `Prefer: IdType="ImmutableId"`, so ids survive moves between folders.
   - Each page is stored together with its next/delta link in one transaction. An interrupted sync therefore resumes from the last stored page, and a re-run stores nothing twice (unique `(source_id, provider_message_id)`).
   - A pass is limited to 10 pages; a backlog continues in the next pass.
   - `410 Gone` (expired delta token) starts a full enumeration, and the unique keys make it a no-op for stored mail.
   - `@removed` entries are ignored: mail that was deleted or moved in the mailbox stays in our database.
   - Throttling: retries on 429/503/504 and network errors with exponential backoff, honouring `Retry-After` (Microsoft.Extensions.Http.Resilience).
   - Failures are stored in `last_error` with a safe message: the status, Graph error code and AADSTS number, and never the description or a secret. The next poll backs off 1, 2, 4… minutes, up to 30.
6. **Settings changes.**
   - Changing the mailbox, folder or credentials bumps `config_version`, disables the source and requires a new passing test. A mailbox or folder change also clears the sync position and `backfill_before`.
   - The Worker's writes are conditional on `config_version`, so a sync that started before the change cannot store the old mailbox's position.
   - Enabling requires a successful test.
   - `backfill_before` is set when a source is first enabled.
7. **Modes:** `Both` (default) keeps every message. `Live` keeps only messages received on or after `backfill_before`, and `Backfill` keeps only earlier ones. Messages before `backfill_before` are `is_backlog` and are not live-attributed; backlog attribution (doc 03 §7) handles them.
8. **The same email in two mailboxes** is stored once per source, so the per-source unique key and re-runs stay simple. Later copies point at the first copy through `duplicate_of_id` (same org, enforced with a composite foreign key) and get no attribution or attachment work. Later phases process only rows where `duplicate_of_id IS NULL`.
9. **Attachments.** In Phase 3, a sync lists attachments to fill `attachment_count`: non-inline file attachments, plus the files inside attached emails (`itemAttachment`, expanded through Graph JSON, depth ≤ 2). Inline images count only when there is nothing else.
   - Downloading, hashing and scanning start in Phase 4. `OpenAttachmentAsync` streams `$value` for top-level files and decodes `contentBytes` (≤ 25 MB) for nested ones.
   - The Worker never parses MIME (rule 1), so `.eml` `$value` content of item attachments is not used.
10. **Live attribution** uses the Phase 2 resolver (ADR 0008 §3), now `JobCodeResolver`, which is shared by the API's subject tester and the Worker. It tries the subject, then the body preview. Several different jobs at the same confidence count as ambiguous and give no match ("Needs attribution").
11. **Permissions (doc 03 §1.1 correction):** with RBAC for Applications, `Mail.Read` must **not** be consented in Entra ID. Entra grants are tenant-wide and are added to the Exchange-scoped grant, not narrowed by it. `deploy/README-graph.md` gives the steps.
12. **Only Microsoft 365 sources can be created** until Phase 12. Gmail was added in Phase 12 (ADR 0019); IMAP is a stub until Phase 13.

13. **Security review (2026-12-04):** no Critical findings. The fixes:
    - **H1, one email must never block a mailbox.** Provider text is cleaned with `MailText`: controls and bidi/invisible marks removed, lone surrogates replaced, and text cut at whole characters. Malformed JSON items are skipped. If a message's attachments cannot be listed, it is stored with `attachments_listed = false`, and Phase 4 lists them again. If the database refuses a page, its messages are stored one by one and the position still advances.
    - **M1, memory.** Graph responses are buffered up to 64 MB at most. An attached email over 30 MB is not expanded. A nested file needs a known size of 25 MB or less, and its base64 length is checked before decoding.
    - **M2, step-up.** Changing the mailbox address or folder needs step-up, like changing the credentials.
    - **M3, permission scope.** The connection test fails if the access token carries tenant-wide mail roles (`Mail.*`, `MailboxSettings.*` and similar). Those roles mean Entra consent was granted, which can read every mailbox.
    - **Low findings:**
      - Redirects are not followed.
      - Sources are claimed one at a time. Each page renews the lease, and a pass stops if the lease was lost.
      - Tests and syncs run in separate loops.
      - A copy needs the same Message-ID and the same sender.
      - Attachment listing is capped at 20 pages.
      - Certificate inspection moved to `CertificateInspector`, and the architecture test forbids the token provider in the API.
      - `RemoteMessage` and `RemoteAttachment` print ids only.
      - Changing the mode re-reads the folder; messages already stored are skipped.

## Consequences

- The Worker polls every 2 s for tests and every 15 s for due syncs (each source every `TALENT_RESERVOIR_MAIL_POLL_SECONDS`, default 60). New mail is stored within about 75 s of arriving.
- Listing attachments costs one extra Graph call per message with attachments. This is acceptable at this volume (thousands of messages a year).
- Stored subjects and senders are personal data. They are shown to Admins only on the Mail sources page and are never logged (rule 9).
