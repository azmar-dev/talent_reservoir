# ADR 0006 — Identity tables, server-side sessions and account links

- Status: Accepted
- Date: 2026-12-03

## Context

Phase 1 implemented accounts, 2FA, sessions and the admin user pages (doc 06). Several details in docs 02, 06 and 08 did not survive contact with the implementation or the Phase 1 security review.

## Decisions

1. **Identity tables are not tenant-filtered by the global query filter.** `users` carries `org_id`, but ASP.NET Identity looks users up by normalized email before any tenant is known (login, reset). The `UserDirectory` service filters every admin and account query by the current org explicitly, and integration tests check cross-org access is refused. `user_invites`, `user_sessions`, `audit_log` and `system_emails` keep the normal filter.
2. **Sessions are server-side rows, checked on every request.** The auth cookie carries a session id (`sid`); `SessionBinding` rejects the request if the row is revoked, idle for more than 8 h, older than 12 h, or the user is inactive or locked. The security stamp is still validated (every minute). Step-up time is stored on the session row (`user_sessions.step_up_at`, 10 min), not as a cookie claim, so revoking a session also revokes its step-up.
3. **No "remember this device".** Every sign-in needs the second factor (doc 06 §3 allowed up to 12 h; we chose none).
4. **Single-use tokens travel in the URL fragment**, never the path or query, so they do not reach access logs, the `Referer` header or proxies. The SPA reads and then removes them from the address bar. The routes are `/accept-invite#token=`, `/reset-password#uid&token`, `/confirm-email#uid&email&token` and `/lock-account#uid&token` (doc 08 listed `/invite/:token` and `/reset/:token`). Email confirmation and lock links act only on a button press, so link scanners that prefetch URLs cannot trigger them.
5. **Setup links instead of a password-only path to enrolment (review M3).** An account without an authenticator can never be opened with its password alone: login answers 403 `setup_link_required`. A new user's invite and an admin's "reset 2FA" both issue a single-use setup link (24 h, `user_invites.user_id` set for an existing user); accepting it sets a new password and leads straight to TOTP enrolment. Password reset is only offered to enrolled accounts.
6. **Locked accounts get the generic answer.** Login returns the same 401 "Invalid email or password" for a locked account as for a wrong password (no 423), so lockout does not reveal that an account exists.
7. **Granting Admin needs step-up.** Inviting someone as Admin or changing a role to or from Admin needs the acting admin's step-up, as do 2FA resets.
8. **The audit log is append-only in the database itself**, not just by grants: a trigger refuses UPDATE, DELETE and TRUNCATE even for the owner role, and the app role has INSERT/SELECT only.
9. **Endpoint authorization is tested from the endpoint table, not with NetArchTest.** Minimal APIs have no controller types to scan; `EndpointPolicyTests` enumerates every routed endpoint and fails if one has no policy and is not on the explicit anonymous allow-list.

## Consequences

- One extra indexed row lookup per authenticated request (8 users: negligible).
- Admins must send a new setup link when a user loses both their authenticator and recovery codes; there is no "temporary password".
- Deferred to Phase 11 (review L5): recovery codes are stored as unsalted SHA-256 of 80-bit random values; a keyed HMAC would harden them against a DB-only leak.
