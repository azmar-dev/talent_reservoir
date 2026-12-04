# Connecting a Microsoft 365 mailbox (Microsoft Graph)

Talent Reservoir reads CVs from one or more Exchange Online mailboxes through Microsoft Graph. This is a
one-time task for a Microsoft 365 administrator. It takes about 30 minutes, plus up to 2 hours for
Exchange to apply the permission.

What the app does with the mailbox:

- **Read only.** It reads messages and attachments. It never deletes, moves, flags or marks messages as read,
  and it never sends mail from these mailboxes.
- It polls each mailbox every 60 seconds (`TALENT_RESERVOIR_MAIL_POLL_SECONDS`). Only the **Worker** container
  talks to Microsoft. It needs outbound HTTPS to `login.microsoftonline.com` and `graph.microsoft.com`, which are
  on the egress allow-list (doc 09).
- The credential (a certificate or a client secret) is stored encrypted. It is never shown again after you save it.

The steps below give the app **`Mail.Read` for the CV mailboxes only**, using *RBAC for Applications in
Exchange Online*.

> **Do not grant `Mail.Read` under "API permissions" in Microsoft Entra ID.**
> An Entra application permission is tenant-wide: it would let the app read **every** mailbox in the
> organization. Exchange RBAC grants are added on top of Entra grants and do not narrow them. If `Mail.Read`
> (or `Mail.ReadBasic`, `Mail.ReadWrite`) was already consented for this app, remove it and revoke the admin
> consent before you continue (Entra admin center → Enterprise applications → the app → Permissions).

## 1. Put the CV mailboxes in a group

1. Create a **mail-enabled security group**, for example "CV mailboxes" (Exchange admin center → Recipients →
   Groups → Add a group → Mail-enabled security).
2. Add the CV mailboxes (for example `careers@your-domain`, `jobs@your-domain`) as members, and **only** those.

Later, to give the app another mailbox, add the mailbox to this group. You don't change any permissions.

## 2. Create the app registration

In the Microsoft Entra admin center → App registrations → **New registration**:

- Name: for example "Talent Reservoir mail reader".
- Supported account types: **Accounts in this organizational directory only**.
- Redirect URI: leave empty.

After it is created, note these two values. You enter both in Talent Reservoir:

- **Application (client) ID**
- **Directory (tenant) ID**

Then open **Enterprise applications**, find the same app, and note its **Object ID**. This is the
service-principal object ID, which is different from the app registration's object ID. Step 4 needs it.

Leave **API permissions** without any Mail permissions (see the warning above).

## 3. Create a certificate (recommended) or a client secret

A certificate is preferred. Its private key is never sent to Microsoft, and it can last longer than a secret.

On any machine with OpenSSL:

```bash
# 2-year RSA certificate. Keep these files private; never commit them.
openssl req -x509 -newkey rsa:3072 -sha256 -days 730 -nodes \
  -keyout mail-reader.key -out mail-reader.crt -subj "/CN=talent-reservoir-mail-reader"
# Bundle certificate + key as .pfx (you will be asked for a password).
openssl pkcs12 -export -inkey mail-reader.key -in mail-reader.crt -out mail-reader.pfx
```

- Upload **`mail-reader.crt`** (the public certificate) to the app registration: **Certificates & secrets →
  Certificates → Upload certificate**.
- You will upload **`mail-reader.pfx`** and its password in Talent Reservoir (step 5). After that, store the
  `.pfx` in your password manager or vault and delete `mail-reader.key` and the `.pfx` from the machine.

To use a client secret instead, go to **Certificates & secrets → Client secrets → New client secret** and copy
the **Value**, not the Secret ID. Secrets expire (the maximum is 24 months), so put the renewal date in your
calendar.

## 4. Allow the app to read only the CV mailboxes (Exchange Online PowerShell)

