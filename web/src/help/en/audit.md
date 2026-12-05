# Audit log

A permanent record of who did what: sign-ins, changes to users, settings, jobs and candidates, CV views and downloads, exports and AI settings. Entries cannot be changed or deleted, by anyone.

The log never contains CV text. Candidates and other records are referred to by their ID.

## Action starts with {#filter}

Shows only entries whose action starts with what you type, then **Continue**. Actions are grouped by a prefix:

| Prefix | Examples |
|---|---|
| `auth.` | `auth.login.succeeded`, `auth.login.failed`, `auth.login.locked_out`, `auth.step_up.failed` |
| `user.` | `user.invite.created`, `user.role.changed`, `user.deactivated`, `user.password.changed` |
| `org.` | `org.settings.changed`, `org.branding_image.uploaded` |
| `ai.` | `ai.provider_created`, `ai.provider_key_changed`, `ai.routes_changed` |
| `job.` | `job.created`, `job.rubric_changed`, `job.access_changed` |
| `candidate.` | `candidate.cv_viewed`, `candidate.exported` (a CSV export: row counts only), `candidate.merged`, `candidate.note_added` |
| `mail_source.` | `mail_source.created`, `mail_source.credentials_changed`, `mail_source.consent_started`, `mail_source.consent_failed` |
| `application.` | `application.stage_changed`, `application.assigned`, `application.fit_overridden` |
| `backlog.` | `backlog.started`, `backlog.mapped` |
| `file.` | `file.infected`, `file.infected_acknowledged` |

Examples: `auth.login.failed` for failed sign-ins (a burst of them may mean someone is guessing passwords); `user.` for every change to accounts. Clear the box to see everything.

**Export CSV** downloads the entries that match the current filter (the newest 50,000 at most), for your records or an investigation. The export is itself recorded (`audit.exported`).

## What the columns and actions mean {#columns}

| Column | Meaning |
|---|---|
| **Time** | When it happened, in your time zone. |
| **Action** | What happened (see the prefixes above). |
| **User** | Who did it. Empty for actions by the system itself, for example an automatic step or a failed sign-in for an unknown address. |
| **Entity** | What it was done to: a type and an ID, for example a user, a job or a candidate. |
| **IP** | The address the request came from: an office address, or a VPN address. |
| **Details** | Extra facts about the action, for example the old and new role. Never passwords, codes or CV text. |

The list shows the newest first; **Load more** shows older entries.
