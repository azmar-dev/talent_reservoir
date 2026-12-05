# ADR 0010 — Threat pipeline: queue, quarantine, scanning and the extraction sandbox

- Status: Accepted
- Date: 2026-12-04

## Context

Phase 4 (doc 10) builds the path from a mailbox attachment to a sanitized PDF and plain text: the `pipeline_jobs` queue, streaming download into quarantine, magic-byte checks, ClamAV, the extractor sandbox, and `cv_documents`. Docs 01 §3, 02 and 03 §2–4 describe it. Building it raised several details the specs leave open or that did not work as written.

## Decision

1. **Queue (`pipeline_jobs`).**
   - **Stages:** four kinds, each with its own worker count:
     - `message.attachments` lists a message's attachments and creates the attachment rows.
     - `attachment.fetch` downloads into quarantine and checks the type.
     - `attachment.scan` runs ClamAV.
     - `attachment.extract` runs the extractor and stores the result.
   - **Claiming:** `FOR UPDATE SKIP LOCKED`, one job at a time per worker loop. Live mail is claimed before backlog (`priority` 0/1, doc 03 §7). A `Running` job whose lease (10 min) has passed is claimed again.
   - **No duplicates:** a partial unique index on `(kind, entity_id) WHERE status IN ('Pending','Running')` makes enqueueing idempotent (rule 10).
   - **Retries:** 1, 2, 4, 8 and 16 minutes, up to 30. After 6 attempts the job is `Failed`, and so is the attachment.
   - **Retry from the UI:** Admin → Pipeline can retry a job, which resets its attempts and moves the attachment back to the start of the failed step.
   - **Enqueueing:** `MailSyncer` queues `message.attachments` in the same transaction as the message. A later step is queued in the same transaction as the attachment's state change.
   - **Tenancy:** the scheduler's raw SQL is allow-listed in `SystemJobs`. Claiming returns routing columns only, and enqueueing takes `org_id` from the tenant context.
2. **Default worker counts:** list 2, fetch 4, scan 4, **extract 2** (doc 01 says 4). The extractor container has a 1.5 GB memory limit, and LibreOffice or a 300 dpi OCR page can each take several hundred MB.
   - The Worker setting `TALENT_RESERVOIR_PIPELINE_EXTRACT_WORKERS` also sets the extractor's own concurrency in compose, so the two always match.
3. **Download.**
   - The Worker reads the provider stream with a hard 25 MB cap (+1 byte to notice more) and hashes while reading. A file whose declared size is already over 25 MB is never downloaded.
   - The bytes are written to `cv-quarantine` under `org/<org>/sha256/<aa>/<sha>`, and a `stored_files` row is created.
   - If those bytes were scanned before, the stored verdict is reused (doc 03 §3.1): clean files skip to extraction, and infected files are flagged at once.
4. **Type check in .NET is outer-only (rule 1).**
   - Executables, scripts and GIF are refused *first*, so a polyglot (`MZ…` with `%PDF-` in the first 1 KB) is never accepted as a PDF. This applies in both .NET and the extractor (review M4).
   - The stored extension (`stored_files.original_ext`) comes from the detected type, and for DOCX, DOC and ODT from the extractor's answer. It never comes from the sender's file name, so a later admin download cannot carry `.hta` or `.exe`.
   - `FileSignature` recognises only leading bytes: PDF (header in the first 1 KB), ZIP, OLE2, RTF, JPEG, PNG, TIFF, WebP and plain text (UTF-8/UTF-16 with BOM). Executables, scripts and GIF are refused explicitly. Anything else is `Rejected: UnsupportedType`.
   - What is *inside* a ZIP or OLE2 container is decided in the sandbox by the extractor, after ClamAV: DOCX vs DOCM/XLSX, ODT with Basic macros, encrypted OOXML, DOC with a VBA storage.
   - Rejection codes are shared by both sides: `UnsupportedType`, `MacroEnabled`, `Encrypted`, `Corrupt`, `TooLarge`, `Empty`.
