# Connect a Facebook Page

With a connected Page, job posts are published from {{product}} directly. This guide takes about 20 minutes. You need:

- A Facebook account that manages the organization's Page with full control (Facebook access, "Everything" or the Page's admin role).
- That account (or a colleague's) registered as a developer at [Meta for Developers](https://developers.facebook.com/).
- The **Redirect address** shown on Administration → Social for Facebook (copy it now).

Meta changes its screens often. If a name below differs, the [Meta app development docs](https://developers.facebook.com/docs/development/create-an-app/) have the current steps.

![How a job post is made and published](/help/diagrams/social-flow.svg)

## 1. Create a Meta app

1. Open [Meta for Developers → My Apps](https://developers.facebook.com/apps/) and click **Create app**.
2. Give it a name, for example "Careers posting", and your contact email.
3. When asked for a **use case**, choose the one for managing a Page (named like **Manage everything on your Page**).
4. When asked for a business portfolio, choose your organization's if it has one; you can also skip it while the app stays in development mode.
5. Finish creating the app.

## 2. Add the permissions

In the app's dashboard, open the Page use case (**Use cases → Customize**) and make sure these permissions are added:

- `pages_manage_posts`: publish posts on the Page.
- `pages_read_engagement`: read the Page's own posts (needed with the one above).
- `pages_show_list`: list the Pages you manage, so you can pick one.

{{product}} asks for exactly these three and nothing else.

## 3. Allow the redirect address

1. In the app's dashboard, open the login settings: **Facebook Login** (or **Facebook Login for Business**) → **Settings**.
2. Paste the **Redirect address** from {{product}} into **Valid OAuth Redirect URIs** and save.
3. Leave **Use Strict Mode for redirect URIs** and **Enforce HTTPS** on.

The address can be an internal one (only your browser opens it); it must start with `https://`.

## 4. Copy the App ID and secret

1. Open **App settings → Basic**.
2. Copy the **App ID**.
3. Click **Show** next to **App secret**, confirm your Facebook password, and copy it. Treat it like a password.

## 5. Save them in {{product}}

1. Go to **Administration → Social**, Facebook.
2. Paste the **Meta App ID** and **Meta App secret**, and optionally the Page's address.
3. Click **Save** and confirm your password and authenticator code.

## 6. Connect

1. Click **Connect Facebook** and confirm your password and authenticator code.
2. Facebook opens. Sign in with the account that manages the Page.
3. Facebook asks which Pages the app may use: choose the organization's Page. Allow the requested access.
4. You come back to {{product}}. After a few seconds the status changes to **Publishing automatically** and shows the Page's name. If you chose several Pages, pick the one for job posts.

## Development mode and App Review

While the app is in **development mode**, only people with a role on the app (Administrators, Developers, Testers under **App roles**) can connect it. That is fine here: only your own Page admins use it, and the posts themselves are public on the Page as usual.

Meta may still ask for **Business verification** or **App Review** for some permissions, or to switch the app to live mode. If Connect fails with a permission message, open **App Review → Requests** in the app's dashboard. Meta's [App Review docs](https://developers.facebook.com/docs/app-review) list what each permission needs. The deployment notes (`deploy/README-social.md`) describe this too.

## If something goes wrong

| Message | What to do |
|---|---|
| *URL blocked* or *redirect_uri* error on Facebook | The redirect address in step 3 does not match exactly. Copy it again from {{product}}. |
| *The account that signed in manages no Facebook Page* | Sign in with an account that manages the Page, and choose the Page when Facebook asks. |
| *Facebook gave no Page access* | During sign-in, allow the app to manage the Page's posts. Connect again. |
| Status changes to **Manual posting** later | The connection stopped working (password change, removed access). Administrators get an email. Click **Connect again**. |
