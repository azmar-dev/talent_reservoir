# Users

The people who can sign in to {{product}}. There is no self-registration: an Admin invites each person by email. Every user must set up two-factor sign-in (an authenticator app) before they can use anything.

To sort the list, click a column heading; click it again to reverse the order. Roles sort from Admin down; people who never signed in come last by last sign-in.

## Roles and what each can do {#roles}

| Can … | Admin | Recruiter | Hiring manager |
|---|---|---|---|
| Manage users, organization settings, mail sources, AI | ✅ | – | – |
| Create, edit and close jobs; edit rubrics | ✅ | ✅ | – |
| Search the whole reservoir of candidates | ✅ | ✅ | Only candidates who applied to their jobs |
| See CVs, profiles and scores | ✅ | ✅ | Their jobs only |
| Change a candidate's stage, add notes | ✅ | ✅ | Notes, and *suggest* a stage |
| Assign CVs in the Unassigned inbox | ✅ | ✅ | – |
| Run the backlog import (Backlog page) | ✅ | – | – |
| Download an original attachment (audited) | ✅ | – | – |
| Merge or erase candidates | ✅ | Merge only | – |

A hiring manager sees a job only when they are added to it on the job's page.

## Email {#email}

The person's work email address. It is also their **user name** for signing in, and where the invitation is sent. It must be unique.

## Display name {#displayName}

How the person is shown to others: in the header, on notes, stage changes and the audit log. They can change it later under **Profile & security**.

## Role {#role}

What the person may do: **Admin**, **Recruiter** or **Hiring manager** (see [Roles and what each can do](#roles)).

Inviting an Admin, or changing someone's role to or from Admin, asks for your password and authenticator code again.

## Invite a user {#invite}

**Send invitation** emails the person a link that is valid for **24 hours** and can be used once. With it they:

1. choose a password (at least 12 characters; common passwords are refused),
2. set up an authenticator app (Microsoft Authenticator, Google Authenticator, 1Password …) by scanning a QR code,
3. save their 10 recovery codes.

If the email does not arrive, check the spam folder, or revoke the invitation below and send a new one.

## Pending invitations {#pending}

Invitations that have not been used yet, with the role and expiry time. **Revoke** cancels a link at once (for example if it was sent to the wrong address). An expired invitation simply stops working; invite the person again.

## Status, two-factor sign-in and account actions {#manage}

| Shown | Meaning |
|---|---|
| **Active / Deactivated** | A deactivated user cannot sign in. Their notes and history stay. |
| **Locked** | Five failed sign-in attempts in a row: the account is locked for 15 minutes. **Unlock** ends it now. |
| **2FA: Set up / Pending** | Whether the person has finished setting up their authenticator app. |
| **Last sign-in** | When they last signed in successfully. |

Actions:

- **Deactivate:** signs the person out at once and blocks sign-in. Use it when someone leaves; their work stays attributed to them. **Activate** reverses it.
- **Reset 2FA:** for someone who lost their phone **and** their recovery codes. They receive an email link to set a new password and a new authenticator. It asks for your password and code again, and is recorded in the audit log.
- **Role** (in the table): change what the person may do. Changes apply at their next request.

You cannot deactivate your own account. The last active Admin can be neither deactivated nor given another role, so an organization always keeps an Admin.
