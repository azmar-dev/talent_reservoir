# 0028: Bulk erase and blocked senders

Status: Accepted (2026-12-08)

## Context

After a real import, Admins need to remove many wrong "candidates" at once (companies' quotations, spam) from Unassigned and from the candidates list. Some senders are a security risk and should not get their emails in again.

The user decided:
- Deleting is the existing erase (doc 06 §8, rule 13): everything about the person goes, and their emails are never imported again.
- A sender is blocked **only when it poses a security risk**, never automatically.
- The block lives **in Talent Reservoir only**. The mailbox is not changed (rule 6).
- Blocked senders get their own Admin page, showing the email that caused each block, with unblock.

## Decision

1. **Bulk erase:** `POST /api/admin/candidates/erase-bulk`.
   - Admin role and a fresh step-up are required. At most 100 ids per call.
   - The Admin types the number of candidates to confirm, instead of each code.
   - Each candidate goes through `CandidateEraser.EraseAsync` on its own, exactly like a single erase, with the same audit entry.
   - **Exactly the selected ids** are erased. An id that was merged into another candidate is refused, as on its own page, and reported as not erased. It is never swapped for its survivor (review H1).
   - The loop runs to the end once started, even if the page goes away.
2. **Erase reason `SecurityRisk`**, available for single and bulk erase. With this reason, the dialog lists the outside senders of the candidates' emails (`POST /api/admin/candidates/erase-senders`), with **nothing ticked**. Only the addresses the Admin ticks are blocked (`blocked_senders`), before the emails are removed. Ticking only by choice protects forwarding colleagues and job-board relays (review M2).
   - Addresses at the domains of the org's own mailboxes are never offered.
   - The sender's emails still on their way through the pipeline are stopped: their attachments are set aside with `BlockedSender` and their queued work is dropped (review M3).
   - Each block is stored with its cause: subject and received time of the first such email, the names of **the erased person's own files** in it (not other people's from an agency email, review M1), and the erased candidate's code.
   - The audit log records the block id and the candidate code, never the address (rule 9).
3. **Mail sync** skips emails whose sender is blocked, matching the address in any case. It updates `last_skipped_at` on the block.
   - Skipped emails are not stored, so a later full re-read can see them again. That is why there is no skip count. The timestamp is written as a separate statement, so it never disturbs the page's save (review M4).
4. **Admin → Blocked senders** (`/admin/blocked-senders`) lists the blocks and lets an Admin **Unblock** one (audited).
   - After unblocking, new emails from the sender come in again.
   - Emails skipped during the block come in only on a full re-read ("Read folder again").
   - The erased emails stay out for good, through `erased_messages`.
5. **The address is stored readable**, not hashed, because the page must show it. It belongs to an organization or a person who sent risky mail, and it is visible only to Admins.

## Consequences

- A block is a **filter, not a security control**. The From address is chosen by the sender, who can write from another address. The threat pipeline (ClamAV, sandbox) still protects every file.

- The erasure journal does not carry blocks. After a restore from backup, the blocks are as they were in the backup.
- Re-reading a mailbox from the start does not bring a blocked sender's mail back while the block stands.
