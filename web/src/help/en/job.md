# Job

A job's details, its **Job ID** and apply line, the **rubric** that applications are scored against, who may see it, and its applicants.

Archived jobs are read-only: restore one to change it.

## Status {#status}

The job's state and the buttons to change it: **Open job**, **Close job**, **Reopen**, **Archive** and **Restore**.

- Opening a job sets its *Opens on* date if it is empty.
- Closing an open job sets *Closes on* to today if it is empty or later.
- Reopening clears a close date that has passed.
- Archiving makes the job read-only; nothing is deleted.

## Title {#title}

The job title as applicants see it, for example "Senior Accountant". It also helps match historical emails (Backlog page) whose subject names the role instead of the Job ID.

## Department {#department}

Optional. The team or department, for example "Finance". The jobs list can be searched by it.

## Location {#location}

Optional. Where the job is based, for example a city, "Remote" or "Hybrid".

## Employment type {#employmentType}

Optional: Full time, Part time, Contract, Temporary or Internship.

## Seniority {#seniority}

Optional: from Intern to Executive. It describes the job; scoring uses the rubric, not this field.

## Description {#description}

What the role is about. You can use simple formatting (Markdown): `**bold**`, lists starting with `-`, and blank lines between paragraphs.

## Requirements {#requirements}

What candidates need, in your own words, for people to read. Scoring does **not** read this text: put what should be scored in the **rubric**.

## Opens on {#opensAt}

The date the job opened. Set automatically when you open the job, if empty. It helps match historical emails to the jobs that were open when they arrived.

## Closes on {#closesAt}

The date the job closed or will close. Set automatically when you close the job, if empty or later. It never comes before the open date.

## Other subject phrases {#aliases}

Other ways applicants wrote this job in their email subject, one per line, for example "accountant vacancy" or "محاسب". An email whose subject contains one of these **and no Job ID** can be tied to this job, mainly during the backlog import. Mapping a subject group on the Backlog page adds its phrases here automatically.

## Legacy job (for older CVs) {#legacy}

Tick it when creating a job only to file CVs that arrived **before** Job IDs were used. A legacy job never opens, and it needs the date range it covered (*Opens on* and *Closes on*). This can only be chosen when the job is created.

## Job ID {#code}

The job's unique ID, for example `HR-2026-0014-B`: the organization's prefix, the year, a number, and a check character that catches typing mistakes. It never changes.

Applicants put it in their **email subject**. The **apply line** below it is ready to copy into a job post: it names the careers email (set under Admin → **Organization**) and the subject to use. Applicants may write it in lower case, with or without dashes, or with Arabic digits; it is still recognised.

## Test an email subject {#tester}

Type an email subject to see which job it would be filed under, exactly as incoming mail is matched.

| Result | Meaning |
|---|---|
| **Exact match** | The ID is complete and its check character is right. |
| **Probable match** | The check character is missing or wrong, but the rest names an **open** job. The CV is filed under it. |
| **No job found** | The CV goes to the **Unassigned** inbox, where someone picks the job. |

## Hiring managers {#access}

The users with the **Hiring manager** role who may see this job and its applicants. Tick them and click **Save access**. Hiring managers see only the jobs listed for them, and only candidates who applied to those jobs.

When a hiring manager is deactivated or gets another role, their access ends automatically. A user shown as "no longer an active hiring manager" can only be removed.

## Applicants {#applicants}

Everyone who applied to this job, in columns by **stage**: New, Shortlisted, Interview, Offer, Hired, Rejected, Withdrawn. Each card shows the fit score (advice only).

- Recruiters and Admins move a card with the arrows or the stage menu.
- A Hiring manager's move is a **suggestion** that a recruiter sees and confirms.
- Open a card for the candidate's profile, CV and score breakdown.

Stage changes are recorded on the candidate's timeline and in the audit log.

## Rubric {#rubric}

What this job asks for, as a list of **criteria**. Every application is scored against it, from 0 to 100, with 1–5 stars. The score is **advice**: it orders candidates but never rejects anyone, and a recruiter can correct any criterion on an application.

How the score is calculated:

- Each criterion is judged **met** (full credit), **partial** (half), **unmet** or **unknown** (no credit). Skills, experience, education, languages and certifications are checked by fixed rules against the profile; *other requirements* and anything the rules cannot decide are judged by the AI, which must quote evidence from the CV.
- Score = credit weighted by each criterion's **weight**, as a percentage.
- If a **knockout** criterion is unmet, the score is capped at 40.
- Stars: 1 below 40, 2 from 40, 3 from 55, 4 from 70, 5 from 85.

Saving a changed rubric creates a new **version** and re-scores the job's applications in the background; manual corrections on unchanged criteria are kept. If someone else saved meanwhile, you are offered their version first.

Never use age, gender, marital status, religion, nationality or ethnicity, photos or health as criteria: such criteria are refused.

## Type (criterion) {#criterion-kind}

| Type | Judged by | Example |
|---|---|---|
| **Skill** | Rules: the profile's skills, including synonyms | "IFRS", "Excel" |
| **Years of experience** | Rules: total years from the work history | at least 5 |
| **Education** | Rules: highest level, and optionally the field | Bachelor's in Accounting or Finance |
| **Language** | Rules: the language and its level | English, Professional |
| **Certification** | Rules: certifications in the profile | "ACCA" |
| **Other requirement** | The AI, with a quote from the CV as evidence | "Experience in a refinery environment" |

Prefer the specific types: they are judged instantly and the same way every time.

## Skill {#criterion-skill}

One skill, as it is usually written, for example "IFRS" or "Python". Synonyms merged under Admin → **Settings** count too.

## Certification {#criterion-certification}

One certification, for example "ACCA", "PMP" or "CCNA".

## Language {#criterion-language}

The language, for example "English" or "Arabic", with its minimum level below.

## At least (years) {#criterion-min}

The minimum years of total work experience, 0–50 (halves allowed, like 2.5). At least three quarters of it counts as *partial* (for example 4 years when 5 are asked).

## Minimum level {#criterion-minLevel}

- **Education:** High school, Diploma, Bachelor's, Master's or PhD. A higher degree also meets it.
- **Language:** Basic, Intermediate, Professional, Fluent or Native. A higher level also meets it; one level below, or a language listed without a level, counts as *partial*.

## Fields of study (optional) {#criterion-fields}

For education: the accepted fields, separated by commas, for example "Accounting, Finance". Empty means any field. The right level in another field counts as *partial*.

## Requirement {#criterion-text}

For *Other requirement*: one requirement in plain words, judged by the AI from the CV, for example "Has worked with SAP in a manufacturing company". Keep it to one fact that a CV can show.

## Importance {#criterion-importance}

**Must have** or **Nice to have**. Only *must have* criteria can be knockouts. Importance is shown in the breakdown; the score itself comes from the weights.

## Weight {#criterion-weight}

How much the criterion counts, 1 (a little) to 5 (a lot). A criterion of weight 4 counts twice as much as one of weight 2.

## Knockout {#criterion-knockout}

For essential *must have* criteria only. If a knockout criterion is **unmet**, the score is capped at 40 (at most 2 stars) whatever the rest, so the candidate sorts below those who meet it. It still never rejects anyone, and an *unknown* answer does not trigger it.
