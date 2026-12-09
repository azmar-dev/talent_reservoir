# Talent Reservoir

Self-hosted CV intake, screening and search for HR teams.

Talent Reservoir reads CVs from your company mailboxes and scans each file for threats. An LLM extracts the details into a structured profile, then advisory scores are computed against each job's rubric. Duplicate candidates are merged, and every CV ever received stays in one searchable talent reservoir with very fast faceted search. Admins create job openings, each with a Job ID that applicants put in the email subject, and can publish them to Facebook and LinkedIn.

It runs on your own server with Docker Compose. It is built for a small HR team on an office network or VPN, and it does not need a GPU.

## Features

- **Mail sources:** Microsoft 365 (Graph), Gmail and Google Workspace, and any IMAP mailbox (Yahoo, Zoho, Fastmail, Proton Mail through Bridge, your own server). Access is always read-only.
- **Safety first:** every attachment is scanned with ClamAV and parsed only in a sandbox with no network access. Users only ever see a sanitized PDF.
- **AI extraction and scoring:** works with Google Gemini or any OpenAI-compatible API. Contact details are never sent to the model, and protected attributes never affect a score. AI output is advisory: no candidate is ever rejected automatically.
- **Search:** Meilisearch with facets, saved searches and daily alerts, plus CSV export.
- **Backlog import:** years of old CV emails without Job IDs are attributed to jobs, with AI suggestions.
- **Accounts:** two-factor sign-in (authenticator app or passkeys), roles, step-up confirmation for sensitive actions, and a full audit log.
- **Company-agnostic and multi-tenant ready:** branding, languages and settings belong to each organization.

## Install with Docker

Everything runs in Docker containers with Docker Compose. You only need Docker Engine with the Compose plugin and git; .NET, Node and Python are for development only. **[docs/getting-started.md](docs/getting-started.md)** is the full guide: requirements, installing Docker, a server install behind your reverse proxy, the admin's first hour, and everyday Docker commands.

**Try it on your computer** (synthetic data, http://localhost:8480):

```bash
deploy/scripts/dev-up.sh                     # build and start; creates deploy/.env and deploy/secrets on first run
deploy/scripts/dev-cli.sh init-org --name "Demo Organization" --slug demo --time-zone UTC
deploy/scripts/dev-cli.sh create-admin --org demo --email admin@example.test   # prints a one-time setup link
deploy/scripts/dev-cli.sh seed-demo --org demo --count 80   # optional: synthetic candidates
```

Mail the app sends shows up in Mailpit at http://127.0.0.1:8025. The first start waits a few minutes for ClamAV to download its signatures.

**Install on a server** (Linux with Docker, behind an HTTPS reverse proxy on your network):

```bash
sudo git clone https://github.com/azmar-dev/talent_reservoir.git /opt/talent-reservoir && cd /opt/talent-reservoir
sudo cp deploy/.env.example deploy/.env && sudo nano deploy/.env    # your address, IPs and email settings
sudo deploy/scripts/install.sh                                      # secrets, firewall, build, start; re-run to upgrade
```

The installer builds the images with `deploy/docker-compose.build.yml` and runs `deploy/docker-compose.yml`. Then create your organization and first admin with `deploy/scripts/cli.sh` ([details](docs/getting-started.md#23-install)).

## Documentation

- **[Getting started](docs/getting-started.md)**: install, first steps, Docker commands, troubleshooting
- [Architecture](docs/01-architecture.md), [data model](docs/02-data-model.md), [ingestion](docs/03-ingestion.md), [AI pipeline](docs/04-ai-pipeline.md), [search](docs/05-search.md)
- [Security](docs/06-auth-security.md), [threat model](docs/threat-model.md), [runbook](docs/runbook.md)
- [Architecture decision records](docs/adr/)
- In the app, every field has a **?** button that opens its help. Setup guides for each mail provider are in the help panel.

## Development

```bash
dotnet build TalentReservoir.sln && dotnet test TalentReservoir.sln   # integration tests use Testcontainers (Docker)
cd web && pnpm i && pnpm test && pnpm build
cd extractor && uv sync && uv run pytest
python3 tools/third_party_notices.py                                  # after changing dependencies
```

The test fixtures are synthetic. Never commit real CVs or personal data.

## License

Copyright (C) 2026 the Talent Reservoir authors (see [AUTHORS.md](AUTHORS.md)).

Talent Reservoir is free software. You can redistribute it and/or modify it under the terms of the **GNU Affero General Public License** as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. See [LICENSE](LICENSE).

It is distributed in the hope that it will be useful, but **without any warranty**, without even the implied warranty of merchantability or fitness for a particular purpose.

In practice:

- You may use it for free, including commercially, run it for your own organization, and change it.
- If you give a copy to others, or let users reach a **modified** version over a network, you must offer them its complete source code under the same license. The app shows a "Source code" link on every page for this. If you run a modified version, set `TALENT_RESERVOIR_SOURCE_URL` to your source.
- Third-party components keep their own licenses. They are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). PDF processing uses PyMuPDF (AGPL-3.0); Garage (AGPL-3.0), ClamAV (GPL-2.0), PostgreSQL and Meilisearch run as separate, unmodified containers.

Microsoft 365, Gmail, Google Workspace, Facebook, LinkedIn, Proton Mail and the other product names mentioned here are trademarks of their owners. Talent Reservoir is not affiliated with or endorsed by them.

## Security

Please report vulnerabilities privately to the maintainers rather than in a public issue. See [docs/threat-model.md](docs/threat-model.md) for the design.
