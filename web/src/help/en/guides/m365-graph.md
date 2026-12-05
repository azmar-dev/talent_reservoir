# Connect a Microsoft 365 mailbox

This guide is for a **Microsoft 365 administrator**. It takes about 30 minutes, plus up to 2 hours for Exchange Online to apply the permission. At the end, {{product}} can read the CV mailboxes, and only those.

![The pieces and how they fit together](/help/diagrams/m365-flow.svg)

What you will have at the end:

- an app registration in Microsoft Entra ID, with its **Directory (tenant) ID** and **Application (client) ID**,
- a **certificate** (recommended) or a **client secret** for it,
- a permission in Exchange Online that lets the app read the CV mailboxes **only**.

> Do not grant `Mail.Read` (or `Mail.ReadBasic`, `Mail.ReadWrite`) under *API permissions* in Microsoft Entra ID. An Entra permission is tenant-wide: it would let the app read every mailbox in your organization, and the Exchange restriction below cannot narrow it. If it was granted already, remove it and revoke the admin consent first (Entra admin center → Enterprise applications → the app → Permissions).

## 1. Put the CV mailboxes in a group

1. Open the [Exchange admin center](https://admin.exchange.microsoft.com) → **Recipients** → **Groups** → **Add a group**.
2. Choose **Mail-enabled security**, name it for example "CV mailboxes", and finish the wizard.
3. Add the CV mailboxes as members, for example `careers@example.com` and `jobs@example.com`, and **only** those.

Later, to let {{product}} read another mailbox, add it to this group. No permission needs to change.

## 2. Create the app registration

1. Open the [Microsoft Entra admin center](https://entra.microsoft.com) → **Identity** → **Applications** → **App registrations** → **New registration**.
2. **Name:** for example "{{product}} mail reader".
3. **Supported account types:** *Accounts in this organizational directory only*.
4. **Redirect URI:** leave empty. Click **Register**.
5. On the app's **Overview** page, copy the **Application (client) ID** and the **Directory (tenant) ID**. You will paste both into {{product}}.
6. Go to **Enterprise applications** (left menu), find the same app by name, and copy its **Object ID**. This is the *service principal* object ID, which differs from the Object ID on the app registration page. Step 4 needs it.

Leave **API permissions** without any Mail permission.

## 3. Create a certificate (recommended) or a client secret

### Certificate

On any computer with OpenSSL (Linux, macOS, or Git Bash on Windows):

```
# A 2-year certificate. Keep these files private.
openssl req -x509 -newkey rsa:3072 -sha256 -days 730 -nodes \
  -keyout mail-reader.key -out mail-reader.crt -subj "/CN=mail-reader"
# Bundle certificate and key as .pfx (you will choose a password).
openssl pkcs12 -export -inkey mail-reader.key -in mail-reader.crt -out mail-reader.pfx
```

1. In the app registration, open **Certificates & secrets** → **Certificates** → **Upload certificate**, and upload `mail-reader.crt` (the public part).
2. Keep `mail-reader.pfx` and its password for step 5.
3. After step 5, store the `.pfx` in your password manager or vault, and delete `mail-reader.key` and the `.pfx` from the computer.

### Client secret (instead of a certificate)

1. In the app registration, open **Certificates & secrets** → **Client secrets** → **New client secret**.
2. Pick an expiry (at most 24 months) and click **Add**.
3. Copy the **Value** at once (not the *Secret ID*). Microsoft shows it only once.
4. Put the expiry date in your calendar: when the secret expires, mail stops arriving until you enter a new one.

## 4. Allow the app to read only the CV mailboxes

This is done in **Exchange Online PowerShell** ("RBAC for Applications"). On a Windows computer, open PowerShell as the administrator:

```
Install-Module ExchangeOnlineManagement   # only the first time
Connect-ExchangeOnline -UserPrincipalName admin@example.com

$appId    = "<Application (client) ID from step 2>"
$spObject = "<Enterprise application Object ID from step 2>"

# 1) Tell Exchange about the app.
New-ServicePrincipal -AppId $appId -ObjectId $spObject -DisplayName "CV mail reader"

# 2) A scope that contains only the members of the CV mailbox group.
$group = Get-DistributionGroup -Identity "CV mailboxes"
New-ManagementScope -Name "CV mailboxes scope" `
  -RecipientRestrictionFilter "MemberOfGroup -eq '$($group.DistinguishedName)'"

# 3) Read-only mail access, within that scope only.
New-ManagementRoleAssignment -App $spObject -Role "Application Mail.Read" `
  -CustomResourceScope "CV mailboxes scope"
```

Check it. A CV mailbox must show `InScope : True`, any other mailbox `InScope : False`:

```
Test-ServicePrincipalAuthorization -Identity $appId -Resource careers@example.com
Test-ServicePrincipalAuthorization -Identity $appId -Resource someone.else@example.com
```

> Exchange caches permissions: a new assignment can take **30 minutes to 2 hours** to apply. Until then the connection test in {{product}} may say "Access to the mailbox was denied".

With a single mailbox and no group, scope by address instead: `-RecipientRestrictionFilter "PrimarySmtpAddress -eq 'careers@example.com'"`.

Microsoft's reference: [Role Based Access Control for Applications in Exchange Online](https://learn.microsoft.com/exchange/permissions-exo/application-rbac).

## 5. Add the mailbox in {{product}}

As an Admin, open **Mail sources** → **Add a mailbox** and fill in:

| Field | Value |
|---|---|
| Name | Any label, e.g. "Careers mailbox" |
| Mailbox address | The CV mailbox, e.g. `careers@example.com` |
| Folder | `Inbox`, or a folder at the top level or under Inbox |
| Messages to read | *All* (default), *Only new messages*, or *Only older messages* |
| Directory (tenant) ID, Application (client) ID | From step 2 |
| Certificate (.pfx) and password, or Secret value | From step 3 |

![The Add a mailbox form: (1) Directory (tenant) ID and (2) Application (client) ID come from step 2](/help/screens/sources-form.png)

Saving asks for your password and authenticator code again. Then:

1. Click **Test connection**. Within a few seconds it shows, for example, "Connected. The folder holds 1234 message(s)."
2. Click **Enable**. The first read starts at once, and new emails appear under **Recent messages** within about a minute.

## Renewing the certificate or secret

1. Create a new certificate or secret (step 3). For a certificate, upload the new `.crt` and keep the old one for now.
2. In {{product}}, **Edit** the source → tick *Change the app registration or credential* → enter the new one → save.
3. **Test connection**, then **Enable**.
4. Remove the old certificate or secret from the app registration.

## Troubleshooting

| Message | Likely cause |
|---|---|
| Microsoft sign-in failed (401, AADSTS7000215) | Wrong client secret, or it has expired. |
| Microsoft sign-in failed (AADSTS700027 / AADSTS700024) | The certificate is not uploaded to the app registration, or the server's clock is wrong. |
| Microsoft sign-in failed (400, AADSTS90002 / AADSTS700016) | Wrong tenant ID or client ID. |
| Access to the mailbox was denied (403) | Step 4 is missing, the mailbox is not in the group, or the permission is still being applied (wait up to 2 hours). |
| The mailbox or folder was not found (404) | Wrong address, or the folder is not at the top level or under Inbox. |
| Microsoft Graph returned an error (429 / 503) | Microsoft is throttling. {{product}} waits as asked and retries by itself. |

To withdraw access: remove the role assignment (`Get-ManagementRoleAssignment -RoleAssignee $spObject | Remove-ManagementRoleAssignment`) or delete the app registration, then disable the source in {{product}}. Messages already stored are kept.
