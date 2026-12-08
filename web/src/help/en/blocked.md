# Blocked senders

Email addresses whose emails {{product}} skips. A sender is added here **only** when an Administrator erases candidates with the reason **Security risk** (on a candidate's page, or with **Erase selected…** on Unassigned or Candidates). No other action blocks anyone.

Blocking happens in {{product}} only. The mailbox is never changed: the emails stay in it, unread state and folders are untouched. {{product}} just does not take in new emails from a blocked address when it reads the mailbox.

Your organization's own mailboxes are never blocked, so a colleague who forwarded CVs from one of them is not affected.

## The list {#list}

| Column | Meaning |
|---|---|
| **Sender** | The blocked address. Upper or lower case does not matter. |
| **Email that caused it** | Subject, date and attachment names of the first email from this sender that belonged to the erased candidate, and that candidate's code. The email itself and the candidate were erased. |
| **Blocked** | When, and by whom. |
| **Last skipped** | When {{product}} last skipped an email from this sender while reading the mailbox. |

**Unblock** removes the address from the list. New emails from it are taken in again. Emails that arrived while it was blocked come in only if the mailbox is read again from the start (Mail sources → **Read folder again**), and the erased emails themselves are never imported again. Blocking and unblocking are recorded in the audit log, without the address.