```powershell
Install-Module ExchangeOnlineManagement   # once
Connect-ExchangeOnline -UserPrincipalName <admin@your-domain>

$appId    = "<Application (client) ID>"
$spObject = "<Enterprise application Object ID>"

# 1) Tell Exchange about the app's service principal.
New-ServicePrincipal -AppId $appId -ObjectId $spObject -DisplayName "Talent Reservoir mail reader"

# 2) A scope that contains only the members of the CV mailbox group.
$group = Get-DistributionGroup -Identity "CV mailboxes"
New-ManagementScope -Name "Talent Reservoir CV mailboxes" `
  -RecipientRestrictionFilter "MemberOfGroup -eq '$($group.DistinguishedName)'"

# 3) Grant read-only mail access within that scope only.
New-ManagementRoleAssignment -App $spObject -Role "Application Mail.Read" `
  -CustomResourceScope "Talent Reservoir CV mailboxes"
```

Check the result. A CV mailbox must show `InScope : True`, and any other mailbox must show `InScope : False`:

```powershell
Test-ServicePrincipalAuthorization -Identity $appId -Resource careers@your-domain
Test-ServicePrincipalAuthorization -Identity $appId -Resource someone.else@your-domain
```

Exchange caches permissions, so a new assignment can take **30 minutes to 2 hours** to apply. Until then,
the connection test may report "Access to the mailbox was denied".

If you use one mailbox and don't want a group, scope by address instead:
`-RecipientRestrictionFilter "PrimarySmtpAddress -eq 'careers@your-domain'"`.

## 5. Add the mailbox in Talent Reservoir

As an Admin: **Mail sources → Add a mailbox**.

| Field | Value |
|---|---|
| Name | Any label, e.g. "Careers mailbox" |
| Mailbox address | The CV mailbox, e.g. `careers@your-domain` |
| Folder | `Inbox`, or the name of a folder at the top level or under Inbox |
| Messages to read | *All* (default): new mail, plus the older messages, which go to backlog attribution. *Only new messages* skips the history. |
| Directory (tenant) ID, Application (client) ID | From step 2 |
| Certificate (.pfx) and password, or Client secret | From step 3 |

Saving asks for your password and authenticator code again. Then:

1. Click **Test connection**. The Worker signs in and opens the folder. The test fails if the app still has
   tenant-wide mail permissions in Entra ID (see the warning above). The result usually shows within a few
   seconds, for example "Connected. The folder holds 1234 message(s)."
2. Click **Enable**. The first sync starts at once. New emails show under **Recent messages** within about
   a minute of arriving.

Changing the mailbox, folder or credentials asks for your password and code again, and disables the source
until a new test passes. Changing *Messages to read* re-reads the folder. **Read folder again**
re-reads the whole folder; messages that are already stored are skipped, so nothing is duplicated.

## Renewing the certificate or secret

The Mail sources page shows the certificate's expiry date. Before it expires:

1. Create a new certificate (step 3) and upload its `.crt` to the app registration. Keep the old one for now.
2. In Talent Reservoir, **Edit** the source → *Change the app registration or credential* → upload the new
   `.pfx`. Then test and enable it again.
3. Remove the old certificate from the app registration.

## Troubleshooting

| Message | Likely cause |
|---|---|
| Microsoft sign-in failed (401, invalid_client AADSTS7000215) | Wrong client secret, or it expired. |
| Microsoft sign-in failed (… AADSTS700027 / AADSTS700024) | The certificate is not uploaded to the app registration, or the server clock is wrong. |
| Microsoft sign-in failed (400, … AADSTS90002 / AADSTS700016) | Wrong tenant ID or client ID. |
| Access to the mailbox was denied (403 ErrorAccessDenied) | The role assignment (step 4) is missing, the mailbox is not in the group, or the permission is still propagating. |
| The mailbox or folder was not found (404) | Wrong address, or the folder name does not exist at the top level or under Inbox. |
| Microsoft Graph returned an error (429 / 503) | Throttling. The app waits as Microsoft asks and retries on its own. |

To withdraw access, remove the role assignment
(`Get-ManagementRoleAssignment -RoleAssignee $spObject | Remove-ManagementRoleAssignment`) or delete the
app registration. Then disable the source in Talent Reservoir. Messages already stored are kept, because
candidate data is never deleted automatically.
