# ADR 0025 — Post image designs

- Status: Accepted
- Date: 2026-12-06

## Context

Job posts carry an image card (ADR 0017), drawn in one fixed design. The owner asked (2026-12-06) for a setting that lets the organization change how post images look, "to allow freedom … and include variety of choices". They shared a reference design: a light card with a two-colour ribbon headline, a tagline, three highlights with round icons, the title on a coloured panel and an "apply" button. Asked how far the freedom should go, they chose **built-in layouts only**: several designs whose texts, colours, size and parts can be changed, with a live preview, and no uploaded background images.

The reference image belongs to a real organization. It is a style reference only and is not committed (rule 15).

## Decision

1. **Four built-in layouts, drawn by the extractor.**
   - The layouts are `classic` (the earlier design, now with optional tagline and highlights), `banner` (after the reference: a ribbon headline with a megaphone, highlights with round icons, the title on a panel, an apply button, waves in the brand colour), `minimal` and `split`.
   - Each comes in three sizes: `landscape` (the channel's link-image size, 1200×630 or 1200×627), `square` (1080×1080) and `portrait` (1080×1350).
   - The renderer stays in the sandbox (rule 1: it decodes the uploaded logo). It is a small layout engine: each layout stacks parts in a column, or two columns for the wide banner and split layouts.
   - When the parts do not fit, everything shrinks a step. Below 85 % of the designed size, the optional parts are left out first, in a fixed order: tagline, highlights, location line, organization name. Only then does it shrink further. When there is room to spare, the design grows (up to 150 %) and the rest is shared out between the parts.
   - Arabic and Kurdish mirror: right-to-left text, brand side on the right, the megaphone flipped.
   - Text colours are picked for contrast, and an accent that would not read is replaced.
2. **Icons.** The bundled `Lucide-Subset.ttf` holds 22 icons from Lucide 1.88.0 (ISC; `tools/lucide_subset.py`, listed in THIRD_PARTY_NOTICES). Highlights may use 19 of them; the megaphone, pointer and mail are for the layouts. The web app shows the same icons from `lucide-react`.
3. **Stored in organization settings.** The design is `organizations.settings.socialCard` (`CardDesign`), with these fields:
   - layout, size, `useBrandColors` or own `primary`/`accent`;
   - six "show" switches: logo, organization name, details, tagline, highlights, apply;
   - wording per language (headline ≤ 60, tagline ≤ 160, button ≤ 30);
   - up to three highlights, each an icon with words per language (≤ 40).

   Empty wording falls back to built-in wording, per layout and language: the banner says "We're hiring now!". With no highlights set, three built-in ones are used, and an empty list shows none. The job title and Job ID are always drawn.

   The API trims the texts and drops empty ones before saving. `PUT /api/admin/social/card` is for Admins only, validated and audited (`social.settings_changed`). The extractor validates every field again.
4. **One request builder.** `JobCardRequests.Build` turns the design, the branding and a job into the extractor request, for posts and for the preview alike. The logo is the variant made for the surface it sits on (the dark-background logo on a dark classic or split panel, otherwise the light one), and falls back to the other variant. Post images keep their stored PNG. A new design applies to images made after it is saved.
5. **Live preview through the Worker.** The API has no egress, and the extractor is reached from the Worker for images (ADR 0003).
   - `POST /api/admin/social/card/previews` stores a `card_previews` row with the unsaved design and a language, and queues `social.card_preview` at live priority. The page polls `GET …/previews/{id}` and shows `GET …/previews/{id}/image`.
   - The design is drawn with a sample job ("Senior Accountant", `JOB-0000-0000`, no organization facts) and the organization's real logo, colours and careers email.
   - Only the requester can read a preview; anyone else gets 404.
   - A new request clears the image of the person's older previews and fails their pending ones, so one image per Admin is kept. A queued drawing for an older preview finds it no longer pending and does nothing (rule 10).
   - Limits: 300 an hour per person (counted under a per-person advisory lock, `CardPreviewLock`), and drawings older than 1 minute are skipped. The page asks 0.6 s after the last change.

## Consequences

- The extractor request gains `layout`, `show`, `highlights`, `text.tagline` and `text.button`. All are optional, and an old request still draws the classic card.
- `PostRenderStage` checks the returned size against the design's size, not the channel's alone.
- Arabic and Kurdish built-in wording and highlight labels need a native speaker's review, like the post labels.

## Security review (2026-12-06)

No Critical or High findings.

- **M1:** `PUT /api/admin/organization` sent back the settings it had loaded, so a stale copy could undo a newer design, unnormalized. It now keeps the stored `socialCard`, as it already did for the file lifecycle, and validates the merged settings.
- **L1:** the preview image is served like post images: sandboxed CSP (`SandboxedFile`) and `Content-Disposition: inline`.
- **L2:** texts with invisible format characters (Unicode Cf: direction overrides, zero-width spaces) are refused by both the API and the extractor. The image's direction comes from the language.
- **L3:** an explicit JSON `null` for the design, its wording or a highlight is a validation error, not a server error.
- **L4:** the audit entry records the design before and after. It holds no personal data.
- **L5 (accepted):** preview rows are cleaned up only by the requester's next request. That is one image per Admin (≤ 4 MB) plus image-less rows of at most about 16 KB, so a few MB per Admin.
- **L6 (accepted):** a drawing takes 0.1–1.4 s on the extractor's shared image slot. Previews run one at a time and superseded ones are skipped before drawing. 300 an hour per person is acceptable for about 8 users, and a lower cap would interrupt normal editing.
- **Also found:** text without spaces (in the title, the ribbon headline or highlights) is broken onto lines, or clipped, inside the card instead of running past its edge.
