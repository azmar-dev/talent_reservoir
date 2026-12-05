# ADR 0019 — Gmail mail source

- Status: Accepted
- Date: 2026-12-05

## Context

Phase 12 adds Gmail as a mail source (doc 03 §1.2). Doc 03 names two sign-in methods: a Workspace service account with domain-wide delegation, and an OAuth installed-app flow for personal Gmail. Several points needed deciding:

- where the OAuth consent's redirect goes, given that the server is reachable only on the LAN;
- where the code exchange happens, given that the API has no egress (ADR 0003);
- how to sync and address attachments.

## Decision

1. **Two sign-in methods, one scope.**
   - `ServiceAccount`: the admin uploads the JSON key. The API checks it and keeps only the email (plain, `client_id`), the key ID and the private key (encrypted). The Worker signs an RS256 JWT (RFC 7523) with `sub` = the mailbox and trades it for a token.
   - `OAuthConsent`: the admin saves a "Desktop app" OAuth client (ID plain, secret encrypted), then connects the Google account. The refresh token is stored encrypted.
   - Both ask only for `gmail.readonly`. A new column, `mail_sources.auth_method`, records the method.
2. **Loopback redirect, pasted back.** Google refuses web redirect URIs on private hostnames, and the server is LAN-only.
   - The consent uses Google's loopback redirect for desktop clients (`http://127.0.0.1`, `TALENT_RESERVOIR_GOOGLE_REDIRECT_URI`). The browser lands on a page that does not load, and the admin pastes that address into the app.
   - The API uses only the query of the pasted address; the host is not trusted.
3. **Consent state, as in social publishing (ADR 0017).**
   - `POST …/google/connect` needs step-up. It stores the SHA-256 of a single-use state, its expiry (15 minutes) and the admin who started it. The PKCE verifier is kept in `auth_pending_encrypted`.
   - The pending value has its own Data Protection purpose, so the API may read it; the API still never decrypts the credential (ADR 0009 §2).
   - `POST …/google/complete` checks the state (constant-time, same admin, unexpired, single use) and adds the code to the pending value. It counts as a credential change: `config_version` goes up, the source is disabled, and a connection test is queued.
4. **The Worker redeems the code** at the start of that test (ADR 0003).
   - It first claims the pending value atomically (same id, `config_version` and ciphertext), so only one test ever redeems the single-use code. The token POST is never retried.
   - It exchanges code plus verifier for a refresh token and runs the connection test with it. The token is stored (conditional on `config_version`) only if the test passes. A token for the wrong account or with broader scopes is dropped.
   - A test that runs while a consent is open, with no code yet, leaves it alone.
   - `/google/complete` also needs step-up, which binds it to the session that started the consent.
5. **The connection test fails when:**
   - the token carries scopes beyond `gmail.readonly` and sign-in identity (`openid`, `email`, `profile`), mirroring Graph's tenant-wide check (ADR 0009 M3), or a consent token does not report its scopes;
   - the profile's address is not the source's mailbox, for example because the admin consented with another account.
6. **Sync.**
   - **First run:** note `users.getProfile.historyId`, then list the label with `messages.list` (100 per page).
   - **After that:** `users.history.list` from the stored position, with `messageAdded` and `labelAdded` for the label. A `404` (expired position, about a week) lists the label again. Stored messages are skipped by `(source_id, provider_message_id)`, so nothing is duplicated.
   - The state JSON holds `labelId`, `phase` (`list` or `history`), `historyId` and `pageToken`.
   - The "folder" is a label: a system label id, or a user label found by name.
7. **Message structure** comes from `messages.get?format=full` with a `fields` mask that leaves out body data. Gmail has already parsed the MIME, so the Worker parses none (rule 1).
   - The headers come already decoded. The sender is split with `MailAddress`, and the snippet is HTML-decoded and cleaned with `MailText`.
   - `received_at` is `internalDate`.
8. **Attachments.**
   - Our attachment ID is Gmail's **part ID**, because Gmail's own attachment IDs change between reads. `OpenAttachmentAsync` reads the structure again and fetches the current attachment ID.
   - Files inside an attached email (`message/rfc822`) count, to depth 2, as with Graph. The `.eml` part itself is not a file.
   - Ordinary responses (lists, history, structure) are buffered up to 8 MB. Attachments are capped at 25 MB (Gmail's own limit).
   - An attachment response is streamed under its own cap, about 34 MB of base64. Its `data` field is decoded straight from the UTF-8 bytes, so one attachment costs about its base64 size plus its own size in memory.
9. **Read-only (rule 6):** only GET requests reach Gmail (apart from the token endpoint), and the scope is read-only anyway. Redirects are not followed.
10. **Endpoints are server configuration:** `TALENT_RESERVOIR_GMAIL_URL`, `_GOOGLE_TOKEN_URL`, `_GOOGLE_AUTH_URL`.
    - Both hosts check them at startup: https only (loopback allowed for tests), and the redirect must be a plain loopback address. Egress: `gmail.googleapis.com` and `oauth2.googleapis.com` (doc 09).

## Consequences

- A personal-Gmail OAuth app in Google's *Testing* status loses its refresh token after 7 days. The in-app guide says to publish it ("In production"), which needs no Google verification under 100 users.
- Domain-wide delegation lets the service account read every mailbox in the Workspace domain with the read-only scope. The app reads only the configured address. The guide warns about this and asks for key hygiene.
- Listing costs one `messages.get` per message, and attachment listing reads the structure again. That is well inside Gmail's per-user quota at this volume.
- Tests use an in-memory Gmail and token endpoint (`FakeGmail`) that checks the JWT signature, PKCE and scopes. The live check against a real mailbox is an owner action (doc 10, Phase 12).
