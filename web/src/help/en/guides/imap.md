# Connect an IMAP mailbox

Use this for any mailbox that is not Microsoft 365 or Google Workspace: Yahoo Mail, Zoho Mail, Fastmail, Proton Mail, or your own mail server. It takes about 10 minutes (Proton Mail Bridge about 30). At the end, {{product}} reads the mailbox **read-only**: it never marks mail as read, flags, moves or deletes it.

You need:

- the mailbox address,
- an **app password** for it (never the account's own password),
- an administrator account in {{product}}.

## 1. Create an app password

| Provider | Where | Notes |
|---|---|---|
| Yahoo Mail | Account info → Account security → *Generate app password* | |
| Zoho Mail | My Account → Security → *App passwords* | Turn on IMAP access in Mail settings first. Server `imap.zoho.com` (EU accounts: `imap.zoho.eu`). |
| Fastmail | Settings → Privacy & Security → *App passwords* → access *IMAP* | |
| Gmail | Google account → Security → 2-Step Verification → *App passwords* | For Google Workspace, the [Gmail mailbox guide](guide:gmail) is better. |
| Outlook.com | — | Outlook.com no longer accepts app passwords for IMAP. Use a Microsoft 365 mailbox ([guide](guide:m365-graph)) or another provider. |
| Your own server | Ask its administrator | Ask for the host name, port (usually 993) and whether it uses its own certificate. |

## 2. Add the source

1. In {{product}}: Admin → **Mail sources** → *Add*. Choose **IMAP (other providers)**.
2. Enter a name, the mailbox address and the folder (`INBOX`, or a folder you made for CVs).
3. Choose the **provider**. It fills in the server, port and security. For your own server, choose *Other* and enter them.
4. Enter the **app password**. Leave *User name* empty unless the provider signs in with something other than the address.
5. Save, confirm it's you, then *Test connection*. When it succeeds, *Enable*.

## Proton Mail (through Proton Mail Bridge)

Proton Mail encrypts mail end to end, so other apps can only read it through **Proton Mail Bridge**, which needs a paid Proton plan. The Bridge runs beside {{product}} and decrypts mail for it. Whoever runs the server does steps 1 to 3.

1. **Run the Bridge** as its own container on the same Docker host, in the CLI (headless) mode, and sign in to the Proton account once with its `login` command. Follow Proton's guide for the Bridge's command-line interface. Give the container a fixed name, for example `protonmail-bridge`, and put it on the Worker's `egress` network so the Worker can reach it and the Bridge can reach Proton.
2. **Allow the Bridge's host and port** in `deploy/.env`: `TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS=protonmail-bridge:1143`. {{product}} never connects to internal addresses that are not listed there, and a listed host only on its listed port. Restart the Worker and the API.
3. **Note the Bridge's IMAP settings**, shown by its `info` command: the port (1143, STARTTLS) and the **mailbox password** the Bridge generated. That password is not your Proton password.
4. In {{product}}, add an IMAP source with the provider **Proton Mail (Bridge)**. The host is filled in as `protonmail-bridge`. Change it if you named the container differently. Enter the Bridge's mailbox password and save.
5. *Test connection*. It fails with *"The server's certificate is not trusted"*, because the Bridge makes its own certificate. Compare the fingerprint shown with the Bridge's certificate (`openssl x509 -in cert.pem -noout -fingerprint -sha256` on the Bridge's `cert.pem`). If they match, choose **Trust this certificate…**, confirm it's you, and test again.

The Bridge only reads. {{product}} never sends mail through it, so its SMTP part is not needed.

## Troubleshooting

| Message | What to do |
|---|---|
| *The server refused the user name or password* | Use an app password, not the account password. Check that IMAP access is turned on at the provider. |
| *The server's certificate is not trusted* | A normal provider: check the host name. Your own server or Proton Mail Bridge: compare the fingerprint, then trust it. |
| *The server's certificate changed* | The server presented a different certificate from the trusted one. Ask its administrator why before trusting the new one. |
| *The IMAP server was not found on the internet* | Check the host name. A server on your own network must be listed by the server owner in `TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS` (as `host:port` for a port other than 993/143). |
| *Port … is not an IMAP port* | Use 993 or 143, or have the host listed with its port. |
| *The IMAP server was too slow to answer* | Each step has 5 minutes. The source tries again at the next poll. |
| *The folder was not found* | Check the folder name. Most providers call the inbox `INBOX`; subfolders may need their full path. |
| *The server does not offer STARTTLS* | Choose TLS on port 993. |
