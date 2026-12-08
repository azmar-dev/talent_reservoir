# 0027: Document types: only CVs make candidates

Status: Accepted (2026-12-07)

## Context

The first real backlog import (93 emails to a general info@ mailbox) showed two problems:

- Every readable attachment was treated as a CV. Emails with a CV plus certificates, recommendation letters and ID scans made one "candidate" per file: the one-email-one-person rule of ADR 0011 joined at most 2 attachments, to keep agency bundles of several CVs apart.
- Companies writing to the mailbox (quotations, company profiles) became candidates too.

Of 155 documents, only about 59 looked like CVs.

## Decision

1. **A document type for every document** (`cv_documents.doc_type`: `Cv`, `Supporting`, `Business`; `Unclassified` until checked), with who decided it (`doc_type_by`: `rules` or `ai:<model>`). It belongs to the document, so a file that comes again is not checked again.
2. **A new stage, `document.classify`,** runs after extraction for each new document and before resolution:
   - **Local rules first** (`DocumentClassifier`, Domain, no I/O). Section headings and typical phrases in English, Arabic and Sorani (*Work experience*, *Education*, *To whom it may concern*, *This is to certify*, *Quotation*, *Company profile*, *إلى من يهمه الأمر*, *بۆ ئەوەی پەیوەندی پێوە هەیە* …), plus file-name hints, the email subject as a tiebreak ("Request for Quotation …", "CV – …"; a "CV" subject counts only for a CV-length text, so certificates sent with a CV stay what they are), and contract language ("shall" three times or more; three or more of *scope of work*, *supplier*, *specification*, *in accordance with* …). Arabic and Sorani spelling variants are folded (hamza forms, ى/ي, ک/ك, ە/ه, diacritics, zero-width joiners).
   - **Then a quick AI check** (`doc_classify.v2`, schema `doc_type.v1`, purpose `classification`, falling back to the extraction route). It sees the first 3,000 characters with contacts always redacted; it is told the rules' guess and the email subject, and confirms or corrects it. The AI decides when it answers. **Providers that may train on data are never asked:** letters, certificates and IDs are full of names, a name guess can miss the real one, and the check does not need names (security review M1).
   - **Without a provider**, or when the check fails (budget, invalid answer, a provider that stays unavailable for 30 minutes, a redaction that times out, or a job that fails for good: `rules:fallback`), the rules decide. A document with almost no text (an image OCR could not read) is not sent and is never taken for a CV unless its file name says so.
3. **Resolution by type:**
   - A **CV** is resolved as before (ADR 0011), except that several CVs in one email always stay separate people.
   - A **supporting or business document** joins the person whose CV came in the same email, as one of their *other documents*. It claims no identifiers (a recommendation letter carries the referee's contacts), makes no application, never becomes the primary document, and gets no full AI extraction (`extraction_status = Skipped`). With several CVs in the email it joins the one its own contacts point to, or nobody.
   - **An email with no CV**: the document's attachment is set to `Ignored` (`reject_reason = NotCv`) and no candidate is made. This was the user's choice, over a review list. The email and the document stay recorded.
   - While another file of the email is still being processed, a non-CV document waits. When a CV is resolved, the email's waiting files are woken at once (`PipelineScheduler.WakeAsync`); otherwise they retry every 20 seconds. Waiting ends after 6 hours: the step then fails as usual and shows on Admin → Pipeline with a retry (review M2).
   - If the email's CV is under an open identity conflict, its letters and certificates are **held back** (`Ignored`, `CvDisputed`) rather than attached to a person who may not be the sender; an Admin places them again after settling the conflict (review M4).
4. The candidate page gets an **Other documents** tab. Full-text search covers CVs and supporting documents, not business documents.
5. **Names:** the candidate's name is now set at resolution from the CV text, before the AI reading. The local name rule reads labelled lines (*Full name:*, *Employee name:*, *الاسم:*, *ناوی تەواو:*), names of up to 5 words, and the part before a separator; it refuses organization and topic words. A short line anywhere in the first 80 lines that shares a word with the CV's own email address is taken as the name in any case (design CVs whose name banner is read out mid-page; OCR that lower-cases a surname). It matches whole parts of the address (or the start or end of an address written as one run), and never takes place, section or label words (*Region*, *Work history*, *Full name*). A label alone on its line takes the value from the next line (": Jane"), and a *Surname* row just below completes it. For a provider that may train on data, **every** rule's guess is hidden, not only the one chosen, so a wrong pick never lets the real name through (follow-up review M1). If none is found, it uses the sender's display name, but only when the email came from an address in the CV.

## Consequences

- One small AI call per new document (about 1,000 input tokens). Non-CVs skip the expensive extraction, so the total cost goes down.
- AI output stays advisory (rule 5): nothing is deleted, an ignored attachment and its document stay in the database, and Admin → Pipeline → *Set aside* lists them with **Treat as CV** (audited, `document.treated_as_cv`; `doc_type_by = user:<id>`), which reads the file in full and resolves it as a CV (review M3).
- Documents already stored are treated as CVs (migration default).
