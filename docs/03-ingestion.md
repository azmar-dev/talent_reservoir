# 03 — Ingestion: Mail → Safe Files → Documents → Candidates

## 1. Mail source abstraction

```csharp
public interface IMailSource {
    MailSourceKind Kind { get; }
    Task<SyncBatch> FetchChangesAsync(MailSourceConfig cfg, SyncState state, CancellationToken ct); // new/changed messages + next state
    Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig cfg, string messageId, CancellationToken ct);
    Task<Stream> OpenAttachmentAsync(MailSourceConfig cfg, string messageId, string attachmentId, CancellationToken ct);
    Task<ConnectionTestResult> TestAsync(MailSourceConfig cfg, CancellationToken ct);
}
```

All sources are **read-only**. Admins add, edit, test and enable sources in the UI. Credentials are stored encrypted (Data Protection) in `mail_sources.config_encrypted`.

### 1.1 Microsoft Graph (Exchange Online), implemented first

- Entra ID app registration with client credentials (certificate preferred over secret). **`Mail.Read` is granted only through Exchange RBAC for Applications, never consented in Entra ID**: an Entra grant is tenant-wide and is added on top of the scoped one (ADR 0009 §11).
- **Restrict the app to the CV mailboxes only** using *RBAC for Applications in Exchange Online* (a management scope that includes only those mailboxes, assigned the `Application Mail.Read` role). Without this, `Mail.Read` grants access to every mailbox in the tenant. This is documented in `deploy/README-graph.md` as a one-time admin task with the exact PowerShell.
- Sync: `GET /users/{address}/mailFolders/{folder}/messages/delta?$select=id,internetMessageId,subject,from,receivedDateTime,hasAttachments,bodyPreview` with `Prefer: odata.maxpagesize=100` and `Prefer: IdType="ImmutableId"`. Persist the `@odata.nextLink` / `@odata.deltaLink` in `sync_state` together with each stored page, and follow links only on the configured Graph host. `410 Gone` restarts the enumeration. Poll every 60 s (`TALENT_RESERVOIR_MAIL_POLL_SECONDS`). Webhooks aren't possible because the server isn't publicly reachable. Details: ADR 0009.
- Attachments: `GET /messages/{id}/attachments`. For `fileAttachment`, stream `/attachments/{aid}/$value` (handles files over 3 MB). For `itemAttachment` (a forwarded email inside an email), expand it recursively with depth ≤ 2 and treat its file attachments as belonging to the outer message. Skip inline images (`isInline = true`) unless they are the only attachment and are a supported image type.
- Throttling: honour `Retry-After` on 429/503 and use the Polly retry pipeline.
- Backfill: an initial run without a deltaLink enumerates the full folder (100 per page). The default is `mode = Both`, and `backfill_before` is the moment the source was first enabled.

### 1.2 Gmail API

- Workspace: service account with domain-wide delegation, scope `gmail.readonly`, impersonating the mailbox. Personal Gmail (or Workspace without a service account): OAuth installed-app flow done once by an admin in the UI (loopback redirect, PKCE; the admin pastes the address the browser lands on). The refresh token is stored encrypted. Details: ADR 0019.
- Sync with `users.history.list` from the stored `historyId` (`messageAdded` and `labelAdded` for the configured label). The first run notes the profile's `historyId`, then lists the label with `messages.list`. An expired position (404) lists the label again; stored messages are skipped.
- The "folder" is a Gmail label: `INBOX` or a user label found by name. Message structure comes from `messages.get` as JSON (`format=full`, body data excluded), so nothing parses MIME (rule 1). Attachments are addressed by part ID, because Gmail's attachment IDs change between reads; files inside an attached email (`message/rfc822`) count, depth ≤ 2.

### 1.3 Generic IMAP (MailKit)

