# Pipeline

Every CV that arrives by email goes through a fixed series of steps before anyone sees it. This page shows those steps, anything that is stuck, and the search index. Nothing here needs attention day to day; use it when CVs seem not to arrive.

![The steps from email to candidate](/help/diagrams/pipeline-flow.svg)

## Stages {#stages}

| Stage | What happens |
|---|---|
| **List attachments** | The email's attachments are listed. The mailbox is only read; nothing is moved, deleted or marked as read. |
| **Download to quarantine** | Each file is copied into a closed storage area that nobody can open. |
| **Virus scan** | The file is scanned. Infected files stay in quarantine for good (see *Infected files*). |
| **Extract text and safe PDF** | In an isolated sandbox without internet access, the text is read (with OCR for scans) and a clean PDF copy is made. People only ever see this copy. |
| **Match candidate and application** | The CV is linked to an existing candidate when it is clearly the same person (for example the same file, email address or phone number), otherwise to a new one, and to the job from the Job ID in the email subject. |
| **AI extraction** | The text, without contact details, is read by the AI into a profile: experience, education, skills, languages. |
| **Build candidate profile** | The profile is merged with what is already known, and the search index is updated. |
| **Score application** | The application is scored against the job's rubric (advice only). |
| **Re-score after rubric change** | Applications are scored again when a job's rubric changes. |

**Waiting**, **Running** and **Failed** count the steps in each state. A few waiting steps are normal; a growing number of waiting AI steps usually means no AI provider is routed (Admin → AI) or the monthly budget is used up.

## Search index {#search}

Search reads from a fast index that follows the database within seconds.

| State | Meaning |
|---|---|
| **Up to date** | Everything is searchable. |
| **Catching up** | Recent changes are being added; usually gone within seconds. |
| **Rebuilding** | A full rebuild is running. Search keeps working on the old index until the new one is ready. |
| **Unavailable** | The search service is not responding. Candidates are safe in the database; ask the server administrator to check the service. |

**Rebuild index** builds a new index from the database and switches to it when done. Use it only if search results look wrong or out of date for a long time. Its duration depends on the number of candidates.

## Infected files {#alerts}

The virus scanner found malware in these attachments. Their files stay in quarantine and are never shown to anyone, and no candidate is created from them.

1. Look at **Email** and **Received** to see where the file came from.
2. If needed, tell your IT or security team (for example, to block the sender).
3. Click **Acknowledge** so the alert stops showing. The file stays in quarantine; the event is recorded in the audit log.

## Failed steps {#failures}

A step that fails **6 times in a row** (with growing pauses between attempts), or with an error that retrying cannot fix, stops and appears here with its **last error**.

Common causes and fixes:

| Last error mentions | Fix |
|---|---|
| the mailbox, Graph, 401/403 | The mail source's credential expired or lost access: Admin → **Mail sources** → *Test connection*, then *Change credentials*. |
| the scanner (clamd) | The virus scanner is stopped or updating: ask the server administrator. |
| the extractor | The sandbox service is stopped: ask the server administrator. |
| an AI provider | Check the provider with **Test** on Admin → **AI**. |

After fixing the cause, click **Retry** on a step or **Retry all**. Retrying is always safe: a step that already finished is not done twice.

## Attachments {#attachments}

Every attachment and where it is. Choose a state in **Show**:

| State | Meaning |
|---|---|
| **Waiting** | Not downloaded yet. |
| **In quarantine** | Downloaded, waiting for the virus scan. |
| **Scanned clean** | Passed the scan, waiting for text extraction. |
| **Extracted** | Text and safe PDF made, waiting to be matched to a candidate. |
| **Added to the reservoir** | Done: part of a candidate's profile. |
| **Set aside** | Read, but not a CV and not placed on anyone; see below. |
| **Rejected** | Not processed, with the reason below. |
| **Infected** / **Infected, not acknowledged** | Flagged by the virus scanner. |
| **Failed** | A step failed 6 times; see *Failed steps*. |

Reasons a file is rejected:

| Reason | What to do |
|---|---|
| **File type not accepted** | Read are: PDF, Word (.doc, .docx), OpenDocument text, RTF, plain text, and images (JPEG, PNG, TIFF, WebP). Not read: anything else, including GIF, HEIC and programs. Ask the applicant for a PDF. |
| **Contains macros** | Office files with macros are never opened. Ask for a PDF. |
| **Password-protected (manual review)** | Cannot be read. Ask the applicant for an unprotected copy. |
| **Damaged file** | The file is broken or incomplete. |
| **Larger than 25 MB** | Ask for a smaller file. |
| **Empty file** | The attachment has no content. |

Files **set aside** (Help → Candidate → *Other documents* explains the document type check):

| Reason | What to do |
|---|---|
| **Not a CV (no CV in the same email)** | A quotation, company profile or letter sent on its own. If it is in fact a CV, choose **Treat as CV**: it is read in full and becomes a candidate. Your choice is recorded in the audit log. |
| **Held back: the CV in this email is under an identity conflict** | A certificate or letter whose email's CV matched someone else's contact details. Settle the conflict first (Candidates → Conflicts), then choose **Place again**. |
