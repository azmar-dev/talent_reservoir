# Backlog import

Your mailboxes may hold years of CVs from before {{product}}. The backlog import reads them into the reservoir, and then helps you **attribute** each historical email to the job it was for, which is hard because old emails have no Job ID in the subject.

Every CV joins the reservoir whatever happens with attribution: a candidate without a job is still searchable.

![From historical mail to attributed applications](/help/diagrams/backlog-flow.svg)

The usual order:

1. Add the mailbox under **Mail sources** with *Messages to read* set to include older messages.
2. **Import:** check the estimate, then start.
3. **Subjects:** map the large groups of similar subjects to jobs (or to legacy jobs).
4. **AI attribution:** let the AI suggest jobs for the rest.
5. Review the suggestions in the **Unassigned** inbox.

## Import {#import}

The table lists each mailbox that keeps historical mail:

| Column | Meaning |
|---|---|
| **Mailbox** | The mail source. |
| **Keeps** | *New and historical mail*, *Historical mail only* (an archive mailbox), or *New mail only*. |
| **Historical before** | Mail received before this moment (when the source was first enabled) counts as historical. |
| **Historical emails** / **Oldest** | How much historical mail was found, and how far back it goes. |

Below, before you start:

- **Emails with files** and **files still to process**.
- **AI extraction cost:** an estimate from the routed provider's prices, from typical CV sizes or (once some CVs are done) from your own past extractions. With Gemini batch mode on, the batch price (half) is shown.
- **Time:** an estimate from the provider's rate limits.

**Start import** asks you to confirm the estimated cost. **Pause import** stops starting new historical work; steps already running finish. **Resume import** carries on where it stopped. Nothing is processed twice.

New mail is never held back by the import. When the monthly AI budget is reached, historical AI work waits for the next month (Admin → **AI**).

## Attribution {#results}

Where the historical applications stand: how many have a job, how many do not, how many AI suggestions wait for your review, and how many emails have a subject that names no role at all (for example "CV" or "Application"). Links open the matching lists in the **Unassigned** inbox.

## Subjects {#clusters}

Historical emails grouped by what their subject says, largest group first. Spellings that are almost the same (for example "Accountant", "accountant position", "Acountant") are grouped together.

For each group:

1. Untick any spelling that belongs to a different job.
2. Either choose a job and click **Map to job**, or click **Create legacy job and map** for a role that has no job in {{product}}: a *legacy* job named after the group is created, dated from the group's first to its last email, for record keeping.

The group's applications are assigned to the job, and its spellings are remembered as **aliases** of that job, so later historical mail with the same subject is matched automatically. A very large group is done in parts; the card says how many emails are left, and you map it again to continue.

Mapping only assigns applications that do not have a job yet; it never moves one you assigned by hand.

## AI attribution {#ai}

For emails the subject groups do not cover, the AI compares each email (its subject and the start of its text, without contact details, plus the candidate's headline and recent job titles) with the jobs that were open around the date it arrived.

- Answers with **80 % confidence or more** are applied directly.
- Others become **suggestions** that you accept or ignore in the **Unassigned** inbox.
- The AI never rejects anyone, and never changes an application you assigned yourself.

The estimate shows how many applications will be tried and the approximate cost. It needs a provider routed to the *Job attribution* purpose (Admin → **AI**). It runs while the import is running.
