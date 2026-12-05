# Storage

Every CV that arrives is kept as two files: the **original attachment**, which nobody opens in the app, and the **safe PDF**, which {{product}} makes from it in the sandbox and shows to people. This page shows how much space they take and sets what happens to them as they get older.

**Candidate data is never removed by these settings.** The CV text, the profile, applications, notes and the search entry stay forever. Only file bytes are compressed or removed. The only way to delete a candidate is **Erase candidate** on the candidate's page.

## Usage {#tiers}

| Row | Meaning |
|---|---|
| **Originals** | Attachments as they arrived, after the virus scan. Kept apart and never shown to users. |
| **Safe PDFs** | The PDFs people open, made in the sandbox from the originals. |
| **Compressed archive** | Older files, compressed with zstd (level 19). They still open normally: {{product}} decompresses them on the fly when someone opens the CV, usually in well under a second. |
| **Removed by policy** | Files whose bytes were removed (see *Policy*). Their rows stay, so you can see what was there. |

**Original size** is the size of the files as they arrived; **Space used** is what they take now.

## Space saved {#savings}

How much less space the files use thanks to the compressed archive, compared with keeping every file as it arrived. Files removed by policy are not counted on either side. The server's disk compresses again underneath (ZFS), so the real saving on disk can be larger.

## Nightly run {#lastRun}

Every night from 02:00 in the organization's time zone (Administration → Organization), {{product}} compresses and removes files according to the policy below. A large first run can continue over several passes, every 5 minutes, until it is done.

- **archived**: files moved to the compressed archive. Each one is read back and checked against its fingerprint (SHA-256) before the uncompressed copy is removed.
- **removed**: files removed by the policy, plus files with a virus, which are always removed 90 days after they were caught (their details stay in the virus alerts).
- **missing**: files whose bytes were not found in storage. This should not happen; it can follow a storage restore from an older backup. The candidate's data is unaffected. Tell the server administrator (runbook: "missing files").
- **failed**: files that could not be processed this time (for example storage was briefly unavailable). They are tried again on the next run.

## Policy {#mode}

| Value | Meaning |
|---|---|
| **Keep everything, compress old files** | The default. No file is ever removed; older files move to the compressed archive. |
| **Remove old files after a time** | Older files are compressed as above, and after a further time their bytes are removed. The database keeps everything else. Choosing it, or making it remove more, needs your password and authenticator code. |

Every change is recorded in the audit log.

## Compress files older than (months) {#archiveAfterMonths}

Originals older than this move to the compressed archive (12 months by default). Safe PDFs are already compact and are what people open, so they are compressed at twice this age (24 months by default).

## Remove files older than (months) {#purgeAfterMonths}

Only with **Remove old files after a time**. Files older than this lose their bytes (36 months by default). It must be at least the compression age. A CV whose safe PDF was removed shows "File removed by policy — data retained."

Removed files can only come back from a backup, and backups age out (see the runbook). If the same CV arrives again by email, its file is stored again.

## Safe PDFs {#keepSanitized}

On (recommended): only the original attachments are removed; the safe PDFs stay (compressed), so every CV can still be opened. Off: the safe PDFs are removed too, and old CVs can no longer be opened (their text and profile stay searchable).
