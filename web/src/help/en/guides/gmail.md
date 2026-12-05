# Connect a Gmail mailbox

This guide is for whoever administers the Google side: a **Google Workspace administrator** for a company mailbox, or the **owner** of a personal Gmail account. It takes about 20 minutes. At the end, {{product}} can read the mailbox, read-only, and nothing else.

{{product}} only ever asks Google for the `gmail.readonly` scope. It cannot send, delete, label or mark mail as read.

Choose one way:

| | Service account | Google account consent |
|---|---|---|
| For | Google Workspace mailboxes | Personal Gmail, or Workspace |
| Who sets it up | A Workspace super administrator | Anyone who can sign in to the mailbox |
| Expires | No | No, unless the access is removed in the Google account |

## Both ways: a Google Cloud project with the Gmail API

1. Open the [Google Cloud console](https://console.cloud.google.com) and create a project, for example "{{product}} mail reader".
2. **APIs & Services** → **Library** → search for **Gmail API** → **Enable**.

## Way A: service account (Google Workspace)

1. **IAM & Admin** → **Service accounts** → **Create service account**. Name it for example "cv-reader". Skip the optional role and user steps.
2. Open the new account → **Keys** → **Add key** → **Create new key** → **JSON**. A `.json` file downloads. Treat it like a password.
   - If key creation is blocked, your organization's policy (`iam.disableServiceAccountKeyCreation`) forbids it. Use way B, or ask the administrator for an exception for this project.
3. Copy the account's **Client ID** (a long number, on the account's *Details* page).
4. In the [Google Admin console](https://admin.google.com): **Security** → **Access and data control** → **API controls** → **Manage domain-wide delegation** → **Add new**.
   - **Client ID:** the number from step 3.
   - **OAuth scopes:** exactly `https://www.googleapis.com/auth/gmail.readonly`
5. In {{product}}: Admin → **Mail sources** → *Add*. Choose **Gmail (Google)**, enter the mailbox address, label `INBOX` (or your label), choose **Service account** and upload the JSON file. Save, then *Test connection*.

> Domain-wide delegation lets the service account read **any** mailbox in the domain with that scope. {{product}} only reads the address you enter, but keep the key safe: delete the downloaded file after uploading it, and delete old keys in Google Cloud when you replace one.

Changes in the Admin console can take a few minutes to apply. If the test says `unauthorized_client`, wait 10 minutes and test again, then check the client ID and scope.

## Way B: Google account consent (personal Gmail or Workspace)

1. **APIs & Services** → **OAuth consent screen**:
   - **User type:** *Internal* for Workspace (only your organization's accounts). *External* for personal Gmail.
   - App name: for example "{{product}} mail reader". Add your email as support and developer contact.
   - **Scopes:** add `https://www.googleapis.com/auth/gmail.readonly`.
   - External only: add the mailbox's address under **Test users**, then click **Publish app** so the status is *In production*. In *Testing* status, Google ends the access after 7 days. Google does not need to verify an app used by fewer than 100 accounts; it shows an "unverified app" warning instead, which is expected for your own app.
2. **APIs & Services** → **Credentials** → **Create credentials** → **OAuth client ID** → application type **Desktop app**. Copy the **Client ID** and **Client secret**.
3. In {{product}}: Admin → **Mail sources** → *Add*. Choose **Gmail (Google)**, enter the mailbox address, label `INBOX`, choose **Google account consent**, paste the client ID and secret, and save.
4. On the new source, click **Connect Google account**, sign in with the **mailbox's** account and allow access. The browser then lands on an `http://127.0.0.1/…` page that does not load: copy the whole address, paste it into {{product}} and click **Finish connecting**. The connection test runs by itself.

## After the test passes

Click **Enable**. Messages already in the label come in as historical mail for the **Backlog** page (unless you chose *Only new messages*); new mail is read about every minute.

## Troubleshooting

| Test message | What to do |
|---|---|
| `unauthorized_client` | Way A: domain-wide delegation is missing or not applied yet. Check the client ID and the exact scope, wait 10 minutes. |
| `invalid_grant` | The consent was removed or expired (way B in *Testing* status ends after 7 days), or way A's mailbox is not in the domain. Connect again. |
| The Google account that gave consent is not this source's mailbox | Connect again and pick the mailbox's account on Google's page. |
| More than read-only mail | The OAuth client was given more scopes. In the Google account → **Security** → **Third-party access**, remove the app, then connect again. |
| `403 accessNotConfigured` | The Gmail API is not enabled in the project. |
| The label was not found | Use `INBOX` or the label's name exactly as Gmail shows it. |
