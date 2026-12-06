# ADR 0017 — Social publishing: card in the sandbox, OAuth through the Worker, posts sent once

- Status: Accepted
- Date: 2026-12-05

## Context

Phase 10 (doc 07) publishes job posts to the organization's Facebook Page and LinkedIn page. Doc 07 also says:

- the card image is drawn with SkiaSharp;
- OAuth callbacks are reachable only by Admins;
- the Worker does the token exchange.

Several things needed deciding:

- Where is the card drawn? It shows the organization's uploaded logo, and rule 1 keeps untrusted images out of the API and Worker.
- How does the OAuth callback work when the API has no egress (ADR 0003) and the session cookie is SameSite=Strict? A top-level navigation coming back from facebook.com carries no Strict cookie.
- Publishing is not idempotent (rule 10 asks every stage to be safe to re-run). A retried publish would post twice.
- Which languages? The user chose English, Arabic and Kurdish (Sorani), per post.
- How do we test without live accounts? The user chose a simulated API now and a live post on a test Page later.
- How does the AI write the post without seeing contact details (rule 3)? The careers email is a contact detail.

## Decision

1. **The card is drawn in the extractor sandbox, not with SkiaSharp in the Worker.**
   - `POST /images/job-card` takes JSON: texts, colours, size, language, and the logo as the clean PNG made earlier by `/images/normalize`. It returns a PNG.
   - It uses Pillow with raqm (FriBiDi and HarfBuzz) for Arabic shaping and right-to-left layout, and the bundled **Vazirmatn** font (SIL OFL 1.1). Debian has no package for it, so it is vendored in the extractor with its licence. The runtime image adds `libfribidi0`.
   - The Worker checks the answer the same way as for logos: PNG signature, size limit, and the exact width and height.
   - Sizes are 1200×630 (Facebook) and 1200×627 (LinkedIn).
   - The card shows the logo (or the organization's name), "We're hiring", the title, location and type, the Job ID and the careers email, in the post's language. Text colour follows the background's contrast. An accent with too little contrast falls back to the text colour.

2. **The OAuth callback is an app page that hands the code to the API, and the Worker exchanges it.**
   - The redirect address is `<PUBLIC_URL>/admin/social/callback/{facebook|linkedin}`. It is an SPA route under the Admin area. The page posts `{state, code, error}` same-origin to `POST /api/admin/social/{channel}/callback`; that request carries the Strict cookie and the antiforgery token. The page then removes the code from the address bar.
   - **Connect** needs step-up. It creates a random `state`, stored as a SHA-256 hash, and binds it to the Admin who started it, for 10 minutes.
   - For Facebook it also creates a PKCE verifier (S256). The verifier is stored encrypted in the row. The API decrypts only this pending value, in the callback, to add the code; it never decrypts the app secret or tokens and never calls Facebook or LinkedIn. (API and Worker share the Data Protection key ring, so this is a code boundary, not a cryptographic one.)
   - The callback compares the hash in constant time, checks the expiry and checks that it is the same Admin. It clears the state at once (single use). It then stores `{verifier, code}` encrypted and queues `social.connect`.
   - The Worker decrypts and exchanges.
     - Facebook: code → user token → long-lived user token → `me/accounts` → Page token, which does not expire. With several Pages, the Pages' ids and names are shown to the Admin, who picks one; the long-lived user token waits encrypted. Every Graph call carries `appsecret_proof`.
     - LinkedIn: code → access and refresh tokens. A first check confirms the token can act for the organization.
   - LinkedIn gets `state` but no PKCE: LinkedIn's documented 3-legged flow for server-side apps does not include it, and the client secret stays on the server.
   - Tokens go in Authorization headers or POST bodies, never in URLs. HTTP clients do not follow redirects.

3. **Posts are sent at most once.** `JobPost.SendStartedAt` is saved just before the request leaves.
   - Any failure after that, and any later run that finds the field set (a crash or a lost lease), marks the post **Failed**: "the post may or may not be on the page; check before trying again".
   - Nothing re-sends automatically; **Try again** is a person's decision.
   - Failures before the send (token refresh, network trouble reading the token) retry normally.
   - Scheduled posts move from `Scheduled` to `Publishing` with a conditional update, so two Workers cannot both queue one.
   - `job_posts` has a row version (Postgres `xmin`): two people publishing, or publishing and "mark as posted" at once, cannot both win; the second gets "changed meanwhile".
   - An opening post is never sent for a job that is no longer Open: closing a job moves its scheduled openings back to Draft, and the publish stage checks the job again.

4. **The AI never sees the careers email.**
   - Prompt `post_writing.v2` (schema `post_text.v1`) asks for a `{{APPLY}}` placeholder line.
   - The server replaces it with a localized apply line: "email your CV to … with the subject: Job ID – Title". If the AI left the placeholder out, the line is appended.
   - Job fields go through the provider's data policy (`LlmInputBuilder.ForPolicy`).
   - With no provider routed for `post_writing`, a fixed template is used. If the answer is unusable or too long, the template is used too.
   - The text's author is stored with the post: the model and prompt version, `template`, or none after a person edits it (rule 5).
   - **Amended 2026-12-06 (user request): a post carries the whole job.** Prompt `post_writing.v3` asks for every description point and every requirement (as "• " lines, plain text), plus department, employment type, level and apply-by date. The template (`template.v2`) holds the same, with the job's Markdown turned into plain text. Facebook's limit in the app rose from 2,000 to 5,000 characters (within the `post_text.v1` schema and the stored column); LinkedIn's 3,000 is LinkedIn's own. A template too long for LinkedIn shortens the description first and the requirements last; the Job ID and apply line always stay.

5. **The Job ID rule is enforced twice.** The API refuses publish, schedule and "mark as posted" unless the text contains the job's exact canonical code. The Worker checks again before sending.

6. **Capability.**
   - `NotConfigured`, `Api` or `ManualOnly` per channel.
   - LinkedIn is `ManualOnly` while `TALENT_RESERVOIR_LINKEDIN_API` is off; this is the feature flag doc 07 asks for.
   - A refused token (Facebook code 190 and similar; LinkedIn 401/403 or `invalid_grant`) switches the channel to `ManualOnly` and emails the Admins once, on the change.
   - The daily `social.check` runs from a per-minute sweep. The cross-org part is `SocialDue`, allow-listed in `SystemJobs`, and reads only org ids. It also refreshes LinkedIn tokens that expire within 7 days.

7. **Manual flow.** Publishing on a channel that cannot publish moves the post to `ManualPending`. The tab then shows: copy text, download the card, open the page, paste the post's address. The address must be https on facebook.com or fb.com (Facebook) or linkedin.com (LinkedIn), subdomains included. **Mark as posted** records it.

8. **"Position filled" update** (doc 07 §2). It is off by default and set in `organizations.settings.socialAnnounceFilled`. When a job closes, one text-only post is made per channel where the opening was published, in the same language. It goes through the normal publish stage, so on unconnected channels it becomes a manual post.

9. **Roles** (doc 06 §4): Admins manage connections. Only the Administrator who connected Facebook can choose the Page, and the choice is audited. Recruiters and Admins make and publish posts. Every connection change, publish, failure and manual publish is audited.

## Consequences

- No SkiaSharp dependency, and no image decoding in .NET.
- The extractor image is about 250 KB bigger (the fonts), and drawing a card takes the extractor's single image slot briefly.
- A redirect address on the internal https URL works: only the Admin's browser opens it. Meta requires https, which production already has.
- Tests use WireMock fakes of Graph and LinkedIn: connect with PKCE, Page choice, publish with the card, refusal leading to `ManualOnly`, LinkedIn refresh, and scheduling. The card is drawn by the real extractor container. The live Facebook post on a test Page is the remaining acceptance step, done when the organization's Meta app exists (deploy/README-social.md).
- The Arabic and Kurdish texts (apply line, template, filled text, card labels, employment types) need a native speaker's review. They live in `PostRules`.
- Data: the `social_accounts` and `job_posts` tables (doc 02).
  - `social_accounts` adds `app_id`, the encrypted `app_secret`, `page_url`, `connect_state`, the OAuth state hash with its expiry and user, the encrypted `pending` value, `page_choices` and `refresh_token_expires_at`.
  - `job_posts` adds `language`, `kind`, `text_status`, `image_status`, `text_model`, `text_prompt_version`, `send_started_at`, `created_by` and `published_by`, plus the status `Publishing`.