- TLS required (993, or STARTTLS on 143; a server without STARTTLS fails rather than sending the password in the clear). **App password only** (ADR 0022): XOAUTH2/OAUTHBEARER are removed before authenticating; Outlook.com, which now needs OAuth, is not supported.
- Server certificates must validate normally, or match a SHA-256 fingerprint an admin pinned (step-up, audited; for Proton Mail Bridge or an internal CA). A failed test stores the seen fingerprint so the UI can offer it.
- Only public addresses on ports 993/143, resolved once and connected by IP (no DNS rebinding); private/internal hosts only if listed in `TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS` (`host` for 993/143, `host:port` for one other port; ADR 0022). Every server call has a 5-minute deadline.
- State is `UIDVALIDITY` plus the last processed `UID`; the provider message id is `tag:uidvalidity:uid`, the tag a hash of server, user and folder. If UIDVALIDITY changes, rescan from UID 1; stored rows of the same source read under other numbers are found by Message-ID and sender and their provider id is updated, so nothing is duplicated. During that rescan, mail without a Message-ID received before the last read is skipped. A new host or user name starts the source from scratch, like a new address.
- No IDLE (ADR 0022): polling at the normal interval.
- Structure comes from `ENVELOPE` + `BODYSTRUCTURE`; the preview is the first 4 KB of the text part (`BODY.PEEK[n]<0.4096>`, decoded); attachments are fetched by part section. Nothing parses MIME (rule 1); attached emails count to depth 2.
- **Read-only (rule 6):** open folders with `EXAMINE` (read-only select), never `SELECT`. Fetch bodies and attachments with `BODY.PEEK[...]` only; a plain `BODY[]` fetch sets `\Seen`. Never call `STORE`, `COPY`, `MOVE`, `EXPUNGE`. An integration test (GreenMail) asserts that flags are unchanged after a sync.

### 1.4 Message handling

For each new message:
1. Insert `mail_messages` (unique on `(source_id, provider_message_id)`, so re-runs are no-ops).
2. Use the provider's received time as `received_at` (`receivedDateTime` / `internalDate` / `INTERNALDATE`), never the Date header.
3. **Job attribution:**
   - **Live mode:** match the regex from doc 02 §Job code against the subject, then the body snippet. A match gives `Exact` or `Probable`. Otherwise use `None`, and the application is created as `Unassigned` (shown in the "Needs attribution" inbox).
   - **Backlog mode** (`received_at < backfill_before`): see §7.
4. If the same `internet_message_id` already exists from another source (the same email sent to both mailboxes), link the attachments to the existing logical submission and don't create duplicate applications.
5. Ignore messages that have no supported attachments, but still record them (`attachment_count = 0`) for completeness. Optional rule: if a message has no attachment but contains a CV link (Google Drive, Dropbox), flag it for manual handling. Never auto-download links.

## 2. Accepted file types

Allow-list by **magic bytes** (detected in .NET with `MimeDetective` or a small signature table, never by extension or declared MIME):

| Type | Notes |
|---|---|
| PDF | Most common. |
| DOCX, DOC, RTF, ODT | Converted by LibreOffice in the sandbox. |
| DOCM, XLSM, any macro-enabled format | **Rejected** (`Rejected: MacroEnabled`). |
| JPG, PNG, TIFF, HEIC, WEBP | OCR path. Multi-image messages are combined into one document if they all come from one message and no PDF is present. As built (ADR 0010): HEIC is rejected for now (no permissively licensed decoder) and combining images waits for Phase 5. |
| TXT | Accepted. |
| ZIP | Not built yet (ADR 0010). Optional, off by default. If enabled: max 10 entries, max depth 1, ratio check (uncompressed ≤ 20× compressed, total ≤ 50 MB). Entries go through the full pipeline. |
| Anything else | `Rejected: UnsupportedType`. Recorded and visible to admins. |

Limits: 25 MB per file, 50 pages max processed (configurable), 60 s extraction timeout.

## 3. Threat pipeline

1. **Download** the stream into `cv-quarantine` under key `org/<org_id>/sha256/<aa>/<sha256>`. The SHA-256 is computed while streaming. If `stored_files` already has `(org_id, hash)` with `av_status = Clean`, skip straight to §5 (dedup).
2. **Type check** (magic bytes plus allow-list) as in §2.
3. **ClamAV scan** with `INSTREAM` to clamd. Enable `ScanPDF`, `ScanOLE2`, `AlertOLE2Macros yes`, `AlertBrokenExecutables yes`, `AlertEncrypted yes` (password-protected files are flagged and need manual review). freshclam updates run hourly.
   - As built (ADR 0010): `AlertEncryptedDoc yes`. `Heuristics.Encrypted.PDF` alone continues to the extractor, because ClamAV flags every encrypted PDF, even "protected from editing" CVs that open without a password (it scans those in full). A PDF that needs a password is `Rejected: Encrypted`, and its file is marked not scannable (`av_status = Error`).
   - Infected → `av_status = Infected`. The bytes stay in quarantine and are never served. Admins are alerted in the UI and the event is audited.
   - Scan error or timeout → retry, then `Failed` (admin-visible).
