# Deploy

## Local review environment (any Linux PC with Docker)

```bash
deploy/scripts/dev-up.sh       # build images, create secrets + .env, start everything
deploy/scripts/dev-status.sh   # container health + dependency report
deploy/scripts/dev-down.sh     # stop (data in deploy/.data is kept)
```

Open **http://127.0.0.1:8480**. The home page shows the live status of every service.

- First start downloads the ClamAV signatures (a few hundred MB). `clamd` turns healthy only after that.
- The API is published on 127.0.0.1 only. Nothing else is published.
- Runs as your user ID so `deploy/.data/dpkeys` stays writable. To start from scratch: stop, then delete `deploy/.data/`.
- Frontend work with hot reload: keep the stack running and run `TALENT_RESERVOIR_API_URL=http://127.0.0.1:8480 pnpm dev` in `web/` (http://127.0.0.1:5173).

## Production (Debian VM, docs/09)

1. Copy `deploy/` to the server, `cp .env.example .env`, edit it.
2. As root: `scripts/gen-secrets.sh`, then `scripts/secure-secrets.sh` (per-service owners and ACLs, no world-readable files; needs the `acl` package). Back up `secrets/` with the encrypted config backup.
3. Create `$TALENT_RESERVOIR_DATA_DIR/{postgres,meili,garage/meta,garage/data,clamav,dpkeys}` and `chown 10001:10001 .../dpkeys`.
4. Before the first `up`: set `TALENT_RESERVOIR_CADDY_IP` in `.env`, run `scripts/firewall-docker-user.sh` as root, and install `systemd/talent-reservoir-firewall.service` so the rules return after a reboot.
5. `docker compose up -d`. The `migrate` service applies database migrations and sets up the Garage buckets, then exits; `api` and `worker` start after it.
6. Run `scripts/check-exposure.sh`, and the inbound test it prints from a LAN host that is not Caddy.

### Secrets

| File | Used by |
|---|---|
| `postgres_owner_password` | postgres (superuser in the container), migrate |
| `postgres_app_password` | api, worker (DML-only role `talent_reservoir_app`) |
| `meili_master_key` | meilisearch, api, worker |
| `s3_access_key`, `s3_secret_key` | api, worker; imported into Garage by migrate |
| `garage_rpc_secret`, `garage_admin_token`, `garage_metrics_token` | garage; admin token also by migrate |
| `dp-cert.pfx`, `dp_cert_password` | api, worker (encrypts the Data Protection key ring) |

Compose (without swarm) mounts secret files with their host owner and mode, so each file must be readable by the user its container runs as. `secure-secrets.sh` sets exactly that in production. The local review environment cannot chown without root, so there the files are 0644 inside a 0700 directory, and Garage gets `GARAGE_ALLOW_WORLD_READABLE_SECRETS` from the dev override only.
