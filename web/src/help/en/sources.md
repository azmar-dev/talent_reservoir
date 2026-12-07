# Mail sources

A mail source is a mailbox that {{product}} reads CVs from. Every few seconds the Worker asks the mailbox for new messages, stores each one, and sends its attachments through the safety checks (virus scan, file check), text extraction and AI reading.

Access is **read-only**. {{product}} never deletes, moves, flags or marks messages as read, and never sends mail from these mailboxes.

![A mail source: (1) Test connection, then (2) Enable](/help/screens/sources-list.png)

Setting up a Microsoft 365 mailbox takes a Microsoft 365 administrator about 30 minutes. Follow the [Microsoft 365 mailbox guide](guide:m365-graph) step by step. For Gmail or Google Workspace, follow the [Gmail mailbox guide](guide:gmail). For any other provider (Yahoo, Zoho, Fastmail, Proton Mail, your own mail server), follow the [IMAP mailbox guide](guide:imap).

![How the mailbox connection works](/help/diagrams/m365-flow.svg)

## Mailbox type {#kind}

Where the mailbox lives. It cannot be changed after the source is created; add a new source instead.

- **Microsoft 365**: an Exchange Online mailbox (work or school account). See the [Microsoft 365 mailbox guide](guide:m365-graph).
- **Gmail (Google)**: a Google Workspace mailbox or a personal Gmail account. See the [Gmail mailbox guide](guide:gmail).
- **IMAP (other providers)**: any mailbox that offers IMAP with an app password: Yahoo, Zoho, Fastmail, Proton Mail (through Proton Mail Bridge), or your own mail server. See the [IMAP mailbox guide](guide:imap).

## Name {#name}

A label for this source, shown only inside {{product}} (on this page, on messages and in the audit log). Choose something people recognise, for example "Careers mailbox" or "Jobs inbox – HR".

- It must be unique among your mail sources.
- Changing it later changes nothing else.

## Mailbox address {#address}

The email address of the mailbox that receives CVs, for example `careers@example.com`.

- It must be a real Exchange Online mailbox (a user mailbox or a shared mailbox), not a distribution list or Microsoft 365 group.
- The app registration must be allowed to read **this** mailbox. Step 4 of the [Microsoft 365 mailbox guide](guide:m365-graph) gives that permission, for the CV mailboxes only.
- Changing the address disables the source until a new connection test passes.

## Folder {#folder}

The folder to read, usually `Inbox`. For Gmail this is a **label**: `INBOX`, or the name of one of your labels exactly as Gmail shows it, for example `Applications`.

- You can name a folder at the top level of the mailbox or directly under Inbox, for example `Applications`.
- Only that folder is read, not its subfolders.
- Use the folder's display name exactly as Outlook shows it. If the test says the folder was not found, check the spelling and where the folder sits.

## Messages to read {#mode}

Which messages this source brings in.

| Value | What it does |
|---|---|
| **All (live and older messages)** | The default. New mail is processed as it arrives. Messages that were already in the folder when you first enable the source are brought in too, as historical mail for the **Backlog** page. |
| **Only new messages** | Only mail that arrives after the source is enabled. The history in the folder is ignored. |
| **Only older messages (backlog)** | Only the messages already in the folder. Use it for an old mailbox that no longer receives applications. |

Historical mail costs nothing until an admin starts the import on the **Backlog** page, after seeing the estimated AI cost. New mail never waits for it.

> Changing this setting reads the folder again. Messages that are already stored are skipped, so nothing is duplicated.

## App registration {#credentials}

{{product}} signs in to Microsoft 365 as an *app*, not as a person. An administrator creates that app once in Microsoft Entra ID (an "app registration") and gives it read access to the CV mailboxes only.

You need three things from that setup, all described in the [Microsoft 365 mailbox guide](guide:m365-graph):

1. the **Directory (tenant) ID**,
2. the **Application (client) ID**,
3. a **certificate** (recommended) or a **client secret**.

> Never grant `Mail.Read` under *API permissions* in Microsoft Entra ID. That permission covers every mailbox in your organization. The guide shows how to grant it for the CV mailboxes only, with Exchange Online.

## Directory (tenant) ID {#tenantId}

Identifies your organization in Microsoft Entra ID. It looks like `0f1e2d3c-4b5a-6978-8899-aabbccddeeff`. You may also enter your tenant's domain, for example `example.onmicrosoft.com`.

Where to find it: Microsoft Entra admin center → **App registrations** → your app → **Overview** → *Directory (tenant) ID*.

