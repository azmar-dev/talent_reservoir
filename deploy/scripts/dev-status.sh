#!/usr/bin/env bash
# Shows container health, the API's overall readiness and the Worker-reported checks for the local stack.
# (Per-dependency details from /health/ready are for signed-in admins only; the home page shows them.)
set -euo pipefail
cd "$(dirname "$0")/.."
set -a; [[ -f .env ]] && source .env; set +a
COMPOSE=(docker compose -f docker-compose.yml -f docker-compose.dev.yml)
"${COMPOSE[@]}" ps --format 'table {{.Service}}\t{{.Status}}'
echo
report="$(curl -s "http://127.0.0.1:${TALENT_RESERVOIR_API_PORT:-8480}/health/ready" || true)"
if [[ -z "$report" ]]; then echo "API not reachable."; exit 1; fi
python3 -c 'import json,sys; print("Overall:", json.loads(sys.argv[1]).get("status"))' "$report"
echo "Worker-reported checks:"
# Local socket inside the postgres container (trust auth); reads only the service_health table.
"${COMPOSE[@]}" exec -T postgres psql -U talent_reservoir_owner -d talent_reservoir -At -F $'\t' \
  -c "SELECT status, name, coalesce(description, '') FROM service_health ORDER BY name" 2>/dev/null \
  | awk -F'\t' '{ printf "  %-10s %-15s %s\n", $1, $2, $3 }' || echo "  (not available)"
