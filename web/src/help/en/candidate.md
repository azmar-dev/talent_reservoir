# Candidate

One person in the reservoir: their profile, every CV they sent, every application, the emails, your team's notes and the history of changes. A candidate who sends a CV again (for the same or another job) is recognised and added to this page, not created twice.

## Candidate code, status, contacts and history {#header}

- **Code** (`C-000123`): the candidate's permanent ID. You can search for it.
- **Status:** see [Status](#status).
- **Tags:** your team's own labels.
- **Email and phone:** click one to copy it. Contact details are never sent to an AI provider.
- **Received … times / first seen / last seen:** how often and when this person's CVs arrived.

## Overview {#tab-overview}

The profile read from the CV, with experience, education, languages, certifications and skills. Most of it is filled in by the AI from the CV text; you can correct any field with **Edit**.

## Profile {#profile}

The main facts about the candidate. A field marked **Edited** was changed by hand: a newer CV or a new AI extraction will not overwrite it. **Use AI value** undoes your change.

**Profile quality** (0–100) measures how complete the CV is, not how good the candidate is: contact details, dated experience, education, at least 5 skills, certifications, languages, a sensible length, and how recent the last role is. It is used only to order equally relevant search results.

## Name {#fullName}

The candidate's name as it should be shown. If the CV gave no clear name, "(name not found)" is shown until you enter one.

## Headline {#headline}

A one-line summary, usually the current or target role, for example "Senior Accountant, 8 years in oil & gas".

## City {#city}

Where the candidate lives or wants to work. It feeds the **Location** filter in search.

## Country {#country}

The country of the city above. It describes location only; it is never used for scoring.

## Years of experience {#years}

Total years of work experience. The AI calculates it from the dated work history; correct it here if the CV is unclear. It is used by the **Years of experience** filter and rubric criteria.

## Highest education {#educationLevel}

The highest completed level, from High school to PhD. Used by the **Education** filter and rubric criteria.

## Status {#status}

| Status | Meaning |
|---|---|
| **Active** | The normal state. |
| **Do not contact** | The candidate asked not to be contacted, or should not be for now. |
| **Hired** | Hired, by any job. |
| **Blocked** | Must not be considered again. Use it sparingly and add a note saying why. |

Status changes are recorded in the activity history. They never delete anything.

## Tags {#tags}

Your own labels, separated by commas, for example `referral, talent pool 2026`. Tags can be filtered in search.

## Experience {#experience}

Jobs from the CV, newest first, with employer, title and dates.

## Education {#education}

Degrees and diplomas from the CV, with institution, field and year.

## Languages {#languages}

Languages and levels as stated in the CV. A language without a level counts as *partly met* for a rubric that asks for a level.

## Certifications {#certifications}

Professional certifications from the CV, such as ACCA or PMP.

## Skills {#skills}

Skills from the CV (*From the CV*) and skills added by hand (*Added by hand*). Add a missing skill with **Add**: it is kept when the CV is read again. Skills added by hand can be removed with their ×; skills from the CV come from the CV itself and cannot be removed here.

Different spellings of one skill can be merged by an Admin under Admin → **Settings**.

## CV {#tab-cv}

The CV as a **safe PDF**: a clean copy made in an isolated sandbox. The original attachment is never shown, so nothing in it can run on your computer.

- **Version:** when the candidate sent several CVs, choose which one to view; the newest is the *current* one.
- *Text was read with OCR* means the CV was a scan or photo; its text may contain mistakes.
- *File removed by policy* means the organization's file policy removed old files; everything read from it is kept.

Viewing a CV is recorded in the audit log.

## Applications {#tab-applications}

One card per job the candidate applied to, with its stage, how it was matched to the job, and the fit score. **Add to job** adds the candidate to another open job, for example after finding them in search.

## Application, stage and how it was matched {#application}

How the application was tied to its job:

| Badge | Meaning |
|---|---|
| **Job ID in subject** | The email subject had the exact Job ID. |
| **Probable job ID** | The Job ID had a missing or wrong check character, but named an open job. |
| **Inferred** | Matched later from the subject wording or by the AI (backlog). |
| **Assigned by hand** | Someone chose the job in the Unassigned inbox or here. |
| **Unassigned** | No job yet. The CV is still in the reservoir and searchable. |

The stars show the fit score (advice only); *Knockout not met* means an essential criterion is not met.

## Stage {#stage}

Where the application stands: New, Shortlisted, Interview, Offer, Hired, Rejected or Withdrawn.

- Recruiters and Admins change it directly.
- Hiring managers **suggest** a stage; a recruiter sees the suggestion and clicks **Accept**.

Only people reject candidates; the AI never does. Every change is recorded.

## Fit breakdown {#fit}

How the score was reached, criterion by criterion: **Met**, **Partly met**, **Not met** or **Unknown**, with the evidence quoted from the CV, and who judged it (**Rules**, **AI** or **Overridden**).

The score is advice only; people decide. If a judgement is wrong, click **Override** (Recruiters and Admins), choose the right status and give a reason. The score is recalculated at once; the override is kept when the job is re-scored and is recorded in the audit log.

*Rubric changed since scoring* means the job's rubric was edited; re-scoring runs in the background. *Some criteria need AI (no provider)* means no AI provider is routed for scoring, so those criteria stay unknown.

## Other documents {#tab-documents}

Files that came in the same email as this person's CV but are not a CV: certificates, diplomas, recommendation or experience letters, cover letters, ID cards, and sometimes a company document. Each is shown as a safe PDF copy, like the CV.

{{product}} decides what each attachment is: local rules first (headings such as *Work experience*, *Education*, or phrases such as *To whom it may concern*, *This is to certify*, *Quotation*, in English, Arabic and Kurdish), then a quick AI check when an AI provider is set up (Admin → AI, *Document type check*). These files never become the person's CV, their contact details are not taken as the person's, and they are not read in full by the AI.

An email that contains no CV at all (a quotation or a company profile sent to your mailbox) creates no candidate.

## Emails {#tab-emails}

Every email that brought this candidate's CVs: date, mailbox, subject and job. **Sent by someone else** marks an email whose sender is not one of the candidate's own addresses, for example an agency, a colleague forwarding a CV, or a resend from another account.

## Notes {#tab-notes}

Notes for your team about this candidate, for example interview impressions. Recruiters and Admins see every note; Hiring managers see only their own. You can delete your own notes; Admins can delete any. Do not write sensitive personal information (health, religion, family situation) in notes.

## Activity {#tab-activity}

The history of changes to this candidate: stage changes, edits, merges, CV views and more, with who did it and when. "System" means an automatic step. Visible to Recruiters and Admins.

## Erase candidate {#erase}

Administrators only. Permanently deletes this person from {{product}}: the profile, every CV with its text and files, the applications, notes, contact details, and the emails that carried only this person's CVs. Duplicates that were merged into this candidate are erased with it. The search entry disappears within seconds. It cannot be undone.

Nothing else in {{product}} deletes candidates: the reservoir keeps people indefinitely, and the storage policy only compresses or removes old *files*. Use **Erase** when the person asks to be removed, when their data is no longer needed, or when a CV arrived by mistake.

What happens:

- An email that carried this person's CV **and** someone else's (an agency sending several) stays, without this person's attachment.
- The emails stay in the company mailbox ({{product}} never changes the mailbox), but they are **never imported again**.
- If the person applies again later, the new email creates a new candidate: that is a new application.
- The audit log records who erased which candidate code, when and why (the reason from the list), never the person's details.
- **Backups:** copies made before the erasure still hold the data until they age out (12 months). If a backup is ever restored, the server administrator re-applies every erasure as part of the restore (runbook), so the person does not come back.

You need to confirm with your password and authenticator code.

## Reason {#erase-reason}

Why the candidate is being erased. It goes in the audit log. The choices are a fixed list, so no personal details end up in the log.

**Security risk** is the one reason that can do more: you can also **block** the senders of the erased emails (see *Block these senders*). {{product}} then skips every future email from that address while reading the mailbox (the mailbox itself is never changed). Your organization's own mailboxes are never blocked, so a colleague who forwarded CVs is not affected. Admin → **Blocked senders** lists each blocked address with the email that caused it, and lets you unblock it.

## Block these senders {#erase-block}

Shown when the reason is **Security risk**. Each address one of these people's emails came from is listed with that email's subject and the person's own files in it; your organization's own mail domains are left out. **Nothing is ticked at first.** Tick only real risks: if a colleague forwarded the CV, or it came through a job board's address, blocking that address would stop every CV it sends later.

A ticked sender's future emails are skipped when {{product}} reads the mailbox, and its emails still being processed are stopped. Blocking is a filter, not a guarantee: a sender can write from another address. Admin → **Blocked senders** shows every block and lets you unblock.

## Erase several candidates {#erase-many}

Administrators only. On **Unassigned** and **Candidates**, tick the people to erase, then **Erase selected…**. Each one is erased exactly as described in *Erase candidate* above (everything about them, and their emails are never imported again). At most 100 at a time. You confirm with your password and authenticator code.

## Number of candidates {#erase-count}

Type how many candidates you selected, to show that you mean all of them.

## Candidate code {#erase-code}

Type the code shown at the top of the page (for example C-000123) to show that you mean this candidate. Upper or lower case does not matter.
