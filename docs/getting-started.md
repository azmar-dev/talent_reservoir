# Getting started

This guide takes you from nothing to a running Talent Reservoir that reads your mailbox. It covers:

1. [Try it on your own computer](#1-try-it-on-your-own-computer): about 15 minutes, with synthetic data.
2. [Install it on a server](#2-install-it-on-a-server) for real use.
3. [Your first hour as an admin](#3-your-first-hour-as-an-admin).
4. [Running it with Docker](#4-running-it-with-docker): everyday commands, upgrades and troubleshooting.

Everything runs in Docker containers. You do not need .NET, Node or Python on the machine. Those are only for [development](../README.md#development).

---

## Requirements

| | Try it locally | Server |
|---|---|---|
| OS | Linux with Docker (Docker Desktop on macOS/Windows is untested) | Linux, x86-64. Developed and tested on Debian 13; any distribution with current Docker Engine should work |
| CPU / RAM | 4 cores, 8 GB | 8 vCPU, 16 GB recommended. ClamAV and OCR are the heaviest parts; more CPU speeds up importing old mail |
| Disk | 20 GB free | 100 GB system disk plus a data disk sized for your CVs. Every CV is kept as the original plus a safe PDF, and old files can be compressed (Admin → Storage) |
| Software | Docker Engine with the Compose plugin, git | Docker Engine with the Compose plugin, git, `acl`, `curl` |
| Network | Internet access while building and running | See below |

**The server also needs:**

- **A reverse proxy with HTTPS** (Caddy, nginx, Traefik, …) on another machine in your network. Talent Reservoir publishes plain HTTP to that proxy only. HTTPS is required: sign-in cookies, passkeys and 2FA depend on it. An internal certificate is fine.
- **A host name** for the app, for example `cv.your-company.internal`. Passkeys do not work with a bare IP address.
- **A way to send system email** (invitations, password resets, security notices): an SMTP account or a Microsoft 365 mailbox.
- **Outbound internet** for the services that need it: your mail provider (Microsoft Graph, Gmail or IMAP), the AI provider, ClamAV signature updates and, if used, Facebook/LinkedIn. The API container itself gets no internet; the install firewall enforces that.
- **An AI provider account:** Google Gemini, or any OpenAI-compatible API. No GPU is needed; all AI runs at the provider.

Talent Reservoir is built for an office network or VPN. **Do not expose it to the internet.**

---

## Install Docker

On Debian (Ubuntu is the same, with `ubuntu` in place of `debian` in the URLs), from [Docker's official repository](https://docs.docker.com/engine/install/debian/):

```bash
sudo apt-get update && sudo apt-get install -y ca-certificates curl git acl
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/debian/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/debian $(. /etc/os-release && echo "$VERSION_CODENAME") stable" \
  | sudo tee /etc/apt/sources.list.d/docker.list > /dev/null
sudo apt-get update && sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
docker compose version   # must print "Docker Compose version v2…"
```

Use `docker compose` (with a space), not the old `docker-compose`.

To try it locally as your own user, add yourself to the `docker` group (`sudo usermod -aG docker $USER`, then log out and in). On a server, leave the group empty and use `sudo`: membership in `docker` is equivalent to root.

---

## 1. Try it on your own computer

```bash
git clone https://github.com/azmar-dev/talent_reservoir.git talent-reservoir && cd talent-reservoir
deploy/scripts/dev-up.sh
```

`dev-up.sh` builds the images, creates random secrets and a local `deploy/.env`, and starts everything. The first run takes a while: the images are built, and ClamAV downloads its virus signatures (a few hundred MB).

Then create an organization and its first admin, and add synthetic data:

```bash
deploy/scripts/dev-cli.sh init-org --name "Demo Organization" --slug demo --time-zone UTC
deploy/scripts/dev-cli.sh create-admin --org demo --email admin@example.test
deploy/scripts/dev-cli.sh seed-demo --org demo --count 80   # optional: synthetic candidates, CV PDFs and 3 jobs
```

`create-admin` prints a **single-use setup link**. Open it, choose a password and enrol an authenticator app (two-factor sign-in is required for everyone). The app is at **http://localhost:8480**. Email the app sends (invitations, resets) is caught by Mailpit at **http://127.0.0.1:8025**, so nothing reaches real inboxes.

```bash
deploy/scripts/dev-status.sh   # health of every container
deploy/scripts/dev-down.sh     # stop; data in deploy/.data is kept
```

To start from scratch, stop and delete `deploy/.data/`. The local stack is for review only: it listens on 127.0.0.1 and uses development settings. Do not use it for real CVs.

---

## 2. Install it on a server

Three steps: get the code, fill in one settings file, run the installer.

### 2.1 Get the code

```bash
sudo git clone https://github.com/azmar-dev/talent_reservoir.git /opt/talent-reservoir
cd /opt/talent-reservoir
```

### 2.2 Settings

```bash
sudo cp deploy/.env.example deploy/.env
sudo nano deploy/.env
```

The values you must set:

| Setting | What to put |
|---|---|
| `TALENT_RESERVOIR_PUBLIC_URL` | The `https://` address users open, for example `https://cv.your-company.internal` |
| `TALENT_RESERVOIR_BIND_IP` | This server's LAN IP. The API port is published only on it, never on `0.0.0.0` |
| `TALENT_RESERVOIR_KNOWN_PROXIES` | Your reverse proxy's IP. Only it may reach the API port, and only its `X-Forwarded-*` headers are trusted |
| `TALENT_RESERVOIR_ALLOWED_NETWORKS` | Your office LAN and VPN ranges (CIDR, comma-separated). Requests from anywhere else are refused |
| `TALENT_RESERVOIR_DATA_DIR` | Where data lives (default `/srv/talent-reservoir`); ideally a separate, backed-up disk |

The rest have working defaults; `.env.example` explains each. Keys for system email, your mailbox, AI provider and social pages are **not** set here: you enter them in the app, which stores them encrypted.

### 2.3 Install

```bash
sudo deploy/scripts/install.sh
```

The installer checks your settings and stops with a clear message if one is missing. Then it:

1. creates random secrets in `deploy/secrets/` and gives each file only to the service that reads it;
2. creates the data folders;
3. installs a kernel setting that stops one process from reading another's memory;
4. installs firewall rules: the API port answers only your reverse proxy, and the API container has no internet access (re-applied at boot by a systemd service);
5. builds the app images from this checkout (`deploy/docker-compose.build.yml`) and starts all services. The `migrate` service creates the database and storage buckets, then exits;
6. waits for the app and checks the network exposure.

When it finishes, create your organization and first admin:

```bash
sudo deploy/scripts/cli.sh init-org --name "Your Organization" --slug yourorg --time-zone Europe/Berlin --phone-region DE
sudo deploy/scripts/cli.sh create-admin --org yourorg --email you@your-company.example
```

Use your own time zone and two-letter country code; `--phone-region` is used to read local phone numbers in CVs. `create-admin` prints a single-use setup link, valid for 24 hours. Open it through your reverse proxy's address.

### 2.4 Reverse proxy

Point your proxy at `http://<BIND_IP>:8080` and allow only your office and VPN ranges. It must pass the original host and the client IP.

**Caddy:**

```
cv.your-company.internal {
    tls internal                      # or your company certificate
    @allowed remote_ip 10.0.0.0/8     # your office LAN and VPN ranges
    handle @allowed {
        reverse_proxy <BIND_IP>:8080
    }
    respond 403
}
```

**nginx:**

```nginx
server {
    listen 443 ssl;
    server_name cv.your-company.internal;
    ssl_certificate     /etc/ssl/cv.crt;
    ssl_certificate_key /etc/ssl/cv.key;
    allow 10.0.0.0/8;                 # your office LAN and VPN ranges
    deny all;
    client_max_body_size 10m;         # image uploads are at most 5 MB
    location / {
        proxy_pass http://<BIND_IP>:8080;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

The proxy must run on another machine than Talent Reservoir: the firewall rules allow the API port to exactly one source IP, the proxy's.

### 2.5 Backups

Set up backups before real CVs arrive. [docs/runbook.md](runbook.md), section *Backups: first setup*, covers encrypted nightly database and file backups, the secrets backup and the monthly restore test.

### Installing by hand

`install.sh` only runs the steps in [deploy/README.md](../deploy/README.md#production-debian-vm-docs09). Follow those if you want to do each one yourself, or if you build the images on another machine.

---

## 3. Your first hour as an admin

Everything below is in the app. Every field has a **?** button that explains it, and the help panel has step-by-step guides for each mail provider and AI provider.

1. **Sign in** with the setup link: choose a password, enrol an authenticator app (or a passkey later under *Profile & security*), and store the recovery codes.
2. **Admin → System email:** choose Microsoft 365 or SMTP so invitations and password resets can be sent, then click **Send test email**. For Microsoft 365, the help's guide walks through the shared mailbox and the app permission.
3. **Admin → Organization:** legal and display name, careers email, job code prefix (Job IDs start with it), time zone, phone region, logo and colours. If you hire for several companies, add them under **Admin → Companies**.
4. **Admin → AI:** add a provider: Google Gemini, or any OpenAI-compatible endpoint. Choose its **data policy** honestly. Providers that may train on your data only ever get redacted text, and contact details are never sent to any provider.
5. **Admin → Mail sources:** add the mailbox CVs arrive in: Microsoft 365, Gmail / Google Workspace, or IMAP. Access is read-only: nothing in the mailbox is ever moved, deleted or marked as read. Choose whether to read only new mail or older mail too.
6. **Admin → Users:** invite recruiters and hiring managers. Each gets an email with a setup link. See *Roles* in the help for who can see what.
7. **Jobs → New job:** each job gets a Job ID: your prefix, the year, a number and a check character. Ask applicants to put it in their email subject: then CVs land on the job automatically. Write or generate the rubric that applications are scored against. Optionally publish the job to Facebook or LinkedIn (**Admin → Social**).
8. **Watch the first CVs arrive.** The home page shows the health of every service. Each attachment is virus-scanned, converted to a safe PDF in a sandbox with no network, read by the AI and scored. CVs without a Job ID wait in **Unassigned**, and everyone ends up searchable under **Candidates**.
9. **Old mail:** if the mailbox holds years of CVs, **Admin → Backlog** imports them and helps attribute each to the job it was for.
10. **Admin → Storage:** choose what happens to old files: compress them (default), or remove the file bytes after a number of months. Candidate data itself is never deleted automatically.

AI scores are advice for people, never decisions: no candidate is rejected automatically, and protected attributes (age, gender, religion, nationality, photo, health…) never feed a score.

---

## 4. Running it with Docker

On a server, run these from the `deploy/` folder with `sudo` (`cd /opt/talent-reservoir/deploy`). For the local review stack, use `deploy/scripts/dev-status.sh`, `dev-down.sh` and `dev-up.sh` instead.

| Task | Command |
|---|---|
| Status of every service | `docker compose ps` |
| Follow the logs of one service | `docker compose logs -f --tail 100 worker` (or `api`, `migrate`, `clamd`, `extractor`, …) |
| Restart one service | `docker compose restart worker` |
| Stop everything | `docker compose down` (data under `TALENT_RESERVOIR_DATA_DIR` is kept) |
| Start again | `docker compose up -d` |
| Run an app command | `scripts/cli.sh <command>`, for example `scripts/cli.sh reindex` (rebuild the search index) |
| Back up now | `scripts/backup.sh` (after the first setup in the runbook) |

The services:

| Service | Role |
|---|---|
| `api` | The web app and its API. The only service with a published port, and it has no internet access |
| `worker` | Background work: reads mailboxes, runs the file pipeline, calls the AI, sends email, keeps search up to date |
| `migrate` | Runs at start: database migrations and storage setup, then exits |
| `postgres` | The database, the system of record |
| `meilisearch` | The search index, rebuilt from the database at any time |
| `garage` | File storage (S3-compatible) for CVs and images |
| `clamd`, `freshclam` | Virus scanning, and its signature updates |
| `extractor` | Opens untrusted files in a sandbox with no network and turns them into text and safe PDFs |
| `backup` | Runs only when you run a backup |

### Upgrading

```bash
cd /opt/talent-reservoir
sudo deploy/scripts/backup.sh          # back up first
sudo git pull
sudo deploy/scripts/install.sh         # rebuilds the images, applies migrations, restarts
```

Read the *Upgrade notes* in [docs/runbook.md](runbook.md) before upgrading: a release may need one extra step.

### Troubleshooting

| Symptom | What to check |
|---|---|
| CVs wait and are not scanned | On first start ClamAV downloads its signatures for several minutes. `docker compose ps` shows `clamd` as `healthy` when it is ready |
| The browser shows 403 or "not allowed" | Your IP is not in `TALENT_RESERVOIR_ALLOWED_NETWORKS`, or the proxy IP is not in `TALENT_RESERVOIR_KNOWN_PROXIES` |
| The page does not load through the proxy | The firewall allows only the proxy's IP: test from the proxy machine. Check that the host in `TALENT_RESERVOIR_PUBLIC_URL` matches the one users type |
| Sign-in loops or cookies are refused | The app must be opened over `https://` at the `PUBLIC_URL` address, and the proxy must send `X-Forwarded-Proto` |
| Passkeys are unavailable | They need a host name, not an IP address, in `PUBLIC_URL` |
| No invitation emails | Admin → System email → **Send test email**; the result says what to check |
| A mailbox stopped syncing, or the AI fails | The admin home page shows each service's status, and Admin → Mail sources and Admin → AI show the last error. [docs/runbook.md](runbook.md) has the fixes |

More: [deploy/README.md](../deploy/README.md) (every deploy file and secret), [docs/09-deployment-ops.md](09-deployment-ops.md) (network design and monitoring), [docs/runbook.md](runbook.md) (operations, backups, restore), [docs/threat-model.md](threat-model.md) (security design).