4. **Extraction in the sandbox** (`extractor`, see §4) produces a **sanitized PDF** and **plain text**.
5. Store the sanitized PDF in `cv-clean`. The original stays in `cv-quarantine` (admin-only download), and is archived or purged per §8.

Defence in depth: even a file AV marks clean is only ever opened inside the sandbox. Users only ever see the sanitized PDF, which is re-rendered from rasterized pages or text so it can't carry scripts, embedded files or links.

## 4. Extractor sidecar (Python)

- FastAPI. `POST /images/normalize` re-encodes branding images to clean PNGs (ADR 0007). `POST /extract?max_pages=N` takes the raw bytes in the body and answers `{status: ok, kind, text, text_normalized, pages, pages_processed, language, ocr_used, warnings[], metadata{author?, created?}, pdf_base64}` or `{status: rejected, reason, message}`; `503` on a timeout or crash (the Worker retries). As built, no presigned URLs: the extractor needs no S3 access (ADR 0010).
- Container hardening: non-root UID, `read_only: true` with a tmpfs `/tmp`, `cap_drop: [ALL]`, `no-new-privileges`, seccomp default, memory limit 1.5 GB, pids limit, and **internal-only network** shared with the worker only (ADR 0010). Each extraction runs in a child process with resource limits and a 60 s timeout that kills the whole process group.
- Per request:
  - DOC/DOCX/RTF/ODT → LibreOffice headless (`soffice --headless --convert-to pdf`) in a fresh per-request user profile directory, macros disabled, with a timeout.
  - PDF → PyMuPDF. Extract text in layout-preserving reading order (blocks sorted by column detection). If the text layer is nearly empty (< 200 chars or > 30 % garbage glyphs), rasterize the pages at 300 dpi and OCR with Tesseract (`eng` now; language packs are config-driven for future Arabic or Kurdish).
  - Images → Tesseract OCR, then assembled into a PDF.
  - **Sanitized PDF:** rebuild a new PDF from rendered page images (JPEG q=80, 150 dpi) with an invisible text layer from the extracted text. This strips JavaScript, attachments, forms and links. The result is compact and safe for pdf.js.
- Text normalization (returned separately as `text_normalized`): NFKC, lowercase, collapse whitespace, strip punctuation. Used for hashing and simhash.

## 5. Deduplication and candidate resolution

Run in order and stop at the first decisive result:

1. **Exact file:** `file_sha256` already in `cv_documents` → reuse that document. **No re-extraction, no LLM call.** Create or attach an Application and add a row to `application_messages`.
2. **Same text:** `text_normalized_sha256` match (for example, the same CV re-exported) → treat as the same document (link the new file to it in `cv_document_files`). No LLM call.
3. **Near-duplicate text:** 64-bit SimHash Hamming distance ≤ 3 against the candidate pool (indexed lookup by bands) → same person, new version. Create a new `cv_document` with LLM extraction (content changed slightly), assign it to the existing candidate, and make it primary if newer.
4. **Identity match after extraction:** normalized email (lowercase, strip `+tags` for Gmail), phone (E.164 via libphonenumber-csharp, default region from org `default_phone_region`), or LinkedIn URL matches `candidate_identifiers` → attach to that candidate. Conflicts (email matches A, phone matches B) are recorded in `candidate_conflicts` for manual merge, never auto-merged.
5. Otherwise, create a new Candidate.

Then update `candidates.times_received`, `last_seen_at` and tags (jobs aimed), and enqueue a search outbox upsert.

As built (ADR 0011):
- Steps 1–2 happen in `attachment.extract`; steps 3–5 in `attachment.resolve`, under a per-org lock.
- Text matching needs at least 300 normalized characters.
- Identity uses only the top 2,500 characters of the CV, with at most 2 values per kind, so referees are not matched.
- The strongest identifier wins (email, LinkedIn, phone, GitHub), and the rest become conflicts.
- ~~A document with no other match joins the candidate of another attachment of the same email.~~ Replaced by ADR 0027: each document is first typed (CV, supporting, business) by local rules and a quick AI check; only CVs make candidates, other documents join the CV's person in the same email, and an email with no CV makes none.

Manual tools for admins: **Merge candidates** (moves documents, applications and identifiers; keeps `merged_into_id`; audited) and **Split document** into a new candidate.

## 6. After extraction

