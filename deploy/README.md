# Deploy

## Local review environment (any Linux PC with Docker)

```bash
deploy/scripts/dev-up.sh       # build images, create secrets + .env, start everything
deploy/scripts/dev-status.sh   # container health + dependency report
deploy/scripts/dev-down.sh     # stop (data in deploy/.data is kept)
deploy/scripts/dev-cli.sh ...  # run a talent-reservoir CLI command in the API container
```

Open **http://localhost:8480** (passkeys need this name; http://127.0.0.1:8480 works for everything else). First run, create an organization and its first admin (example values):

```bash
deploy/scripts/dev-cli.sh init-org --name "Demo Organization" --slug demo --time-zone UTC
deploy/scripts/dev-cli.sh create-admin --org demo --email admin@example.test
```

`create-admin` prints a single-use setup link: open it, choose a password and enrol an authenticator app. Admins see the live status of every service on the home page.

To review the screens with data, fill the org with synthetic candidates, generated CV PDFs and three demo jobs (Development only; refused on a server): `deploy/scripts/dev-cli.sh seed-demo --org demo --count 80`. The Worker scores and indexes them within a minute. For the backlog import (Admin → Backlog), add a synthetic historical mailbox with 8 hidden jobs: `deploy/scripts/dev-cli.sh seed-backlog --org demo --count 2000`.

- All system email (invites, resets, notices) goes to **Mailpit** at http://127.0.0.1:8025, never to real inboxes. Mailpit has no login, so anyone on this PC can read the setup links it holds; it exists only in the dev override. `scripts/check-exposure.sh` is for production and expects the API to be the only published port, so do not run it against the dev stack.
- End-to-end tests run against this stack: `cd tests/e2e && pnpm i && pnpm install-browser && pnpm test`.

- First start downloads the ClamAV signatures (a few hundred MB). `clamd` turns healthy only after that.
- The API (8480) and Mailpit (8025) are published on 127.0.0.1 only. Nothing else is published.
- Runs as your user ID so `deploy/.data/dpkeys` stays writable. To start from scratch: stop, then delete `deploy/.data/`.
- Frontend work with hot reload: keep the stack running and run `TALENT_RESERVOIR_API_URL=http://127.0.0.1:8480 pnpm dev` in `web/` (http://127.0.0.1:5173).

## Production (Debian VM, docs/09)

The quick way is `sudo deploy/scripts/install.sh` after editing `.env` ([docs/getting-started.md](../docs/getting-started.md#2-install-it-on-a-server)). It runs the steps below. Do them by hand if you prefer:

1. Clone the repository on the server (or build the images elsewhere and `docker save`/`docker load` them), `cd deploy`, `cp .env.example .env`, edit it. Build the images: `docker compose -f docker-compose.yml -f docker-compose.build.yml build` and `docker compose -f docker-compose.yml -f docker-compose.build.yml --profile backup build backup`.
2. As root: `scripts/gen-secrets.sh`, then `scripts/secure-secrets.sh` (per-service owners and ACLs, no world-readable files; needs the `acl` package). Back up `secrets/` with the encrypted config backup.
3. Create `$TALENT_RESERVOIR_DATA_DIR/{postgres,meili,garage/meta,garage/data,clamav,dpkeys,journal}` and `chown 10001:10001 .../dpkeys .../journal`.
4. Before the first `up`: set your reverse proxy's IP (`TALENT_RESERVOIR_KNOWN_PROXIES`; `TALENT_RESERVOIR_CADDY_IP` overrides it for the firewall only), run `scripts/firewall-docker-user.sh` as root, and install `systemd/talent-reservoir-firewall.service` so the rules return after a reboot.
5. `docker compose up -d`. The `migrate` service applies database migrations and sets up the Garage buckets, then exits; `api` and `worker` start after it.
6. Create the organization and first admin: `scripts/cli.sh init-org --name … --slug … --time-zone …`, then `scripts/cli.sh create-admin --org <slug> --email <address>`; it prints a single-use setup link (24 h). Set `TALENT_RESERVOIR_PUBLIC_URL` in `.env` first. After signing in, set up system email on Admin → System email (ADR 0029) so invitations can be sent.
7. As root: `cp sysctl/90-talent-reservoir.conf /etc/sysctl.d/ && sysctl --system` (ptrace lockdown, ADR 0018).
8. Run `scripts/check-exposure.sh`, and the inbound test it prints from a LAN host that is not Caddy.
9. Backups: see `docs/runbook.md` ("Backups: first setup").

### Secrets

| File | Used by |
|---|---|
| `postgres_bootstrap_password` | postgres: the container superuser `talent_reservoir_bootstrap`, used only by the first-init scripts |
| `postgres_owner_password` | migrate, backup (`talent_reservoir_owner`: owns the schema, not a superuser) |
| `postgres_app_password` | api, worker (DML-only role `talent_reservoir_app`) |
| `meili_master_key` | meilisearch, worker |
| `meili_search_key` | api (search only; derived from the master key and a fixed key uid by `gen-secrets.sh`, created in Meilisearch by the worker) |
| `s3_access_key`, `s3_secret_key` | worker, backup; imported into Garage by migrate |
| `s3_api_access_key`, `s3_api_secret_key` | api (read `cv-clean`/`cv-archive`/`media`, write-only `cv-quarantine`); imported and granted by migrate |
| `garage_rpc_secret`, `garage_admin_token`, `garage_metrics_token` | garage; admin token also by migrate |
| `dp-cert.pfx`, `dp_cert_password` | api, worker (encrypts the Data Protection key ring) |
| `recovery_pepper` | api (HMAC key for 2FA recovery codes; required outside Development) |

Compose (without swarm) mounts secret files with their host owner and mode, so each file must be readable by the user its container runs as. `secure-secrets.sh` sets exactly that in production. The local review environment cannot chown without root, so there the files are 0644 inside a 0700 directory, and Garage gets `GARAGE_ALLOW_WORLD_READABLE_SECRETS` from the dev override only.
