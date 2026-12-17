# 0029: System email settings in the app

Status: Accepted (2026-12-17)

## Context

System email (invitations, password resets, security notices; doc 06 §1) was configured in `deploy/.env`, with the Graph client secret or SMTP password in a file under `deploy/secrets/` mounted into the Worker. Setting it up meant editing files over SSH, restarting the Worker and reading `docker logs` to find out whether it worked. Every other third-party credential (mail sources, AI providers, social tokens) is already entered in the app and stored encrypted (rule 7).

The user decided:
- System email is set on an admin page, not in `.env` or secret files. The file-based Graph secret and SMTP password (added on 2026-12-16) are removed.
- Writing `.env` or `deploy/secrets/` from the web app was considered and rejected: the app would need write access to every secret, `.env` lines become environment variables in every container (a single injected line such as `DOTNET_STARTUP_HOOKS` runs code), changes need a container restart, and files are per server, not per organization.

## Decision

1. **Admin → System email** (`/admin/email`; `GET`/`PUT /api/admin/email`, `POST /api/admin/email/test`), Admin role. Transport: **Microsoft 365** (Graph `sendMail`, client credentials), **SMTP**, or **Server default**.
2. **Storage:** table `email_settings`, one row per org (`org_id` unique, tenant filter, rule 14). The secret is encrypted with Data Protection (purpose `TalentReservoir.SystemEmail.Secret.v1` + org id + row id), so ciphertext moved to another org or row does not decrypt. The API only encrypts; only the Worker decrypts (ADR 0003). The secret is never returned: the view says only whether one is saved and when.
3. **Saving needs step-up**, because security notices go out this way, and is audited (`email_settings.changed`, non-secret fields before and after, whether the secret changed; never the secret).
4. **A saved secret only goes back to the account it was entered for.** Changing the transport, the Graph tenant or app, or the SMTP host, port, security or user name requires the secret again, so a saved password cannot be redirected to another server.
5. **SMTP hosts** typed by an admin are checked like IMAP hosts (ADR 0022): a public address on port 587, 465 or 25, resolved once by the Worker, which connects to the checked address. A private or internal host must be listed by the server owner (`TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS`, `host` or `host:port`). SMTP without TLS is Development only. STARTTLS is required, not opportunistic.
6. **Worker:** `OrgEmailSenders` builds each org's sender from its row, under its tenant, cached until the row changes (a Graph token is reused). The outbox dispatcher sends each message through its org's sender; a message for an org with no transport waits (no attempt used) until one is set or it expires after 24 h.
7. **Send test email:** the API marks a test as pending; the Worker (named system job `EmailTestDue`, org ids only, then the org's tenant) sends a short email to the **requesting admin's own address** through the org's current sender, and stores the result for the page to show. A lease stops two workers from both sending. Error texts hold no addresses and say what to check (for example a 403 from Graph points to the Exchange scope).
8. **Server default** (`TALENT_RESERVOIR_EMAIL_TRANSPORT` = `none` | `smtp`) remains for orgs without their own settings: SMTP **without credentials** only (Mailpit in development, or a relay that trusts the host). `graph` and the `GRAPH_MAIL_*`, `SMTP_USER` and `SMTP_PASSWORD` variables are no longer read; a leftover `graph` is ignored (no server default) and the Worker logs a warning pointing to the page; it does not stop the Worker, since that would stop all email over one stale line. A test that no Worker picks up within two minutes is shown as stalled on the page (`testStalled`), with a hint to check the worker service, and may be sent again.

9. **Security review (2026-12-17):**
   - `TALENT_RESERVOIR_EMAIL_SENDING=off` stops all system email from a server, overriding every org's settings; `restore-test.sh` sets it, so a restored database never sends (M1).
   - A dead or slow server cannot hold the queue: at most 3 addresses with 15 s each, 60 s per send, a pass hands back what is left after 2 minutes (well inside the 5-minute lease, so no second worker sends the same message), and after a server-level failure (unreachable, TLS, sign-in, timeout, Graph 401/403/404/429/5xx) that org's other messages wait 2 minutes without using up attempts. Tests run after the outbox pass (M2).
   - From addresses use the project's email rule; user names and secrets reject control characters; one test email per 30 seconds (429); SMTP never offers the password as XOAUTH2, OAUTHBEARER or NTLM; certificate revocation is not checked (as IMAP: revocation hosts are outside the egress allow-list); STARTTLS missing and unreadable addresses get a hint; a concurrent first save returns 409; changing the Graph sending mailbox needs the secret again.

## Consequences

- No email credential is in `.env` or `deploy/secrets/`; a server's `graph_mail_client_secret` or `smtp_password` file, if any, is unused and can be deleted.
- Each organization can send from its own address.
- If the saved settings are wrong, invitations and resets stop until an admin fixes them. Admins can still sign in, and `create-admin` on the server always works.
- The Microsoft 365 setup (shared mailbox, app registration, Exchange scope for `Application Mail.Send`) is in the in-app guide `m365-system-email`.
