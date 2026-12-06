# Social publishing

This page connects the organization's **Facebook Page** and **LinkedIn page**, so job posts made on a job's **Publish** tab can be published from {{product}}. Connecting is optional: without it, every post can still be made **by hand** (copy the text, download the image, post it yourself, then paste the post's address back).

How a connection works:

1. An Administrator enters the app credentials (from Meta or LinkedIn) and clicks **Connect**.
2. The browser goes to Facebook or LinkedIn. You sign in there and allow access.
3. Facebook or LinkedIn send the browser back to {{product}} with a one-time code. {{product}} checks that this sign-in started here, from your account, in the last 10 minutes.
4. The background service exchanges the code for an access token and stores it encrypted. Tokens never reach any browser.

Every connection change, post and publish is recorded in the audit log.

![How a job post is made and published](/help/diagrams/social-flow.svg)

Step-by-step guides:

- [Connect a Facebook Page](guide:facebook)
- [Connect a LinkedIn page](guide:linkedin)

## Connection status {#status}

| Value | Meaning |
|---|---|
| **Publishing automatically** | Connected and working. **Publish now** and **Schedule** send posts directly. |
| **Manual posting** | Posts are made by hand. For LinkedIn this is normal until LinkedIn approves the organization's app. It also appears when Facebook or LinkedIn stopped accepting the connection (a password change, removed permission, or an expired token). Administrators get an email when that happens. Connect again to go back to automatic. |
| **Not connected** | Nothing is set up. Posts are made by hand. |

Next to it, while connecting: *Waiting for sign-in*, *Connecting…*, *Choose a Page* or *Connection failed* (the reason is shown above the form).

The connection is checked once a day. **Check now** checks it immediately.

## Meta App ID {#fbAppId}

The number that identifies your organization's Meta app, from [Meta for Developers](https://developers.facebook.com/apps/) → your app → **App settings → Basic**. See the [Facebook guide](guide:facebook), step 1.

Changing it (or the secret) disconnects the Page: connect again afterwards. Saving it needs your password and authenticator code.

## Meta App secret {#fbAppSecret}

The app's secret, from the same **App settings → Basic** page (**Show**). It is stored encrypted and never shown again. Leave the field empty to keep the stored one. Saving a new one needs your password and authenticator code, and disconnects the Page.

## LinkedIn Client ID {#liAppId}

From the [LinkedIn Developer Portal](https://www.linkedin.com/developers/apps) → your app → **Auth** tab. See the [LinkedIn guide](guide:linkedin).

## LinkedIn Client secret {#liAppSecret}

The **Primary Client Secret** from the app's **Auth** tab. Stored encrypted, never shown again; leave empty to keep the stored one.

## LinkedIn organization ID {#liOrganizationId}

The number that identifies the company page posts go to. Open the page as an admin: the address is `https://www.linkedin.com/company/12345678/admin/…`, and `12345678` is the ID. The person who connects must be a **Super admin** or **Content admin** of that page.

## Page address {#pageUrl}

The public address of the Facebook Page or LinkedIn page, for example `https://www.facebook.com/examplepage` or `https://www.linkedin.com/company/example`. **Open page** uses it when a post is made by hand. Only `https://` addresses on facebook.com or linkedin.com are accepted. For Facebook it is filled in when the Page is connected, if empty.

## Redirect address {#redirectUri}

The address Facebook or LinkedIn send the browser back to after sign-in. Copy it exactly into the app's settings:

- **Meta**: in the app's login settings, under **Valid OAuth Redirect URIs**.
- **LinkedIn**: on the app's **Auth** tab, under **Authorized redirect URLs for your app**.

It is built from the server's public address (`TALENT_RESERVOIR_PUBLIC_URL`). The address only has to work in your own browser: Facebook and LinkedIn never contact the server. Meta accepts only `https://` addresses here.

## Connect {#connect}

Needs the app ID and secret saved first (and, for LinkedIn, the organization ID). You confirm your password and authenticator code, then the browser goes to Facebook or LinkedIn:

- **Facebook**: sign in as someone who manages the Page. Allow the app to manage the Page's posts and to show the list of Pages. If you manage several Pages, {{product}} asks which one to use.
- **LinkedIn**: sign in as an admin of the company page and allow the requested access.

The sign-in link works once, for 10 minutes, and only for the Administrator who clicked **Connect**. **Disconnect** forgets the tokens; the app ID, secret and page address stay.

## Choose a Page {#choosePage}

The Facebook account that signed in manages more than one Page. Pick the one job posts go to. Only Page names and numbers are shown here; the access stays encrypted on the server.

## "Position filled" update {#announceFilled}

Off by default. When on, closing a job posts a short update ("The … position (Job ID) has been filled. Thank you to everyone who applied.") on each channel where the job's opening was published, in the same language. On a channel that is not connected, the update waits on the job's Publish tab to be posted by hand.

## Post image {#card}

Every job post gets an image: the job's title and Job ID, with your logo and colours. This section decides how that image looks, for every new post. Images of posts already made stay as they are; to redraw one, remake the post's image on the job's Publish tab.

The image is drawn on the server, in the sandboxed document service, from built-in layouts. No image or file is uploaded here: the logo comes from **Organization → Branding**.

## Layout {#cardLayout}

- **Classic**: your main colour as the background, the title large, the Job ID and how to apply in a footer.
- **Bold banner**: a light background, a two-colour ribbon headline with a megaphone, a tagline, up to three highlights with icons, the title on a coloured panel and an "apply" button. Soft waves in your colour run along the bottom.
- **Minimal**: white, with a coloured edge and a large dark title. Quiet and easy to read.
- **Split**: a panel in your main colour with the logo and headline, beside the job (or above it on square and portrait images).

When something does not fit, the whole design shrinks a little. Below a readable size, optional parts are left out, in this order: tagline, highlights, location line, organization name. Arabic and Kurdish images are laid out right to left.

## Size {#cardSize}

- **Landscape** is the size Facebook and LinkedIn show for link images (1200 × 630, LinkedIn 1200 × 627). It suits the Classic and Split layouts best.
- **Square** (1080 × 1080) and **Portrait** (1080 × 1350) take more room in the feed and leave space for every part of the Bold banner.

## Colours {#cardColours}

By default the image uses the main and accent colours set in **Organization → Branding**, so it changes when the branding does. Turn this off to choose colours for post images only.

Text colours are chosen for contrast automatically: light text on a dark main colour, dark text on a light one. An accent that would not stand out is replaced with a readable one.

## Main colour {#cardPrimary}

The background of the Classic layout and of the Split panel; the ribbon, panel and button of the Bold banner; the edge and headline of the Minimal layout.

## Accent colour {#cardAccent}

The short bar and "We're hiring" line on the Classic layout, the second ribbon of the Bold banner, and the bar on the Split panel.

## Parts shown {#cardParts}

Untick a part to leave it out of every image. The space it leaves is used by the rest. The title and Job ID are always shown, because applicants need the Job ID in their email subject.

- **Logo**: the logo from Organization → Branding. The layout chooses the version made for its background (for a light or a dark background) and uses the other one if only one was uploaded.
- **Organization name**: shown where the logo would be, when there is no logo or the logo is turned off.
- **How to apply**: the careers email address from Organization → Settings.

## Wording {#cardWords}

The headline, tagline and button text, per language. Leave a box empty to use the built-in wording shown in grey. The built-in wording depends on the layout: the Bold banner says "We're hiring now!".

## Language {#cardLanguage}

Which language's wording you are editing. The preview shows the same language. A post's image always uses the post's own language.

## Headline {#cardHeadline}

The line above the title ("We're hiring"), or the ribbon on the Bold banner. Up to 60 characters.

## Tagline {#cardTagline}

A sentence or two about working with you. When it starts with a short sentence ("Join our team!"), the Bold banner shows that part larger. Up to 160 characters. It is the first part left out when space runs short.

## Button {#cardButton}

The words on the "apply" button of the Bold banner and Split layouts, above the careers email address. Up to 30 characters.

## Highlights {#cardHighlights}

Up to three short reasons to apply, each with an icon: "Meaningful work", "Growth opportunities", "Great team culture" unless you change them. Words are per language. A highlight with no words in a language shows its English words, or is left out if it has none. Remove all three to show no highlights, or untick **Highlights** under Parts shown.

Avoid anything about age, gender, family, religion, nationality or health: highlights describe the job and the workplace, not the people wanted.

## Preview {#cardPreview}

The design as it stands in the form, drawn for a sample job ("Senior Accountant"), with your logo, colours and careers email. It updates about half a second after each change, before anything is saved. Real posts use the job's own title, location and Job ID.
