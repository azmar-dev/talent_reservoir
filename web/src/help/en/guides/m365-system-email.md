# Send system email with Microsoft 365

This guide is for a **Microsoft 365 administrator**. It takes about 15 minutes, plus up to an hour for Exchange Online to apply the permission. At the end, {{product}} can send invitations and notices from one no-reply mailbox, and from no other mailbox.

What you will have at the end:

- a **shared mailbox** to send from, for example `no-reply@example.com` (free: shared mailboxes need no licence),
- an app registration in Microsoft Entra ID, with its **Directory (tenant) ID**, **Application (client) ID** and a **client secret**,
- a permission in Exchange Online that lets the app send as that mailbox **only**.

> Do not grant `Mail.Send` under *API permissions* in Microsoft Entra ID. An Entra permission is tenant-wide: it would let the app send as **every** mailbox in your organization, including yours. Step 4 gives the permission for the one mailbox instead.

## 1. Create the shared mailbox

1. Open the [Exchange admin center](https://admin.exchange.microsoft.com) → **Recipients** → **Mailboxes** → **Add a shared mailbox**.
2. **Display name:** for example "No reply". **Email address:** for example `no-reply@example.com`.
3. Click **Create**. You do not need to add members.

A shared mailbox needs no licence while it stays under 50 GB and nobody signs in to it directly. {{product}} does not keep copies of what it sends, so it stays small.

## 2. Create the app registration

1. Open the [Microsoft Entra admin center](https://entra.microsoft.com) → **Identity** → **Applications** → **App registrations** → **New registration**.
2. **Name:** for example "{{product}} system email".
3. **Supported account types:** *Accounts in this organizational directory only*. **Redirect URI:** leave empty. Click **Register**.
4. On the **Overview** page, copy the **Application (client) ID** and the **Directory (tenant) ID**.
5. Go to **Enterprise applications** (left menu), find the same app by name, and copy its **Object ID**. Step 4 needs it.

Leave **API permissions** as they are.

## 3. Create a client secret

1. In the app registration → **Certificates & secrets** → **Client secrets** → **New client secret**.
2. Description: for example "{{product}}". Expires: 24 months (the longest offered).
3. Copy the **Value** right away. It is shown only once. (The *Secret ID* is not the secret.)

Put a reminder in your calendar a few weeks before it expires.

## 4. Allow the app to send as this mailbox only

Open PowerShell with the Exchange Online module and sign in as an administrator (`Connect-ExchangeOnline`). Replace the three values, then run:

```powershell
$appId    = "<Application (client) ID>"
$spObject = "<Object ID from Enterprise applications>"
$mailbox  = "no-reply@example.com"

# 1) Tell Exchange about the app.
New-ServicePrincipal -AppId $appId -ObjectId $spObject -DisplayName "System email sender"

# 2) A scope that contains only the no-reply mailbox.
New-ManagementScope -Name "System email sender" -RecipientRestrictionFilter "PrimarySmtpAddress -eq '$mailbox'"

# 3) Allow sending, within that scope only.
New-ManagementRoleAssignment -App $spObject -Role "Application Mail.Send" -CustomResourceScope "System email sender"
```

Check it (it can take up to an hour before the answer is right):

```powershell
Test-ServicePrincipalAuthorization -Identity $appId -Resource $mailbox             # InScope: True
Test-ServicePrincipalAuthorization -Identity $appId -Resource someone@example.com  # InScope: False
```

## 5. Enter it in {{product}}

Administration → **System email**:

1. **Send with:** Microsoft 365 (Exchange Online).
2. Paste the **Directory (tenant) ID** and the **Application (client) ID**.
3. **Send as:** the shared mailbox's address.
4. **Client secret:** the secret's Value.
5. Click **Save** (you will be asked for your password and authenticator code), then **Send test email**.

The test email arrives in your own inbox within a few seconds. If it fails, the message says what to check.

## Renewing the client secret

Before the secret expires: create a new one (step 3), paste it on Administration → System email, save, and send a test email. Then delete the old secret from the app registration.