## Application (client) ID {#clientId}

Identifies the app registration that reads the mailboxes. It looks like a tenant ID (a GUID), but it is a different value.

Where to find it: Microsoft Entra admin center → **App registrations** → your app → **Overview** → *Application (client) ID*.

> Do not confuse it with the *Object ID* shown on the same page. {{product}} needs the **Application (client) ID**.

## Credential type {#credentialType}

How {{product}} proves it is the app.

- **Certificate (recommended).** You keep the private key; Microsoft only ever sees the public part. It can be valid for longer than a secret. The page shows its expiry date so you can renew it in time.
- **Client secret.** A password generated by Microsoft Entra ID. Simpler to create, but it expires after at most 24 months and must then be replaced here.

Both are stored encrypted and are never shown again after you save.

## Certificate (.pfx) {#certificate}

A `.pfx` file that holds the certificate **and** its private key. Step 3 of the [Microsoft 365 mailbox guide](guide:m365-graph) shows how to create one with OpenSSL.

- Upload the matching **public** certificate (`.crt` or `.cer`) to the app registration: *Certificates & secrets → Certificates → Upload certificate*.
- Upload the `.pfx` here. After saving, keep the `.pfx` in your password manager or vault and delete it from your computer.
- When editing, leave it empty to keep the stored certificate.

## Certificate password {#certificatePassword}

The password you chose when you created the `.pfx` file. {{product}} needs it once, to read the file. Leave it empty if the file has no password.

## Secret value {#clientSecret}

The client secret from *Certificates & secrets → Client secrets → New client secret*.

- Copy the **Value** column, not the *Secret ID*. Microsoft shows the value only once, right after you create it.
- Note its expiry date in your calendar: when it expires, mail stops arriving until you enter a new one here.
- When editing, leave it empty to keep the stored secret.

## Google sign-in {#googleCredentials}

How {{product}} signs in to a Gmail mailbox. Either way it asks Google for **read-only** mail access (`gmail.readonly`) and nothing else: it cannot send, delete or change mail. The [Gmail mailbox guide](guide:gmail) explains both.

## Sign-in method {#gmailMethod}

- **Service account (Google Workspace).** Best for company mailboxes. A Workspace administrator creates a service account and allows it, through *domain-wide delegation*, to read mail with the read-only scope. No one has to sign in, and nothing expires.
- **Google account consent.** Works for personal Gmail and for Workspace. Someone who can sign in to the mailbox allows read-only access once; {{product}} keeps the resulting key (a refresh token) encrypted. If that person later removes the access in their Google account, mail stops until you connect again.

## Service account key (JSON) {#serviceAccountKey}

The JSON key file of the service account, downloaded from Google Cloud console → **IAM & Admin** → **Service accounts** → the account → **Keys** → *Add key* → *JSON*.

- {{product}} keeps only the account's email, the key ID and the private key, encrypted. After saving, delete the file from your computer.
- When editing, leave it empty to keep the stored key.
- To replace a key, create a new one in Google Cloud, upload it here, run the test, then delete the old key in Google Cloud.

## OAuth client ID {#oauthClientId}

The ID of an OAuth client of type **Desktop app**, created in Google Cloud console → **APIs & Services** → **Credentials**. It ends with `.apps.googleusercontent.com`.

## OAuth client secret {#oauthClientSecret}

The secret of the same OAuth client. It is stored encrypted and never shown again. When editing, leave it empty to keep it; a new client ID needs its secret and a new connection.

## Connect Google account {#googleConnect}

Gives {{product}} read-only access to the mailbox, once.

1. Click **Connect Google account** (you confirm with your password and authenticator code). Google's page opens in a new tab.
2. Sign in with the **mailbox's** Google account and allow access. If Google warns that the app is not verified, choose *Advanced* → *Go to …*: the app is your own (see the guide).
3. The browser then shows an address starting with `http://127.0.0.1` that does not load. That is expected. Copy the **whole** address from the address bar.
4. Paste it into **Address after allowing access** and click **Finish connecting**. The connection test runs by itself.

The link is valid for 15 minutes and works once. The test fails if a different Google account was used, or if more than read-only access was allowed.

## Address after allowing access {#googleReturnUrl}

The address the browser shows after you allowed access on Google's page, for example `http://127.0.0.1/?state=…&code=…&scope=…`. Paste all of it. It holds a one-time code that only works together with the connection you started here, and only for 15 minutes.

