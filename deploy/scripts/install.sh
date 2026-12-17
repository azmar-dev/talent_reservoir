#!/usr/bin/env bash
# Installs or upgrades Talent Reservoir on a Linux server with Docker (docs/getting-started.md):
#   1. cp deploy/.env.example deploy/.env   and edit it (the script stops and says what is missing)
#   2. sudo deploy/scripts/install.sh
# Safe to run again (upgrades): secrets and data are kept, the images are rebuilt from this checkout, database
# migrations run on start. Back up first on an existing install (docs/runbook.md, "Backups").
set -euo pipefail
cd "$(dirname "$0")/.."
DEPLOY="$(pwd)"

say() { printf '\n\033[1m%s\033[0m\n' "$*"; }
fail() { echo "ERROR: $*" >&2; exit 1; }

[[ $EUID -eq 0 ]] || fail "Run as root: sudo $0"
command -v docker >/dev/null || fail "Docker is not installed (docs/getting-started.md, \"Install Docker\")."
docker compose version >/dev/null 2>&1 || fail "The Docker Compose plugin is missing: apt-get install docker-compose-plugin"
command -v setfacl >/dev/null || fail "Install the 'acl' package: apt-get install acl"
command -v iptables >/dev/null || fail "iptables is missing (it comes with Docker Engine): apt-get install iptables"
command -v openssl >/dev/null && command -v curl >/dev/null || fail "Install openssl and curl: apt-get install openssl curl"

if [[ ! -f .env ]]; then
  cp .env.example .env
  chmod 0600 .env
  echo "Created deploy/.env from .env.example. Edit it, then run this script again."
  echo "At least: TALENT_RESERVOIR_PUBLIC_URL, _BIND_IP, _KNOWN_PROXIES, _ALLOWED_NETWORKS and the system email settings."
  exit 1
fi
set -a; source .env; set +a

# Refuse the example values: they would lock everyone out or expose the API.
problems=()
[[ "${ASPNETCORE_ENVIRONMENT:-}" == "Production" ]] || problems+=("ASPNETCORE_ENVIRONMENT must be Production")
[[ "${TALENT_RESERVOIR_PUBLIC_URL:-}" == https://* && "${TALENT_RESERVOIR_PUBLIC_URL}" != *example* ]] \
  || problems+=("TALENT_RESERVOIR_PUBLIC_URL: the https:// address users open (not the example)")
[[ -n "${TALENT_RESERVOIR_BIND_IP:-}" && "${TALENT_RESERVOIR_BIND_IP}" != 192.0.2.* && "${TALENT_RESERVOIR_BIND_IP}" != 0.0.0.0 ]] \
  || problems+=("TALENT_RESERVOIR_BIND_IP: this server's LAN IP (not the example, never 0.0.0.0)")
[[ -n "${TALENT_RESERVOIR_KNOWN_PROXIES:-}" && "${TALENT_RESERVOIR_KNOWN_PROXIES}" != *192.0.2.* ]] \
  || problems+=("TALENT_RESERVOIR_KNOWN_PROXIES: your reverse proxy's IP (not the example)")
[[ -n "${TALENT_RESERVOIR_ALLOWED_NETWORKS:-}" && "${TALENT_RESERVOIR_ALLOWED_NETWORKS}" != *192.0.2.* ]] \
  || problems+=("TALENT_RESERVOIR_ALLOWED_NETWORKS: your office LAN and VPN ranges (not the examples)")
if [[ "${TALENT_RESERVOIR_EMAIL_TRANSPORT:-}" == "smtp" ]]; then
  [[ -n "${TALENT_RESERVOIR_SMTP_HOST:-}" && "${TALENT_RESERVOIR_SMTP_FROM:-}" != *example.invalid ]] \
    || problems+=("System email: set TALENT_RESERVOIR_SMTP_HOST and _SMTP_FROM (or EMAIL_TRANSPORT=none and set it up on Admin → System email)")
elif [[ "${TALENT_RESERVOIR_EMAIL_TRANSPORT:-}" == "graph" ]]; then
  echo "Note: TALENT_RESERVOIR_EMAIL_TRANSPORT=graph is ignored; set Microsoft 365 on Admin → System email and change it to none." >&2
fi
if ((${#problems[@]})); then
  echo "deploy/.env needs these values first:" >&2
  printf '  - %s\n' "${problems[@]}" >&2
  exit 1
fi
chmod 0600 .env

DATA="${TALENT_RESERVOIR_DATA_DIR:-/srv/talent-reservoir}"
APP_UID="${TALENT_RESERVOIR_APP_UID:-10001}"
APP_GID="${TALENT_RESERVOIR_APP_GID:-10001}"
COMPOSE=(docker compose -f docker-compose.yml -f docker-compose.build.yml)
export TALENT_RESERVOIR_VERSION="${TALENT_RESERVOIR_VERSION:-0.1.0+$(git -C .. rev-parse --short HEAD 2>/dev/null || echo local)}"

say "1/6 Secrets (deploy/secrets; existing ones are kept)"
scripts/gen-secrets.sh
scripts/secure-secrets.sh

say "2/6 Data folders under $DATA"
mkdir -p "$DATA"/{postgres,meili,garage/meta,garage/data,clamav,dpkeys,journal}
chown "$APP_UID:$APP_GID" "$DATA/dpkeys" "$DATA/journal"

say "3/6 Kernel setting (ptrace lockdown)"
install -m 0644 sysctl/90-talent-reservoir.conf /etc/sysctl.d/90-talent-reservoir.conf
sysctl --system >/dev/null

say "4/6 Firewall: API reachable only from the reverse proxy, no internet for the API"
scripts/firewall-docker-user.sh
sed "s|/opt/talent-reservoir/deploy|$DEPLOY|" systemd/talent-reservoir-firewall.service > /etc/systemd/system/talent-reservoir-firewall.service
systemctl daemon-reload
systemctl enable talent-reservoir-firewall.service >/dev/null

say "5/6 Build the images ($TALENT_RESERVOIR_VERSION) and start"
"${COMPOSE[@]}" build
"${COMPOSE[@]}" --profile backup build backup
docker compose up -d --remove-orphans

say "6/6 Waiting for the app"
url="http://${TALENT_RESERVOIR_BIND_IP}:${TALENT_RESERVOIR_API_PORT:-8080}/health/live"
for _ in $(seq 1 120); do
  code=$(curl -s -o /dev/null -m 3 -w '%{http_code}' "$url" || true)
  [[ "$code" != "000" ]] && break
  sleep 3
done
[[ "${code:-000}" != "000" ]] || { docker compose ps; fail "The API did not answer. See: docker compose logs --tail 100 migrate api"; }
docker compose ps
scripts/check-exposure.sh || echo "Fix the exposure check above before you let users in."

cat <<EOF

Talent Reservoir is running. The first start downloads ClamAV signatures; CV scanning starts once clamd is healthy.

First install only: create your organization and its first admin (prints a single-use setup link):
  deploy/scripts/cli.sh init-org --name "Your Organization" --slug yourorg --time-zone UTC
  deploy/scripts/cli.sh create-admin --org yourorg --email you@your-domain
Then open ${TALENT_RESERVOIR_PUBLIC_URL} through your reverse proxy. Set up backups next (docs/runbook.md).
EOF