LLM extraction (doc 04) runs only for new documents (cases 3 and 5 above). Scoring runs per Application whenever the Application has a job, or when the job's rubric version changes (re-score in the background).

## 7. Backlog import (historical emails without Job IDs)

Goal: each historical submission gets a received date, the source mailbox and a best-effort job attribution, with a human-in-the-loop UI to confirm.

1. Admin connects sources with `mode = Both`. The backfill enumerates everything before `backfill_before`.
2. Every message goes through the full threat, extraction, dedup and LLM pipeline exactly like live mail, so candidates are created regardless of attribution.
3. **Attribution assistant** (Admin → "Backlog attribution"):
   - **Subject clustering:** normalize subjects (strip `RE:`/`FW:`, names, numbers, dates, emails), embed them (local embedding model, doc 05 §6) or use trigram similarity, and cluster with agglomerative clustering at a similarity threshold. Show clusters like "Accountant application (214 emails, Jan–Mar 2024)".
   - Admin creates **Legacy jobs** (`status = Legacy`, with a date range) or picks existing jobs and maps whole clusters to them in one click. Cluster phrases are saved as `legacy_aliases` so future runs auto-match.
   - **LLM inference** for unclustered or ambiguous items: send the subject, the body snippet (redacted), the candidate's headline and recent titles, the received date, and the list of legacy and real jobs open around that date. Ask for `{job_id|null, confidence}` (`schemas/job_attribution.v1.json`). Auto-apply when confidence ≥ 0.8 with `attribution = Inferred`. Everything else stays `Unassigned`.
   - Items that remain unassigned still live in the reservoir and are searchable. The "target role" from the CV itself is available as a search facet.
4. The backlog runs at low priority (a separate queue lane) so live CVs are never delayed. For LLM steps, use the provider's **Batch API** when available (cheaper, no rate-limit pressure). See doc 04 §2.
5. **As built (ADR 0015):**
   - **Start gate:** backlog work is held until an admin starts the import on Admin → Backlog, after seeing the estimate (cost, duration). Pause holds it again. Live mail is never held.
   - **Clustering:** leader clustering of normalized subject keys, by word Jaccard or character-trigram Dice at 0.6. No embeddings are needed.
   - **Below 0.8 confidence:** the job is kept as a suggestion (`suggested_job_id`, confidence, reason) that a person accepts or ignores in the inbox. The inbox filters All / Historical / New / AI suggestions and assigns or accepts in bulk (≤ 500).
   - **Batch mode:** Gemini only, switched on per provider. If a batch answer is lost, its stage calls the provider directly.

## 8. File lifecycle (archive / purge, never delete data)

Setting `file_lifecycle` (Admin → Settings):

```json
{ "mode": "KeepCompressed" | "PurgeFiles",
  "archive_after_months": 12,
  "purge_after_months": 36,          // only used when mode = PurgeFiles
  "keep_sanitized_pdf_when_purging": true }
```

A nightly job (Worker, 02:00 in the org time zone):

- **Archive:** for files older than `archive_after_months` in `Clean` or `Quarantine` (non-infected), compress with **zstd level 19 (long mode)**, write under the same content-addressed key with `.zst` to `cv-archive` (bytes that serve as a sanitized PDF) or `cv-archive-originals` (everything else; the API cannot read it, ADR 0018), verify by decompress-and-hash, delete the hot copy, and set `tier = Archive`, `compressed_size_bytes` and `archived_at`. Sanitized PDFs are already compact, so archive the *originals* first and the sanitized copies after `archive_after_months × 2`.
- **Restore on demand:** when a user opens an archived CV, the API transparently streams the decompressed bytes. No re-hydration step is needed. Typical latency is well under a second for CV-sized files.
- **Purge** (only if `mode = PurgeFiles`): after `purge_after_months`, delete the object bytes, set `tier = Purged` and `purged_at`, and **keep every DB row**: `text_content`, `extraction_json`, the candidate profile, applications and search index entry. If `keep_sanitized_pdf_when_purging`, purge only the originals.
- **Infected files** are purged 90 days after detection regardless of mode (metadata kept).
- The Garage dataset also sits on ZFS with `compression=zstd` as a second, transparent layer.
- Report in Admin → Storage: bytes per tier, file counts, and the savings ratio.

## 9. Operational visibility

Admin → Pipeline shows, per stage: pending, running, failed (with errors), throughput per hour, and per source the last sync time and last error. Admins get "Retry failed" and "Re-run stage for document X" buttons (audited).