5. **ClamAV (`deploy/clamav/clamd.conf`, mounted read-only).**
   - **Options:** `ScanPDF`, `ScanOLE2`, `ScanHTML`, `ScanArchive`, `AlertOLE2Macros`, `AlertBrokenExecutables`, `AlertExceedsMax`, `AlertEncryptedArchive`, `AlertEncryptedDoc` (that is, doc 03's `AlertEncrypted`). `StreamMaxLength` is 30M.
   - **Encrypted PDFs:** in testing, ClamAV flagged *every* encrypted PDF as `Heuristics.Encrypted.PDF`, including "protected from editing" PDFs that open without a password. Many people send their CV that way. ClamAV decrypts and scans those in full, and with `HeuristicScanPrecedence` off a real signature wins over the heuristic.
     - So `Heuristics.Encrypted.PDF` alone continues to the extractor.
     - If the extractor finds the PDF needs a password, the attachment is `Rejected: Encrypted` (manual review). The stored file gets `av_status = Error` with the signature `NotScannable.Encrypted`, so it never counts as scanned clean (review M3).
     - Every other `Heuristics.Encrypted.*` result (encrypted Office documents and archives) is refused straight away.
   - **Heuristic results that mean "refuse":** `Heuristics.Encrypted.*`, `Heuristics.OLE2.ContainsMacros` and `Heuristics.Limits.Exceeded.*` become rejections (`Encrypted`, `MacroEnabled`, `TooLarge`).
   - **Infected files:** any other signature marks the file and the attachment `Infected`. The bytes stay in quarantine and are never served. A `file.infected` audit entry is written, and Admin → Pipeline shows an alert until an admin acknowledges it (`file.infected_acknowledged`).
   - **Fail closed (ADR 0005):** if clamd gives no verdict, the job retries. After 6 attempts the file's `av_status` is `Error` and the attachment is `Failed`.
   - `TCPAddr` is not set, because the image's health check connects to `localhost`, which resolves to `::1`.
6. **Extractor contract (deviation from doc 03 §4).** `POST /extract?max_pages=N`:
   - **Request:** the raw file bytes in the body.
   - **Response:** JSON `{status: ok, kind, text, text_normalized, pages, pages_processed, language, ocr_used, warnings, metadata, pdf_base64}` or `{status: rejected, reason, message}`. Timeouts and crashes answer `503`, and the Worker retries.
   - **No presigned URLs.** The extractor needs no S3 access, so **Garage is removed from `sandbox-extract`**. The extractor can now reach only the worker. This closes the gap ADR 0005 left open (Garage's admin and RPC ports reachable from the extractor's network).
   - **Validation:** the Worker treats the answer as untrusted. The response is capped at 128 MB, reason codes come from the closed list, the PDF must carry a PDF signature, and the numbers are bounded.
7. **Inside the extractor.**
   - **Isolation:** each request runs in a fresh child process in its own session, with `RLIMIT_AS`, `RLIMIT_CPU`, `RLIMIT_FSIZE` and no core dumps.
     - LibreOffice stays in the child's process group. A 60 s timeout kills the group and any descendants.
     - The container runs with `init: true`, so helper processes are reaped (review M2), and `/health` reports 503 when fewer than 32 PIDs are left.
     - The server and the Python children are made non-dumpable (`PR_SET_DUMPABLE 0`). An exploited parser running under the same UID then cannot ptrace them or read their `/proc/<pid>/mem` (review M1).
     - Children set `oom_score_adj 1000`, so when memory runs out the kernel kills the child, not the server.
     - The parent creates and deletes each request's temp directory, so a killed child leaves no CV bytes behind.
   - **Time budget:** OCR stops after 35 s with a warning instead of running into the deadline. A timeout is a definite "needs manual review" (`Rejected: TooLarge`), not six retries (review L3).
   - **Office files:** LibreOffice runs with a per-request profile, macro security at "very high", macro execution disabled, links never updated (`Link = 0`), untrusted referer links blocked, and active content disabled.
   - **Macros in OOXML:** detected from `macroEnabled` content types, a `vbaProject` override or relationship, or a `vbaProject.bin` part (review L8).
   - **PDF text:** reading order is block-based with two-column detection.
   - **OCR fallback:** if the text layer is under 200 characters or over 30 % garbage, pages are rendered at 300 dpi for Tesseract. OCR text replaces the text layer only if it is longer.
   - **Sanitized PDF:** every page is re-rendered to a 150 dpi JPEG (q=80), with an invisible text layer placed line by line, so the PDF stays searchable and selectable. Metadata is cleared, and the file is rebuilt with garbage collection, so no JavaScript, embedded files, links, forms or annotations survive (tested with a crafted PDF).
   - **Encrypted PDFs:** a PDF that opens with an empty password is processed. One that needs a password is `Rejected: Encrypted`.
8. **Documents.**
   - **One document per file:** `cv_documents` is unique per `(org_id, file_sha256)`. The same bytes in another message are linked to the existing document, and the extractor is not called again (doc 03 §5.1).
   - **Stored per document:** `text_sha256`, `text_normalized_sha256` and a 64-bit SimHash (word 3-shingles, FNV-1a with a splitmix finalizer, computed in .NET from the extractor's normalized text) are stored for Phase 5.
   - **Storage:** the sanitized PDF goes to `cv-clean` under its own hash, with a `stored_files` row (`tier = Clean`). The original stays in `cv-quarantine`.
   - **Phase 4 columns:** `cv_documents` holds only what this phase needs. The candidate link and the LLM columns arrive in Phases 5 and 6.
9. **Data model additions to doc 02.**
   - `attachments` gains `provider_attachment_id`, `declared_size`, `nested`, `reject_reason`, `document_id` and the alert acknowledgement columns.
   - `pipeline_jobs` gains `priority` and `finished_at`.
   - Attachment states: `Pending → Downloaded → Scanned → Extracted`, with the terminal states `Rejected`, `Infected` and `Failed`. Doc 01's "Quarantined" is called `Infected`, because every file starts in the quarantine bucket.
10. **Deferred:**
    - ZIP archives (optional, off by default in doc 03 §2).
    - HEIC (its decoders are not permissively licensed).
    - Combining several images from one message into one document (it needs Phase 5's application model).
    - `docs/threat-model.md` (Phase 11).

11. **Security review (2026-12-04):** no Critical or High findings. M1–M4, L1–L4, L6 and L8 are fixed as described above.
    - **L6:** a job that keeps crashing the Worker fails once its attempts run out, and a permanent mail-source error fails at once (retry from the UI after fixing it). The page count the extractor reports is clamped instead of rejected.
    - **Left open:**
      - **L5:** a stored Clean verdict is not rescanned when signatures update. Sanitized PDFs are marked Clean as the extractor's own output without a scan. Both are revisited with the file lifecycle work.
      - **L7:** the pdf.js viewer must run with `isEvalSupported: false` and `enableScripting: false`, a current version and a strict CSP. This is a requirement for the viewer phase.
      - **M1 residual:** LibreOffice and Tesseract become dumpable again after `exec`. With 2 concurrent extractions, one exploited converter could read the other converter's memory. A separate UID per child (bubblewrap or nsjail) or a seccomp profile denying `ptrace` would close this. Proposed for Phase 11 hardening.

## Consequences

- An infected or refused file is visible to admins with its reason. Nothing reaches users before it is scanned clean and re-rendered.
- **Licence (rule 12), decided 2026-12-05:** PyMuPDF (part of the decided stack) is AGPL-3.0, not a permissive licence. The owner kept it: there is no MIT-licensed library that does as well what the extractor needs (opening damaged and encrypted PDFs, text blocks with word positions, rendering, writing the sanitized PDF with an invisible, searchable text layer). It runs unmodified as a separate internal service for one organization's own use. **Before the product is distributed to other organizations**, revisit this: a commercial licence from Artifex, or a replacement with pypdfium2 (Apache-2.0 / BSD-3-Clause) for reading and rendering plus our own text-layer writer.
- Other new dependencies: `pymupdf` 1.28 (pinned below 2.0, because 2.x pulls in onnxruntime and layout models), `olefile` 0.47 (BSD-2-Clause). The .NET side adds none.
- Tests run the real clamd (with the dev stack's signatures) and the real extractor image. They check that the extractor has no egress on an internal network, and that compose keeps both sandboxes on internal networks shared only with the worker.
