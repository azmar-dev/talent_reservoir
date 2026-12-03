#!/usr/bin/env bash
# Shows container health and the API's dependency report for the local stack.
set -euo pipefail
cd "$(dirname "$0")/.."
set -a; [[ -f .env ]] && source .env; set +a
docker compose -f docker-compose.yml -f docker-compose.dev.yml ps --format 'table {{.Service}}\t{{.Status}}'
echo
report="$(curl -s "http://127.0.0.1:${TALENT_RESERVOIR_API_PORT:-8480}/health/ready" || true)"
if [[ -z "$report" ]]; then echo "API not reachable."; exit 1; fi
python3 - "$report" <<'PY'
import json, sys
r = json.loads(sys.argv[1])
print("Overall:", r["status"])
for d in r["dependencies"]:
    print(f"  {d['status']:<10} {d['name']:<15} {d.get('description') or ''}")
PY
