# 08 — Frontend (React)

**Decision: React 19 + TypeScript + Vite** over Blazor. Reasons: the snappiest search-as-you-type UX (no SignalR round-trips as in Blazor Server, no large WASM payload), the best ecosystem for virtualized tables and the pdf.js viewer, and it decouples the UI if this becomes a product.

## Libraries

TanStack Router (file-based, typed search params), TanStack Query, TanStack Table plus TanStack Virtual, Tailwind CSS, shadcn/ui (Radix), react-hook-form plus zod, pdfjs-dist, date-fns (user time zone, falling back to the org default), lucide-react. The API client is **generated from OpenAPI** (`openapi-typescript` plus `openapi-fetch`). No hand-written DTO types.

## Layout & pages

```
/login, /login/2fa, /setup-2fa, /forgot-password
/accept-invite#token=…, /reset-password#…, /confirm-email#…, /lock-account#…   (tokens in the fragment, ADR 0006)
/                       Dashboard: new CVs today/week, unassigned count, pipeline health, open jobs with counts
/candidates             Reservoir search (main screen)
/candidates/:id         Candidate profile
/jobs                   List (All / Open / Draft / Closed / Legacy / Archived), search by title, code or department
/jobs/new, /jobs/:id    Job editor: details, Job ID with the apply subject, status actions, rubric builder, hiring-manager access,
                        subject tester (Phase 2); publish tab and applicants tab with kanban by stage come later
/inbox/unassigned       Applications needing attribution
/admin/backlog          Backlog attribution (clusters → map to jobs)
/admin/pipeline         Stage counters, failures, retry
/admin/sources          Mail sources (add/test/enable)
/admin/ai               Providers, routing, data policy, spend
/admin/social           Facebook/LinkedIn connections
/admin/users            Invite, roles, job access, reset 2FA
/admin/organization     Name, appearance (colours, fonts, light/dark, live preview), logos, careers email, job code prefix, time zone, phone region
/admin/settings         File lifecycle, allowed networks, skills & synonyms
/admin/storage          Bytes per tier, archive stats
/admin/audit            Audit log
/me                     Profile & security (sessions, 2FA, password, email)
```

## Search screen (most important)

- A single search box at the top that queries as you type (debounce 120 ms, cancel in-flight requests with AbortController, keep previous results visible while loading: `placeholderData: keepPreviousData`).
- Left facet panel: skills (searchable multi-select with counts), job title, education level, degree field, years-of-experience range slider, languages, location, applied jobs, received date range, fit score, status, tags. Facet counts update live.
- **All state lives in the URL** (shareable and back-button safe).
- Results list is virtualized: name, headline, top skills chips, years, education, times received, jobs-aimed tags, best fit stars, last seen. Highlights from Meili `_formatted`.
- Keyboard: `/` focuses search, `j`/`k` move, `Enter` opens, `Esc` clears.
- Shows "N results in X ms" (from the server's `processingTimeMs`).
- Saved searches dropdown.

## Candidate profile

- Header: name, code, contact (click to copy), status, tags, times received, first and last seen.
- Tabs:
  - **Overview** (structured profile, editable fields with `source = Manual`)
  - **CV** (pdf.js viewer of the sanitized PDF, with a version switcher across documents)
  - **Applications** (each job with date, source mailbox, attribution badge, stage, fit score plus an expandable per-criterion breakdown with evidence and override)
  - **Emails** (list of messages that delivered CVs: date, mailbox, subject)
  - **Notes**
  - **Activity** (audit entries for this candidate)
- Actions: change stage, add to job (manual application), merge, export, "Find similar".
- Archived file indicator; purged files show "File removed by policy — data retained".

## Quality bars

- Accessibility: keyboard navigable, labels, contrast AA.
- Bundle: route-level code splitting. pdf.js loaded only on the CV tab.
- No `dangerouslySetInnerHTML`, except Meili highlight HTML, which is sanitized (allow only `<em>`).
- Playwright e2e covers login with TOTP, searching with filters, opening a CV, creating a job and posting (ManualOnly path), and the email change flow.
- Theming (ADR 0007): colours, fonts, corners, header style and light/dark come from `GET /api/branding` and are applied as CSS variables by `ThemeProvider`; components use only theme tokens (`bg-primary`, `text-muted-foreground`, …), never fixed colours, and contrast is enforced in `lib/theme.ts`. Each user can choose light or dark for their browser.
- RTL readiness: use logical CSS properties (`ms-*`/`me-*`, `start`/`end`) so Arabic or Kurdish UI can be added later. Strings go through an i18n layer (`i18next`) from day one, English only for now.
