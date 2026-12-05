# Connect a LinkedIn page

LinkedIn lets apps post for a company page only after LinkedIn approves the app for its **Community Management API**. Until then, LinkedIn posts are made **by hand** from the job's Publish tab: copy the text, download the image, post it on the page, paste the post's address. That works from day one and needs no setup.

This guide is for when you want automatic posting. You need:

- A LinkedIn account that is a **Super admin** (or Content admin) of the organization's company page.
- Time: LinkedIn's review can take days or weeks, and may ask for business verification.
- The server administrator, to turn on LinkedIn publishing after approval (step 5).

LinkedIn's screens change; the [Community Management API docs](https://learn.microsoft.com/linkedin/marketing/community-management/community-management-overview) have the current requirements.

![How a job post is made and published](/help/diagrams/social-flow.svg)

## 1. Create a LinkedIn app

1. Open the [LinkedIn Developer Portal → My apps](https://www.linkedin.com/developers/apps) and click **Create app**.
2. Enter a name, for example "Careers posting", choose the organization's **LinkedIn Page**, and upload a logo.
3. Create the app. A page admin then **verifies** the app for the page (the **Settings** tab shows a **Verify** link to send to them).

## 2. Request the Community Management API

1. On the app's **Products** tab, request **Community Management API**.
2. Fill in LinkedIn's form: describe the use as "publishing our own job openings on our company page".
3. Wait for approval. LinkedIn may ask you to verify the organization.

## 3. Allow the redirect address and copy the credentials

1. On the app's **Auth** tab, under **Authorized redirect URLs for your app**, add the **Redirect address** shown on Administration → Social for LinkedIn.
2. Copy the **Client ID** and the **Primary Client Secret**. Treat the secret like a password.
3. Under **OAuth 2.0 scopes**, check that `w_organization_social` and `r_organization_social` are listed (they appear after approval).

## 4. Find the organization ID

Open the company page as an admin. The address looks like `https://www.linkedin.com/company/12345678/admin/…`: the number is the **organization ID**.

## 5. Turn on LinkedIn publishing on the server

The server administrator sets `TALENT_RESERVOIR_LINKEDIN_API=true` and restarts {{product}} (see `deploy/README-social.md`). Until then Administration → Social shows LinkedIn as **Manual posting**, and the fields below are hidden.

## 6. Save and connect

1. Go to **Administration → Social**, LinkedIn.
2. Enter the **LinkedIn Client ID**, **Client secret** and **organization ID**, and optionally the page's address. **Save**, and confirm your password and authenticator code.
3. Click **Connect LinkedIn**, confirm again, and sign in to LinkedIn as a page admin. Allow the requested access.
4. Back in {{product}}, the status changes to **Publishing automatically**.

LinkedIn's access lasts about two months. {{product}} renews it automatically a week before it ends, as long as the renewal is still valid (about a year). After that, or if LinkedIn refuses it, Administrators get an email: click **Connect again**.

## If something goes wrong

| Message | What to do |
|---|---|
| *The redirect_uri does not match* on LinkedIn | The address in step 3 does not match exactly. Copy it again from {{product}}. |
| *The connection lacks a LinkedIn permission* | The app is not approved yet, or the person who signed in is not an admin of that page. |
| *The LinkedIn organization ID must be a number* | Use the number from the page's admin address (step 4). |