## IMAP server {#imapServer}

How {{product}} reaches an IMAP mailbox. The connection is always encrypted (TLS or STARTTLS). {{product}} opens the folder read-only: it never marks messages as read, flags, moves or deletes them. Changing any of these settings asks you to confirm it's you, and the source must pass a new connection test.

## Provider {#imapPreset}

Fills in the server, port and security for a common provider. You can still change them. **Outlook.com** no longer accepts app passwords for IMAP, so it cannot connect this way. **Proton Mail** works only through Proton Mail Bridge, which the server owner runs beside {{product}} (see the [IMAP mailbox guide](guide:imap)).

## Server {#imapHost}

The IMAP server's host name, for example `imap.mail.yahoo.com`. For safety, {{product}} only connects to public internet addresses. A server on your own network (an office mail server, or Proton Mail Bridge) works only after the server owner lists it in `TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS`, with its port if that is not 993 or 143.

## Port {#imapPort}

Usually **993** (TLS). Some servers use **143** with STARTTLS. Other ports work only for a host the server owner has listed with that port (Proton Mail Bridge: `protonmail-bridge:1143`).

## Security {#imapSecurity}

- **TLS (993):** encrypted from the first byte. Use this when the provider offers it.
- **STARTTLS (143):** the connection starts plain and is upgraded before anything is sent. If the server does not offer the upgrade, the test fails rather than sending the password unencrypted.

## User name {#imapUsername}

The name to sign in with. Leave it empty when it is the mailbox address, as it is for most providers.

## App password {#imapPassword}

A password made only for {{product}}, created in the mailbox's account security settings (Yahoo, Zoho, Fastmail and Gmail call it an *app password*; Proton Mail Bridge shows its own *mailbox password*). It is stored encrypted, is only read by the Worker, and is never shown again. When you edit the source, leave it empty to keep the stored one.

## Trusted certificate {#certificatePin}

Normal providers have certificates your server already trusts: leave this empty.

A server with its own certificate (Proton Mail Bridge always has one, as do some office mail servers) fails the test with *"The server's certificate is not trusted"* and shows the certificate's **SHA-256 fingerprint**. Check that fingerprint with whoever runs that server, then choose **Trust this certificate…**. From then on, {{product}} accepts that one certificate for this source and no other. If the server's certificate later changes, the source stops and shows the new fingerprint, so nobody can quietly put another server in its place. Trusting a certificate asks you to confirm it's you and is recorded in the audit log.

## Change the app registration or credential {#changeCredentials}

Tick this to replace the tenant ID, client ID, certificate or secret, for example when a certificate is about to expire. Leave it unticked to keep what is stored.

Any change asks for your password and authenticator code again, and disables the source until a new connection test passes.

## Status {#status}

| Badge | Meaning |
|---|---|
| **Enabled** | The Worker reads this mailbox every minute. |
| **Disabled** | Nothing is read. A new source starts disabled until its connection test passes. |
| **Waiting for first sync** | Enabled, but the first read has not finished yet. A large folder can take a while. |
| **Failing** | The last reads failed. The error is shown on the card; see [Troubleshooting](guide:m365-graph). New mail is read once the problem is fixed, nothing is lost. |

*Connected on* is the moment the source was first enabled: mail received before it counts as historical (backlog) mail.

## Connection test {#test}

**Test connection** asks the Worker to sign in to Microsoft with the stored credential and open the folder. The result appears within a few seconds, for example "Connected. The folder holds 1234 message(s)."

- A new or changed source can only be enabled after a test passes.
- The test also fails if the app still has tenant-wide mail permission in Microsoft Entra ID, because that would let it read every mailbox.
- A new permission can take **30 minutes to 2 hours** to apply in Exchange Online. Until then the test may say "Access to the mailbox was denied".

## Test, enable and other actions {#actions}

- **Test connection:** see above.
- **Enable / Disable:** start or stop reading the mailbox. Disabling keeps everything already stored.
- **Edit:** change the name, address, folder, *Messages to read* or the credential.
- **Sync now** (enabled sources only): checks for new mail at once instead of waiting for the next check (about every minute). It continues from where the last check stopped, so nothing already read is read again. A source that is waiting after errors is tried at once too.
- **Read folder again:** reads the whole folder from the start. Messages already stored are skipped, so it is safe; use it if you think a message was missed.
- **Recent messages:** the latest messages read from this mailbox, with the job each was matched to (from the Job ID in the subject) and how many files it had.
