# ADR 0021 — Passkeys (WebAuthn)

- Status: Accepted
- Date: 2026-12-06

## Context

Phase 12 adds "passkeys (WebAuthn) as an additional sign-in method" (doc 10; doc 06 §1 names .NET 10 Identity passkey support). The owner decided on 2026-12-05 that passkeys are both passwordless and usable as the 2FA step, with TOTP kept as the fallback. The app is reached at one https hostname on the LAN or VPN (doc 09), behind Caddy.

## Decision

1. **Storage: Identity's passkey store, table `user_passkeys`.**
   - The credential ID is the key, the user ID a foreign key, and the data is a JSON column (public key, sign count, flags, name, created). There is no `org_id`: like the other `user_*` Identity tables, it belongs to a user, and users carry the org.
   - The entity is mapped by hand in `AppDbContext.OnModelCreating`, the way Identity schema v3 maps it. The base model did not add it in this setup.
2. **The framework does the cryptography.** We call Identity's `IPasskeyHandler<AppUser>` (the default `PasskeyHandler`), which parses and verifies attestation and assertion: challenge, origin, RP ID hash, flags, signature, sign count and algorithm. We do not parse WebAuthn ourselves.
3. **Ceremony state lives in our own cookie.**
   - The state the handler returns between "options" and "answer" goes into a Data-Protected, time-limited cookie (`…talent-reservoir-passkey`): HttpOnly, SameSite=Strict, path `/` (required by the `__Host-` prefix), 5 minutes.
   - It records its kind (register, sign-in or second step) and, where relevant, the user. Each carries a nonce the server records when it is used (in memory, for the cookie's lifetime: there is one API instance), so a challenge answers once even if the cookie and answer are replayed. Synced passkeys report a sign count of 0, so the count alone cannot catch replays.
   - It is separate from the 2FA cookie, so the two flows do not overwrite each other.
4. **Options.**
   - The RP ID is the host of `TALENT_RESERVOIR_PUBLIC_URL`. The origin must equal that URL's origin (scheme, host and port), whatever the request's `Host` header says behind the proxy.
   - User verification is required (PIN or biometric), so a passkey alone is two factors.
   - Credentials are discoverable (resident key required), for passwordless sign-in. Attestation is `none`: we trust the user's choice of authenticator, not a vendor list.
   - An IP address cannot be an RP ID. When `PUBLIC_URL` is an IP (the local demo at `127.0.0.1`), passkeys are reported as unavailable and their endpoints answer 409. The local dev stack's `PUBLIC_URL` is therefore `http://localhost:8480` (a secure context for browsers); `127.0.0.1` still works for everything but passkeys.
5. **Registration** (Account → Security):
   - `POST /api/account/passkeys/options` and `POST /api/account/passkeys` need **step-up**. The new passkey must belong to the signed-in user.
   - Up to 10 per user. The user names each one (at most 60 characters).
   - It is audited, and a notice email goes to the account ("a passkey was added; if this wasn't you, lock your account").
   - Other sessions stay signed in: adding a method weakens nothing.
6. **Passwordless sign-in:** `POST /api/auth/passkey/options`, then `POST /api/auth/passkey`. These are rate-limited like the password sign-in.
   - The asserted user must be active, not locked out, and enrolled. An account that has not finished setup cannot sign in this way.
   - The stored sign count is updated. The sign-in is audited `auth.login.succeeded` with `method: passkey`, and goes through `AppSignInManager`, so it gets a server-side session.
   - Every failure gives the same 401 and is audited without the credential.
7. **As the second step:** after the password, `POST /api/auth/login/2fa/passkey/options` and `…/login/2fa/passkey` finish sign-in.
   - The asserted user must be the user waiting in the 2FA cookie. A failure counts toward lockout, as a wrong TOTP code does.
   - TOTP and recovery codes stay available.
8. **Removal:** `DELETE /api/account/passkeys/{id}` needs step-up, is audited, and sends a notice email. A rename (`PUT`) needs no step-up but is audited (`user.passkey.renamed`, without the name). Names refuse control, format (bidi, zero-width) and other invisible characters, because they appear in emails. Each change and its audit entry and notice commit in one transaction.
   - Each notice's lock link stays valid for its 7 days: up to 10 links per purpose are kept, so a later change does not cancel an earlier email's link.
9. **Step-up itself stays password + TOTP** (doc 06). Using a passkey for step-up is a possible later change.
10. **Recovery removes every passkey.** A passkey is a complete sign-in on its own, so an intruder's passkey must not survive the steps taken to win the account back:
    - the admin 2FA reset (doc 06 §2);
    - "this wasn't me" (the lock link in any notice);
    - a forgotten-password reset;
    - setting up a new authenticator app.
    
    A routine password change keeps them. The user still has the old password, and the old TOTP covers the other recovery paths.
11. A failed passkey second step is audited like a wrong code: `auth.2fa.failed`, or `auth.login.locked_out` when it trips the lockout. A missing or expired challenge is not counted toward lockout.

## Consequences

- No new dependency: WebAuthn comes with ASP.NET Core 10 Identity.
- Tests use a software authenticator (ES256, `none` attestation, a minimal CBOR encoder), plus a Playwright virtual authenticator in e2e.
- A lost device is handled as before: TOTP or recovery codes, then remove the passkey on the security page, or an admin resets 2FA.
