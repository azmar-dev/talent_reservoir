# ADR 0007 — Organization branding: theme settings and scanned logo uploads

- Status: Accepted
- Date: 2026-12-03

## Context

The first deployment has a brand kit (colours, fonts, logos) and wants the app to look like it, with admins able to change the logo and the overall look later. Two rules constrain this:

- **Rule 15 (company-agnostic):** no organization's name, logo, colours or fonts may be hard-coded. Doc 02 had a small `branding` object (`logo_media_key`, `primary_color`, `secondary_color`, `font_family`) with free-text font and no upload path.
- **Rule 1:** the API and Worker never open an uploaded file. Logo upload therefore needs the scan-and-sanitize path that Phase 4 builds for CVs.

## Decision

1. **Theme settings live in `organizations.settings.branding`:**
   - colours: `primary_color`, `accent_color`, `dark_surface_color` and `muted_color` (hex only)
   - fonts: `heading_font` and `body_font`, as keys from a bundled list (`system`, `inter`, `noto-sans`, `vazirmatn`, `noto-kufi-arabic`, `jetbrains-mono`; all OFL-1.1, from `@fontsource-variable`, served from our origin)
   - style: `corner_style` (square, soft or round), `header_style` (plain or brand) and `default_mode` (light, dark or system)

   They are closed lists and hex values only: no free-text CSS and no remote fonts. `secondary_color`, `font_family` and `logo_media_key` are dropped; old JSON still parses.
2. **The web app derives the CSS variables at runtime** (`web/src/lib/theme.ts`) for light and dark mode, and adjusts colours where needed so that every text/background pair meets WCAG AA. Each user can override light or dark for their own browser. The product's neutral theme applies when nothing is set.
3. **Logos are media assets, not settings.** A `media_assets` table (org-scoped) has three slots: `LogoLight`, `LogoDark` and `Icon`, with at most one active asset per slot (a partial unique index).
   - **API:** accepts the raw bytes (PNG, JPEG or WebP by declared type, 5 MB), hashes them, stores them in `cv-quarantine` under `{org}/media/{sha256}`, and queues a row. It never looks inside them.
   - **Worker:** claims rows with `FOR UPDATE SKIP LOCKED` (allow-listed raw SQL that returns only `id` and `org_id`, ADR 0002), then:
     - re-checks the hash
     - scans with ClamAV (fail closed: an outage retries with backoff, never skips the scan)
     - sends the bytes to the extractor
     - stores the PNG it returns in `media` under `{org}/branding/{sha256}.png`
     - activates it only if the row is still pending (a newer upload or a removal wins)
   - **Extractor:** `POST /images/normalize?kind=logo|icon` with Pillow:
     - allows only PNG, JPEG and WebP decoders
     - checks pixel count (40 MP) and size (5 MB) before decoding
     - takes the first frame only and applies the EXIF orientation
     - trims transparent margins from logos and fits them in 1200×400; pads icons to 512×512
     - redraws onto a fresh RGBA canvas, so no metadata or ancillary chunks survive

     **SVG is refused**, because it is active content. This is a small part of Phase 4 brought forward. Raw bytes travel in the request and response instead of presigned URLs (images are at most 5 MB).
   - Every step is audited (`org.branding_image.*`). Rejected files stay in quarantine.
4. **`GET /api/branding` and `GET /api/branding/images/{id}` are anonymous,** so the sign-in page can show the logo.
   - The organization is the signed-in user's. Before sign-in it is the only organization if exactly one exists; with several organizations the answer is the neutral theme. The endpoint sets the tenant itself, so images are still served through the tenant query filter.
   - Branding is not secret, and the app is only reachable from the LAN or VPN.
   - Images are served only when Ready and active, as `image/png`, with `Content-Security-Policy: default-src 'none'; sandbox`, `Cross-Origin-Resource-Policy: same-origin`, `nosniff`, and `private, max-age=31536000, immutable` caching (the id changes on every upload).
   - Both public endpoints share the per-IP limit used by the health endpoints.
5. **Relaxed headers are opt-in.** The image endpoint carries `ImmutableImageAsset` metadata, and only then does the security-header middleware send the image headers. For every other response it still overwrites CSP and, under `/api`, `Cache-Control: no-store`, so no endpoint can weaken them by accident.
6. **Concurrency and robustness (security review, 2026-12-03):**
   - Upload, remove and activation of a slot run in one transaction under a Postgres advisory lock per (org, slot). The last upload accepted always wins, and every replaced or removed asset is audited.
   - The claim counts attempts, so a Worker crash cannot loop an item forever. Batches are 3 items.
   - The Worker bounds the extractor's answer (4 MB), checks the PNG signature and dimensions (magic bytes only), and never decodes the image.
   - The extractor handles one image at a time, off its event loop, with a 16 MP limit, and shrinks the image while decoding.

## Consequences

- An organization's brand is data: changing it needs no deploy, and the repo stays company-agnostic. Brand-kit files are kept out of git.
- A new logo shows a few seconds after upload (Worker poll, scan, re-encode). The admin page polls and shows the status and any refusal reason.
- The quarantine → ClamAV → extractor path now exists in a small form. Phase 4 extends it (`pipeline_jobs`, presigned URLs for large files) rather than starting from nothing.
- With more than one organization, sign-in pages show the organization named by `TALENT_RESERVOIR_PUBLIC_ORG` (a slug), or stay neutral if it is unset. Host-based resolution can replace this when real multi-tenancy arrives.
- Replaced and rejected uploads stay in storage. A clean-up job for unreferenced objects can come with the file lifecycle work (Phase 11); infected samples are kept for audit.
