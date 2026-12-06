# Companies

When your organization is a group of companies, add them here. Only Admins can change this page, and every change is recorded in the audit log.

## How companies work {#overview}

- **Candidates, mailboxes and users belong to the whole group.** A candidate who applied to one company can be found and considered for the others.
- **A job belongs to the whole group or to one company.** You choose when you create the job. A company's jobs use its own **Job ID prefix**, for example `ACME-2026-0001-K`, and each prefix counts its own jobs.
- **A company can have its own look on posts:** its name, colours, careers email and logos. Whatever it leaves empty comes from the group, on the **Organization** page.

The app itself (header, colours, sign-in page) always shows the group's look.

## Name {#name}

The company's name, unique in your group. It is shown in the job list, on the job page and, unless you set a **name on posts**, on job posts.

## Job ID prefix {#jobCodePrefix}

The letters at the start of this company's Job IDs: 2–6 capital letters, different from the group's prefix and from every other company's. With `ACME`, its jobs get IDs like `ACME-2026-0001-K`, `ACME-2026-0002-H` …, counted separately from the group's and the other companies' jobs.

Applicants put the Job ID in their email subject. If they write a different company's prefix by mistake, {{product}} still finds the job when exactly one open job has that year and number; otherwise the CV waits in **Unassigned** for a person to decide.

Changing the prefix affects **new** jobs only. Existing Job IDs, and emails that use them, keep working.

## Name on posts {#displayName}

The name shown on this company's job posts and post images, for example a shorter brand name. Empty: the company's **name**.

## Careers email {#careersEmail}

The address applicants send their CVs to for this company's jobs. It appears in its job posts next to the Job ID. Empty: the group's careers email.

It should be one of the mailboxes connected under **Mail sources**, otherwise CVs sent to it are never read.

## Primary colour {#primaryColor}

The main colour of this company's post images. Empty: the group's primary colour.

## Accent colour {#accentColor}

The second colour of this company's post images, used for highlights. Empty: the group's accent colour.

## Archived {#archived}

An archived company keeps its jobs, their applicants and their history, and its Job IDs keep working. New jobs can't be created for it. Clear the box to make it active again.

A company can be **deleted** only while it has no jobs and no logos. Otherwise archive it.

## Logos {#logos}

The logos on this company's job posts and post images: one for light backgrounds and one for dark backgrounds. Without them, the group's logos are used.

Upload a PNG, JPEG or WebP image of at most 5 MB. Like every upload, it is scanned for viruses and re-drawn as a clean PNG before it is shown, which takes a few seconds.
