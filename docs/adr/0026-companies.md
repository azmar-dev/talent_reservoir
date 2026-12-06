# ADR 0026 — Companies inside a group

- Status: Accepted
- Date: 2026-12-06

## Context

The first deployment is a group of companies. The owner asked for jobs to be organised by company, so that a job post, its Job ID and its look say which company is hiring. Asked how this should work, they chose (2026-12-06):

- **Companies inside one group.** One organization (the tenant, rule 14) holds several companies. It is not one tenant per company.
- **A shared candidate pool.** Candidates, mailboxes and users belong to the group. A candidate who applied to one company can be found for the others.
- **A job belongs to the group or to one company.**
- **Per-company branding:** the name on posts, colours, careers email, logos, post image design and social pages.
- **Optional restriction of users to some companies.** A restricted Recruiter sees only the jobs of their companies plus group-wide jobs, and only the candidates who applied to those jobs. Admins see everything. Hiring managers keep their per-job access.
- **Each company has its own Job ID prefix**, and each prefix numbers its own jobs (`ACME-2026-0001-K`).
- **Social pages: the group's by default.** A company without its own connected pages posts through the group's pages, under the company's name, logo and colours.

## Decision

1. **`companies` table** (doc 02):
   - Columns: name, `job_code_prefix`, settings and `archived`. Tenant-scoped, and audited (`company.created`, `company.updated`, `company.deleted`).
   - The prefix is 2–6 capitals and unique in the organization. It may not be the group's own prefix, and the group's prefix may not be changed to a company's.
   - A company is deleted only when no job and no shown or pending logo refers to it. Otherwise it is archived: it keeps its jobs and their history, and gets no new jobs.
   - Jobs, media assets and (stage 4) social accounts refer to it by a composite `(org_id, company_id)` foreign key, so a row can never point at another organization's company.
2. **Settings fall back to the group's.** `CompanySettings` holds `display_name`, `primary_color`, `accent_color`, `careers_email` and `social_card`. Each one is null when it should be the group's.
   - `PublicBrand.Of(group, orgName, company)` combines them. It is the one place that decides what the public sees for a job.
   - The app's own look (header, theme, sign-in page, browser icon) stays the group's.
3. **Jobs.** `jobs.company_id` is null for a group-wide job. It is chosen at creation and never changes, because the Job ID depends on it.
   - A job's careers email is its company's, else the group's.
   - The job list shows the company and filters by it (`company=<id>` or `company=group`).
4. **Job ID numbering per prefix.**
   - `job_code_sequences` is keyed by `(org_id, prefix, year)`. Jobs are unique by `(org_id, code_prefix, code_year, code_seq)`.
   - The migration gives the existing counter the group's current prefix. Its value is at least every number already issued, so no Job ID is issued twice.
   - A side effect: changing the group's prefix now starts the new prefix at 1. The old and new IDs still differ by prefix, and the old IDs keep working.
5. **Matching codes in subjects** (`JobCodeResolver`):
   - The matcher knows every prefix in use: jobs, companies and the group's.
   - A code is looked up by prefix, year and number. `Exact` still needs a valid check character.
   - A known prefix with no such job (an applicant wrote another company's prefix) is `Probable` only when exactly one open job has that year and number. Otherwise nothing matches, and a person decides in Unassigned.
   - The matcher keeps the same number under two prefixes as two codes.
6. **Company logos.**
   - `media_assets.company_id` is null for the group's images. The "one shown image per slot" index becomes `(org_id, company_id, purpose) WHERE active`, with NULLS NOT DISTINCT.
   - The slot lock includes the company.
   - Companies have light and dark logos only. They go through the same quarantine, ClamAV and extractor re-encoding (ADR 0007), at `/api/admin/companies/{id}/images/{slot}`.
7. **A prefix stays with its owner.** A company may not take a prefix under which the group or another company has issued Job IDs, and the group may not take one a company used. The allocator never goes below the highest number already issued under a prefix, so going back to an earlier prefix continues its numbering.
8. **Company careers addresses are the organization's own.** Like the group's careers email and the mailboxes, they never become a candidate identifier, so two applicants who quote the same address are not merged (doc 03 §5).
9. **API.**
   - `GET /api/companies` lists id, name, prefix and archived, for every signed-in user (the job form and filters).
   - `/api/admin/companies` is for Admins only: list, create, update, delete and logos.
   - Request bodies are capped at 16 KB and validated. Name and prefix races are caught by the unique indexes and returned as 409.

### Planned stages (same decisions; not built yet)

10. **Restricted users (stage 3).**
   - A `user_companies` table limits a Recruiter to some companies. No rows means the whole group.
   - A restricted Recruiter's job scope is the jobs of their companies plus group-wide jobs. It applies to the job list, candidates, search, the dashboard, saved-search alerts and scoring.
   - The Unassigned inbox is hidden from restricted users, because its CVs have no job yet.
   - The Hiring-manager limits (tags, quality score, editing, own notes only) stay separate from the job scope.
11. **Social per company (stage 4).**
   - Social accounts get a `company_id`. Posts use the company's connected page, else the group's.
   - Post text and image use the company's `PublicBrand`, including its own post image design when it has one.

## Consequences

- A tenant still means one organization. Companies are a level inside it, not a second tenancy, so rule 14's filter is unchanged. Company rows are read through the org filter, so another organization's company id is "not found".
- Probable matches are slightly stricter: a wrong prefix used to match whenever the open job's number fitted, and now it needs that number to be unambiguous.
- Rolling the migration back fails when two prefixes have used the same year and number, because the old unique index cannot hold them. Down keeps the highest counter per year and drops company logos.

## Security review (2026-12-06)

- H1 (company careers addresses could merge candidates): fixed, decision 8.
- M1 (a prefix reused by another owner could block job creation and make Job IDs ambiguous): fixed, decision 7.
- M2 (deleting a company raced with a logo upload): the delete now runs in one transaction under the company's slot locks; only uploads that can never be shown are handed to the group; a foreign-key race returns 409.
- L1 (`$` accepted a trailing newline in prefixes): `\z` everywhere; a check-constraint failure returns 400.
- L3 (control characters in the display name and careers emails): refused; careers emails must be one plain address, for the group too.
- Accepted:
  - L2: two Admins changing the group prefix and a company prefix at the same moment could both pick the same prefix. Codes stay unique because the counter is shared; about 8 users.
  - L4: the check character covers the year and number, not the prefix, so a typo between two companies' prefixes can name the other company's job with the same number. Changing it would change the code format for every existing ID.
  - L5: every signed-in user can list company names and prefixes, which is needed for the job form and filters; it carries no settings. Revisit with stage 3.

