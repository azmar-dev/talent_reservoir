# System email

{{product}} sends a few emails of its own: **invitations** for new users, **password resets**, and **security notices** (for example "your password was changed"). This page sets how they are sent. Candidates never receive these emails.

Until this is set up, people you invite on Administration → Users get no email. Set it up first, then click **Send test email**.

Only administrators can open this page. Saving asks for your password and authenticator code again, because security notices go out this way. Every change is recorded in the audit log.

## Send with {#transport}

| Value | Meaning |
|---|---|
| **Microsoft 365 (Exchange Online)** | Sends from a mailbox in your Microsoft 365 organization through Microsoft Graph. Recommended if you use Microsoft 365: no password is stored, only an app secret that can send as **one** mailbox. Follow the [Microsoft 365 system email guide](guide:m365-system-email). |
| **SMTP server** | Sends through any mail server that accepts SMTP with a user name and password, for example your email provider's submission server. |
| **Server default** | Uses the server's own setting, if the person who installed {{product}} set one (for example a mail relay on your network). On a new installation there is none. |

## Directory (tenant) ID {#graphTenantId}

Your Microsoft 365 organization's ID, a GUID such as `00000000-0000-0000-0000-000000000000`. Microsoft Entra admin center → **App registrations** → your app → **Overview** → *Directory (tenant) ID*. Your tenant's domain (for example `example.onmicrosoft.com`) works too.

## Application (client) ID {#graphClientId}

The app registration's ID, a GUID. Same **Overview** page → *Application (client) ID*.

## Send as / From address {#fromAddress}

The address the emails come from, for example `no-reply@example.com`.

- **Microsoft 365**: the mailbox the app sends as. Use a **shared mailbox**: it needs no licence. The app must be allowed to send as this mailbox (step 4 of the [guide](guide:m365-system-email)).
- **SMTP**: the "From" address. Most providers accept only the account's own address, or addresses verified with them.

## Client secret / Password {#secret}

- **Microsoft 365**: the app registration's **client secret** (*Certificates & secrets* → *Client secrets* → the **Value**, not the Secret ID).
- **SMTP**: the account's password. If your provider offers **app passwords**, use one.

The secret is stored encrypted and is never shown again, not even to administrators. Leave the field empty to keep the saved one. When you change the transport, the server or the account, enter it again: a saved secret is only ever sent to the place it was entered for.

Client secrets expire (at most after 24 months). Put a reminder in your calendar, create a new one before then, and paste it here.

## SMTP server {#smtpHost}

The host name of the mail server, for example `smtp.example.com`. It must be a server on the internet. A server on your own network has to be allowed by the server owner first (`TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS`).

## Port {#smtpPort}

Usually **587** with STARTTLS, or **465** with TLS. Port 25 is often blocked by internet providers. Other ports need the server owner to allow the host with that port.

## Encryption {#smtpSecurity}

| Value | Meaning |
|---|---|
| **STARTTLS** | The usual choice, on port 587. The connection starts plain and switches to encryption before anything is sent; {{product}} refuses to continue without it. |
| **TLS** | Encrypted from the start, on port 465. |

## User name {#smtpUsername}

The account to sign in with, usually the full email address. Leave it empty only for a relay that accepts mail without signing in.

## Send test email {#test}

Sends a short test email to **your own** address with the settings saved above. It takes a few seconds; the result shows here.

| Message | What to check |
|---|---|
| *Microsoft refused the tenant ID, client ID or client secret* | Copy the IDs again, and the secret's **Value**. The secret may have expired. |
| *The app may not send as this mailbox* | Step 4 of the [guide](guide:m365-system-email). A new permission can take up to an hour to apply. |
| *The sending mailbox was not found* | The *Send as* address must be an existing mailbox in your organization. |
| *The server refused the user name or password* | Check both. Some providers need an app password, or SMTP sign-in turned on for the account. |
| *The SMTP server was not found on the internet* | Check the host name. A server on your own network must be allowed by the server owner. |

If the test passes but invitations do not arrive, check the recipient's spam folder.
