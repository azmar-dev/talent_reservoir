# Candidates

Search the whole reservoir: every candidate who ever sent a CV, whatever the job, kept for the long term. Results update as you type, usually in a few milliseconds.

Hiring managers see only candidates who applied to the jobs they are added to.

Search for skills and experience. Never search or filter by age, gender, marital status, religion, nationality, ethnicity, health or photos.

## Search {#search}

Type words: a name, a job title, a skill, a company, a school, a certification, or a candidate code like `C-000123`.

- Small typos are forgiven ("acountant" finds "accountant").
- Known synonyms are included: "js" finds "JavaScript", and skills merged under Admin → **Settings** find each other.
- Matches are highlighted in the results.
- Keyboard: press `/` anywhere on the page to jump to the search box, `↓` or `Enter` to move into the results, `Esc` to clear.

Search reads each candidate's profile (titles, skills, companies, education, summary), not the full CV text. For an exact phrase anywhere in the CV, use **Exact phrase in CV text**.

## Exact phrase in CV text {#deep}

Searches the **full text** of every CV for a phrase, for example "IFRS 16" or "SAP FICO". Slower than the normal search, but it finds words that never made it into the profile.

- Type at least 3 characters. Word forms are matched (for example "managed" also finds "managing").
- A very common phrase gives "too many CVs": make it longer or more specific.
- Each person may run up to 30 of these searches a minute.
- Filters do not apply in this mode.

## Sort {#sort}

Choose what to sort by, then the direction with the arrow button beside it: **Descending** (newest, most or highest first) or **Ascending** (oldest, fewest or lowest first). Candidates without the value (for example no years of experience recorded) always come last.

| Sort | Descending puts first |
|---|---|
| **Relevance** | The best match for your words (the default). It has no direction. |
| **Last seen** | The most recently received CV. |
| **First seen** | The newest candidates. |
| **Years of experience** | The most experienced. |
| **Best fit** | The highest fit score on any job (Recruiters and Admins). |
| **Times received** | Those who applied most often. |

## Export CSV {#export}

Downloads the current results (search text, filters and sort) as a CSV file that opens in Excel, LibreOffice or Google Sheets. Admins and Recruiters only.

- Columns: code, name, email, phone, headline, current title, city, country, experience, education, skills, languages, scores, status, tags, jobs and dates.
- **Recruiters** get at most the first 500 results, and up to 10 exports a day; **Admins** up to 5,000 results. Narrow the search to export fewer.
- Every export is recorded in the audit log: who, when, how many rows, and which kinds of filter were used.
- The file holds personal data. Keep it on company storage, share it only with people who need it, and delete it when you are done.
- Cells that start with `=`, `+`, `-` or `@` get a leading `'`, so text from a CV can never run as a spreadsheet formula. A phone number therefore shows as `'+964…`.

## Saved searches {#saved}

**Save search** keeps the current words, filters and sort under a name, so you can rerun it later from **Saved searches**. Saved searches are private to you (up to 100). **Manage** lets you delete them.

## Alerts: email me new matches daily {#alerts}

Turn this on for a saved search to hear about new CVs that match it.

- **Every morning** (from 07:00 in your time zone) you get one email listing each search with new matches: its name, how many candidates arrived since the last email, and a link that opens the search. Nothing is sent on days with nothing new.
- The email never holds candidate names or other CV details: open the link to see them in {{product}}.
- In the app, **Saved searches** shows how many are new (for example *Senior accountants (3 new)*). Opening the search clears its count.
- "New" means a CV received since then: a new candidate, or someone already in the reservoir who sent a CV again.
- Changing the search, or turning the alert on, starts counting afresh. You can have alerts on up to 20 saved searches; turn one off with **Daily email** under *Manage saved searches*.
- Hiring managers only hear about candidates who applied to their own jobs.

## Match any selected skill {#anySkill}

By default, ticking several skills finds candidates who have **all** of them. Tick this to find candidates who have **at least one** of them.

## Skills {#facet-skills}

Skills from the profiles, with how many matching candidates have each. Tick one or more to narrow the results; the numbers update with every other filter. Type in **Filter…** to find a skill in a long list. Several ticked skills must all be present, unless *Match any selected skill* is ticked.

## Job title {#facet-titles_normalized}

Job titles candidates have held, in a standard form, so small differences in how a title is written count as one value. Ticking several finds candidates with **any** of them.

## Years of experience {#years}

Total years of work experience, from the work history in the CV. Fill in **Min**, **Max** or both; halves are allowed (2.5).

## Education (at least) {#education}

The highest completed level: High school, Diploma, Bachelor, Master or PhD. Choosing Bachelor also finds Master and PhD.

## Degree field {#facet-degree_fields}

The field of study of degrees, for example Accounting or Civil Engineering. Ticking several finds candidates with **any** of them.

## Languages {#facet-languages}

Languages listed in the CV. Ticking several finds candidates who speak **all** of them.

## Location {#facet-location_city}

The candidate's city as written in the CV. Ticking several finds candidates in **any** of them.

## Applied to job {#job}

Only candidates who applied to this job. A candidate keeps every application, so someone who applied to several jobs appears for each.

## Received {#received}

Candidates whose **most recent** CV arrived between these dates (both included). Leave either empty for no limit.

## Best fit score (at least) {#fit}

Only candidates whose best fit score, on any job, is at least this number (1–100). Candidates who were never scored are left out. Scores are advice only. Visible to Recruiters and Admins.

## Certifications {#facet-certifications}

Certifications listed in the CV, such as ACCA, PMP or CCNA. Ticking several finds candidates with **any** of them.

## Status {#facet-status}

| Status | Meaning |
|---|---|
| **Active** | The normal state. |
| **Do not contact** | The candidate asked not to be contacted, or should not be for now. |
| **Hired** | Already hired. |
| **Blocked** | Must not be considered again (for example after misconduct). |

Status is set on the candidate's page. It never deletes anything.

## Tags {#facet-tags}

Your own labels on candidates, for example "talent pool 2026" or "referral". Add them on the candidate's page. Ticking several finds candidates with **all** of them.
