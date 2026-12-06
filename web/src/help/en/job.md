# Job

A job's details, its **Job ID** and apply line, the **rubric** that applications are scored against, who may see it, and its applicants.

Archived jobs are read-only: restore one to change it.

## Status {#status}

The job's state and the buttons to change it: **Open job**, **Close job**, **Reopen**, **Archive** and **Restore**.

- Opening a job sets its *Opens on* date if it is empty.
- Closing an open job sets *Closes on* to today if it is empty or later.
- Reopening clears a close date that has passed.
- Archiving makes the job read-only; nothing is deleted.

## Company {#company}

Shown when your group has companies (Admin → **Companies**). Choose the company the job is for, or **Whole group**. The Job ID starts with that company's prefix, and the job's posts show that company's name, careers email and look.

It is chosen once, when the job is created, because the Job ID depends on it.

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

What candidates need, in your own words, for people to read. The AI scoring sees it as background only (lines naming a protected attribute such as age or gender are removed first); what counts toward the score is the **rubric**, so put every criterion you want scored there.

## Write with AI {#aiDraft}

Drafts the **description** and **requirements** for you from the title, department, location, employment type and level. Choose the language to write in (English, Arabic or Kurdish), then click **Write with AI**. Fill in at least the title first; the more fields you fill, the better the draft.

- It takes a few seconds. If you already wrote a description or requirements, you are asked before they are replaced.
- It is a **draft**: read it, correct it and add what only you know (salary, benefits, how the team works). Nothing is saved until you save the job.
- The AI writes requirements about skills, experience and qualifications only. It never asks for an age, gender, nationality, religion, marital status, health or photo; remove any such wording if you add it yourself.
- It needs an AI provider (Administration → AI → Routing, **Job description writing**; without one, the **Job post writing** provider is used). Each person can ask for 20 drafts an hour.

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

## Tabs {#tabs}

- **Details:** the job itself (title, description, requirements, dates), its Job ID, the subject tester, hiring managers and the scoring rubric.
- **Applicants:** everyone who applied, by stage. See [Applicants](#applicants).
- **Publish:** posts for the company's Facebook and LinkedIn pages (Recruiters and Admins). See [Publish](#publish).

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

## Publish {#publish}

The **Publish** tab (Recruiters and Administrators) makes Facebook and LinkedIn posts for this job. Each post is for one channel and one language, with a text and an image card. You check and edit them, then publish: automatically when the channel is connected (Administration → Social), otherwise by hand.

**Every post must contain this job's Job ID.** Applicants put it in their email's subject, which is how their CV is filed under this job. A post without it cannot be published, scheduled or marked as posted.

![How a job post is made and published](/help/diagrams/social-flow.svg)

## Channels {#publishChannels}

How each channel publishes right now:

| Value | Meaning |
|---|---|
| **automatic** | Connected: **Publish now** and **Schedule** send the post. |
| **by hand** | Not connected, or LinkedIn's API is not approved yet. **Post by hand** shows the steps: copy the text, download the image, post it, paste the post's address. |
| **by hand (not connected)** | Nothing is set up in Administration → Social. Same steps. |

## Channel {#postChannel}

**Facebook** or **LinkedIn**. The card is sized for the channel (1200 × 630 for Facebook, 1200 × 627 for LinkedIn). The text limit is 5,000 characters for Facebook and 3,000 for LinkedIn. The post carries the whole job: its facts, the full description and every requirement. When a job is too long for LinkedIn, the description is shortened first; the Job ID and the apply line are always kept.

## Start a post {#postCreate}

Choose the channel and language, then start the post with one of its parts. Add the other part on the post itself.

| Button | What it does |
|---|---|
| **Write from job details** | Writes the text at once from the job's own fields: the title, facts, description and requirements. No AI is used. |
| **Write with AI** | The AI writes the text; it takes a few seconds. If it can't (no AI set up, the provider busy, the monthly budget spent…), the post says why at once. Write the text from the job details or type it yourself instead. |
| **Draw image** | Draws the image card in the post image design from Administration → Social. |

Both texts end with how to apply: "To apply, email your CV to *careers email* with the subject: *Job ID – Title*", in the post's language.

## Language {#postLanguage}

| Value | Text and card |
|---|---|
| **English** | Left to right. |
| **Arabic** | Right to left, Arabic text and labels. |
| **Kurdish (Sorani)** | Right to left, Kurdish (Arabic script) text and labels. |

Write one post per language if you want several. The Job ID is always written in Latin letters and digits, exactly as shown, in every language.

## Post status {#postStatus}

| Value | Meaning |
|---|---|
| **Draft** | Being prepared. Text and card can change. |
| **Scheduled** | Will be published automatically at the time shown. **Cancel** returns it to Draft. |
| **Publishing…** | Being sent now. |
| **Published** | On the page. **View on …** opens it. Published posts cannot be changed or deleted here. |
| **Failed** | Not published; the reason is shown. Fix it and **Try again**. If the message says publishing was interrupted, open the page first: the post may already be there. {{product}} never sends a post twice by itself. |
| **Waiting to be posted by hand** | Follow the steps shown, then **Mark as posted**. |

## Text {#postText}

The post's text. You can always type in it while the post is a draft, also while the AI is writing. **Save text** keeps your text, and it wins over an AI answer that arrives later. **Copy text** puts it on the clipboard, for posting by hand.

Below it you see who wrote it: the AI (with the model and prompt version), the job's details (**Write from job details**), or a person.

- The AI only gets the job's title, location, type, seniority, description and requirements. Contact details are removed first. It never gets the careers email.
- The line telling people how to apply is added by {{product}}, not the AI: "To apply, email your CV to *careers email* with the subject: *Job ID – Title*" (in the post's language). The careers email comes from Administration → Organization.
- The counter shows the length against the channel's limit. A red note means the Job ID is missing.

Always read AI text before publishing: it is a draft, not a decision.

## Write the text again {#postRewrite}

**Write from job details** and **Write with AI** replace the text in the box with new text. When the box holds text you typed or changed, you are asked first. If the AI can't write it, the text you had stays and the reason is shown.

## Image card {#postCard}

A picture shown with the post: the organization's logo (or name), "We're hiring", the job title, location and type, the Job ID and the careers email. It uses the colours from Administration → Organization (the primary colour as background). It is drawn in the isolated sandbox, like every uploaded file. **Draw image** draws it, and **Draw again** redraws it, for example after changing the logo, colours or job title.

**Download** saves it as a PNG file and **Copy image** puts it on the clipboard, so you can paste it into a post you make by hand. Some browsers can't copy images; use **Download** there.

## Publish now {#postPublish}

- **Connected channel**: sends the post now. It is sent once; if something goes wrong the post shows **Failed** with the reason, and you decide whether to try again.
- **Not connected**: **Post by hand** starts the manual steps.

Publishing needs the job to be **Open**, the Job ID in the text, and the text and card finished.

## Publish at {#postSchedule}

Pick a date and time (your browser's time zone), at least 2 minutes and at most 90 days ahead, then **Schedule**. Only for connected channels. The post goes out within a minute of that time.

## Post by hand {#postManual}

1. **Copy text** copies the post's text.
2. **Download image** saves the card.
3. **Open …** opens the page (the page address from Administration → Social, if set). Create the post there with the text and image.
4. Open the post you made, copy its address, paste it, and click **Mark as posted**.

## Address of the post you made {#postUrl}

The `https://` address of the post on Facebook (`https://www.facebook.com/…`) or LinkedIn (`https://www.linkedin.com/feed/update/…`). Other sites are not accepted. It is stored with the post and recorded in the audit log.
