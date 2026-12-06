# ADR 0022 — Generic IMAP mail source

- Status: Accepted
- Date: 2026-12-06

## Context

Phase 13 adds the generic IMAP source (doc 03 §1.3), so that mailboxes outside Microsoft 365 and Google Workspace can be read: Yahoo, Zoho, Fastmail, Proton Mail (through Proton Mail Bridge) and self-hosted servers. Unlike Graph and Gmail, the admin chooses the host and port, so an IMAP source could make the Worker connect anywhere its network reaches. The owner decided on 2026-12-06:

- private or internal hosts only when the server owner lists them;
- an admin may pin a server certificate's fingerprint (for Proton Mail Bridge or an internal CA);
- app passwords only, no XOAUTH2.

## Decision

1. **Client: MailKit** (already a dependency, MIT). It runs only in the Worker (ADR 0003). The API only validates and stores settings.
2. **Read-only by construction (rule 6).**
   - Folders are opened with `EXAMINE` (`FolderAccess.ReadOnly`).
   - Content is read only with `BODY.PEEK[section]` (`GetStreamAsync`), never `BODY[]`.
   - Nothing calls STORE, COPY, MOVE, EXPUNGE, APPEND, CREATE, DELETE, RENAME or SUBSCRIBE. The architecture test `Mail_sources_never_write_to_a_mailbox_or_parse_mime` forbids these calls, and `FolderAccess.ReadWrite`, in the mail-source code.
   - The GreenMail integration test checks that every message's flags (including `\Seen`) are the same after a sync.
3. **No MIME parsing (rule 1).**
   - The structure comes from the server's `ENVELOPE` and `BODYSTRUCTURE`.
   - The preview is the first 4 KB of the first text part. Its transfer encoding is undone with MimeKit's decoder filters, its charset is applied, and HTML tags are stripped from the text.
   - Attachments are streamed by part section, transfer-decoded, and capped at 25 MB. Files inside attached emails count, to depth 2, with at most 500 parts.
   - `GetMessage`, `GetBodyPart` and `MimeParser` are never used.
4. **Where the Worker may connect.**
   - Ports 993 (TLS) and 143 (STARTTLS) only.
   - The host is resolved once. Every address must be globally routable: loopback, RFC 1918, shared, link-local, metadata, multicast, documentation, ULA, IPv4-mapped/NAT64/6to4 forms of these, and reserved ranges are all refused.
   - The socket connects to the checked address, and TLS uses the host name, so DNS rebinding between the check and the connect is impossible.
   - Every server call (one sync page, one listing, one download, one test) has a 5-minute deadline, beyond MailKit's 2-minute per-read timeout. So a server that trickles bytes cannot hold the Worker, and with it the other sources. Downloads are range-fetched (`BODY.PEEK[section]<0.n>`, n just above the base64 size of the 25 MB cap) and refused past it, whatever the structure claimed. The Worker container has `mem_limit: 2g` and `pids_limit: 512`.
   - Every failure leaves as a `MailSourceException` with fixed text. Server responses and MailKit protocol messages can quote a sender or subject (rule 9), so they are not kept.
   - `TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS` (comma-separated, exact names or IPs) lifts the address rule for the listed hosts. A bare `host` still uses only 993/143; `host:port` (or `[ipv6]:port`) allows exactly that port. Proton Mail Bridge is `protonmail-bridge:1143`. A listed host cannot be used to probe its other ports.
   - "No such name" and "an internal name" give the same message, so the connection test cannot map internal DNS.
   - The API also refuses unlisted private IP literals, single-label names, `.local` and `.internal` names when the source is saved. The Worker check is the one that counts.
5. **TLS always; certificates validated or pinned.**
   - STARTTLS is required when chosen. A server without it fails rather than sending the password in the clear.
   - With no pin, the certificate must validate normally.
   - An admin may pin a SHA-256 fingerprint of the server certificate. Then only that certificate is accepted (constant-time comparison), whatever the chain. Pinning is step-up, audited (`mail_source.certificate_trusted`), and forces a new test.
   - A failed test stores the fingerprint it saw (`imap_seen_certificate`), so the UI can show it and offer *Trust this certificate…*. A changed certificate stops the source with "certificate changed" and the new fingerprint.
   - Revocation is not checked. Internal certificates have no reachable CRL/OCSP, and the Worker's egress is limited.
6. **App password only.**
   - The password is stored encrypted with Data Protection, like the other secrets, and decrypted only in the Worker. `auth_method = Password`.
   - XOAUTH2 and OAUTHBEARER are removed from the offered mechanisms.
   - Outlook.com (which now needs OAuth for IMAP) is listed in the UI with a note that it cannot connect. Microsoft 365 mailboxes use Graph.
   - Changing the host, port, security, user name or password needs step-up and a new connection test.
7. **Sync position and ids.**
   - `sync_state` holds `{ uidValidity, lastUid, readAt, rescanBefore }`. The provider message id is `tag:uidvalidity:uid`. The tag is 8 hex digits of SHA-256 over host, user name and folder (not the port or security, which reach the same mailbox). UIDVALIDITY is only unique per folder on one server, so an id is refused (permanently) once the source points elsewhere. Changing the host or user name resets the sync position and backlog cut-off, like a new address.
   - New messages are those with a UID above `lastUid`, in pages of 100.
   - When UIDVALIDITY changes (the folder was rebuilt or renumbered), the folder is read from UID 1 again. The syncer finds stored rows of the same source by Message-ID and sender, updates their provider id, and creates nothing twice.
   - Only a row read under *other* numbers (another tag or UIDVALIDITY) is rebound. A new delivery that reuses a stored Message-ID under the current numbers is stored as its own message, so a forged Message-ID cannot take over an existing row.
   - Mail without a Message-ID cannot be matched. During a rescan, such mail received (INTERNALDATE) before the last read is skipped: it was already stored, or erased (doc 06 §8). Mail like this that arrives in the moment between the last read and the renumbering is the only loss, and it is rare.
   - If the server refuses to describe a whole page, each message is fetched alone and the ones it refuses are skipped. A message with more than 500 parts is stored and its attachment stage fails visibly.
   - Reading an attachment checks the UIDVALIDITY in its id. A mismatch is a retryable error, picked up after the next sync rewrites the id.
8. **No IDLE.** Sources are polled at the normal interval (`TALENT_RESERVOIR_MAIL_POLL_SECONDS`). IDLE would hold one connection per source open in the Worker, for little gain at this mail volume. The spec calls it optional.

## Consequences

- Any IMAP provider with app passwords works. Proton Mail needs the Bridge container and one line in `.env`.
- The egress allow-list (doc 09) gains each IMAP source's host on 993/143.
- GreenMail (test-only image, Apache-2.0) cannot serve nested part sections (`BODY.PEEK[2.2]`), so the download of a file inside an attached email is checked only through its listed section, not fetched in the integration test. Real servers (Dovecot, Cyrus, Gmail, Yahoo) support nested sections, as RFC 3501 §6.4.5 requires.
- If a page of new messages fails to save and the syncer falls back to one message at a time, the renumbered rows of that page are updated there too, one by one.
