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
/inbox/unassigned       Applications needing attribution (filters: all, historical, new, AI suggestions; search, mailbox, received dates, city of residence; bulk assign / accept, ADR 0015)
/admin/backlog          Backlog import: estimate → start/pause, progress (processed/total, ETA, spend), subject clusters → map or
                        create legacy job, AI attribution (ADR 0015)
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

## As built (Phase 8, ADR 0014)

- **Pages:**
  - `/` dashboard;
  - `/candidates` search;
  - `/candidates/:id` profile, with `?tab=cv|applications|emails|notes|activity` and `&doc=<version>` for the CV;
  - `/jobs/:id?tab=applicants` kanban;
  - `/inbox/unassigned`;
  - `/admin/settings` skills & synonyms.
- **Highlights:** the server returns them as text segments, rendered with `<mark>`. There is no `dangerouslySetInnerHTML` anywhere.
- **Search screen:**
  - State is kept in the URL with short keys, parsed defensively in `lib/search-params.ts`.
  - The results are virtualized with `@tanstack/react-virtual`.
  - The "Exact phrase in CV text" toggle uses `POST /api/search/text`.
- **CV viewer:** pdf.js paints the sanitized PDF on canvases. pdf.js is in its own chunk, loaded only with the CV tab, and its worker is a same-origin file.
- **Profile:** fields edited by hand show "Edited" and keep their value on re-extraction. "Use AI value" undoes an edit.
- **HiringManagers:**
  - On a profile, they suggest a stage instead of setting it.
  - On the applicants board, moving a card is a suggestion.
- **Applicants board:** cards move with buttons or a menu instead of drag-and-drop.
- **Not built yet:**
  - "Export CSV" (Phase 12): the current search, Admins and Recruiters only; downloaded through `POST /api/candidates/export`, audited (`candidate.exported`, row counts only);
  - "Find similar" (Phase 7b);
  - merge and split buttons (the Admin API exists);
  - file lifecycle and allowed networks in settings (Phase 11);
  - Playwright for the email change flow and ManualOnly posting (Phases 1 and 10 specs).

## In-context help (Phase 9b, ADR 0016)

- **Where it shows:** a "?" (`HelpButton`) sits beside every field and every control that could be unclear. `Field` requires a `help` topic (`"<page>.<section>"`, or `null`). The header's **Help** button, and the one on the sign-in pages, open help for the current page.
- **The sidebar** (`help-sidebar.tsx`):
  - sits at the end edge, at most half the page wide;
  - is not modal (nothing dims the page), but a click anywhere outside it, or moving to another page, closes it; another "?" switches the topic instead;
  - opens at the clicked field's section and highlights it;
  - guide links open inside it, with **Back**;
  - Esc returns focus to the "?" that opened it.
- **Content:**
  - one Markdown file per page in `web/src/help/en`, plus step-by-step guides in `en/guides`;
  - `## Title {#id}` marks a section, and `{{product}}` stands for the product name;
  - only `https://`, `guide:` and `#` links, and images under `/help/`.
- **Images:**
  - diagrams are hand-written SVG in `web/public/help/diagrams`;
  - screenshots in `web/public/help/screens` are regenerated with `cd tests/e2e && pnpm screens`, on synthetic data.
- **Tests:**
  - `src/help/coverage.test.ts` checks that topics, sections, pages, links and images all resolve;
  - the e2e test `help.spec.ts` fails if a visible input has no "?" beside it or no `data-help-scope` block around it.

