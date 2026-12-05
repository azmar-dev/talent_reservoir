# Social publishing (Facebook and LinkedIn)

Talent Reservoir can publish job posts to the organization's Facebook Page and LinkedIn company page (doc 07,
ADR 0017). Connecting is optional: without it every post is made by hand from the job's **Publish** tab (copy
text, download the image card, post it, paste the post's address back). Administrators set up the connections
in **Administration → Social**; the in-app help has step-by-step guides for both networks.

This file covers what the server operator needs to know.

## What runs where

- The **API** never calls Facebook or LinkedIn (ADR 0003). It builds the sign-in link, checks the browser's return
  (`state`: random, single use, 10 minutes, same Administrator; PKCE for Facebook) and stores the one-time code
  encrypted.
- The **Worker** exchanges the code for tokens, publishes posts, checks each connection daily and renews LinkedIn
  tokens. It needs outbound HTTPS to:
  - `graph.facebook.com` (Facebook)
  - `www.linkedin.com` (LinkedIn sign-in tokens) and `api.linkedin.com` (posts, image upload)
  - LinkedIn's image upload host, which LinkedIn names per upload (a `*.linkedin.com` address; the Worker refuses
    any other host)

  Add these to the egress allow-list (doc 09) when it is enforced.
- The **extractor** draws the image card (Pillow, bundled Vazirmatn font, right to left for Arabic and Kurdish).
  It has no internet access, like for CVs.
- App secrets and tokens are encrypted with ASP.NET Data Protection (rule 7). They are never returned to a browser
  or written to logs.

## The redirect address

Facebook and LinkedIn send the Administrator's browser back to
`<TALENT_RESERVOIR_PUBLIC_URL>/admin/social/callback/facebook` (or `/linkedin`). Administration → Social shows the
exact address to register in the Meta or LinkedIn app. It only has to open in the Administrator's browser (office
LAN or VPN): neither network contacts the server. Meta requires `https://`, so `TALENT_RESERVOIR_PUBLIC_URL` must be
the https address users open (it already must be in production).

## Settings

| Variable | Default | Meaning |
|---|---|---|
| `TALENT_RESERVOIR_LINKEDIN_API` | off | `true` turns on LinkedIn API posting. Leave it off until LinkedIn approves the organization's app for the **Community Management API**; until then LinkedIn is "Manual posting" in the app. |
| `TALENT_RESERVOIR_LINKEDIN_VERSION` | `202510` | The `LinkedIn-Version` header (YYYYMM). LinkedIn supports each version for about a year: raise it when you upgrade, after checking LinkedIn's [changelog](https://learn.microsoft.com/linkedin/marketing/versioning). |
| `TALENT_RESERVOIR_FACEBOOK_GRAPH_VERSION` | `v23.0` | The Graph API version. Meta supports each version for about two years ([changelog](https://developers.facebook.com/docs/graph-api/changelog)). |
| `TALENT_RESERVOIR_FACEBOOK_GRAPH_URL`, `…_FACEBOOK_DIALOG_URL`, `…_LINKEDIN_API_URL`, `…_LINKEDIN_AUTH_URL` | the public endpoints | For tests only (they point at fakes). Do not set them in production. |

Restart the API and Worker after changing them (`docker compose up -d`).

## Meta: development mode, Business verification and App Review

The Meta app can stay in **development mode** when only people with a role on the app (its Administrators,
Developers or Testers) connect it. That is the intended setup: the organization's own Page admins connect their own
Page, and the posts are public on the Page as usual.

Meta may still require, depending on the account and its policies at the time:

1. **Business verification** of the organization's business portfolio (Meta Business Suite → Settings → Security
   Centre). Needs the organization's legal documents.
2. **App Review** for `pages_manage_posts`, `pages_read_engagement` and `pages_show_list` if the app has to go
   **live** (for example, when someone without an app role must connect it). Describe the use as: "Our HR staff
   publish our own job openings on our own Page; the app is used only by our Page admins." Meta usually asks for a
   screen recording of the flow: record Administration → Social → Connect and a post being published.

See [App Review](https://developers.facebook.com/docs/app-review) and the
[Pages API](https://developers.facebook.com/docs/pages-api) documentation for the current rules.

Page access tokens obtained this way do not expire. They stop working when the person who connected loses their
role on the Page, changes their Facebook password, or removes the app. The daily check then switches Facebook to
"Manual posting" and emails the Administrators.

## LinkedIn: Community Management API approval

LinkedIn grants `w_organization_social` and `r_organization_social` only to apps approved for the Community
Management API. The app must be verified by a page admin, and LinkedIn may require organization verification.
Approval takes days to weeks; meanwhile, post by hand. Once approved, set `TALENT_RESERVOIR_LINKEDIN_API=true` and
connect in Administration → Social.

LinkedIn access tokens last about 60 days. The Worker renews them with the refresh token a week before they
expire; refresh tokens last about a year, after which an Administrator connects again (they get an email).

## Publishing guarantees

- Every post must contain the job's exact Job ID; the API and the Worker both check it.
- A post is sent once. If the Worker stops while sending, the post is marked **Failed** with a note to check the
  page, and is never re-sent automatically.
- Every connection change, publish, failure and manual "mark as posted" is in the audit log.

## Checking the first live post (acceptance)

1. Create a test Page (or use a Page you manage) and a Meta app as in the in-app guide **Connect a Facebook Page**.
2. Connect it in Administration → Social.
3. Open a job, **Publish** tab → **Create post** (Facebook, English) → **Publish now**.
4. The post shows **Published** with a **View on Facebook** link; the post is on the Page with the card.
