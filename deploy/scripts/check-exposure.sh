#!/usr/bin/env bash
# Verifies the network exposure promised in docs/09 §1 and ADR 0003. Run on the server after `up`.
#   1. the API's network (edge) has no internet egress;
#   2. nothing but the API port is published on the host;
#   3. the kernel restricts ptrace (one sandboxed process cannot read another's memory);
#   4. prints the inbound test to run from a LAN host that is NOT Caddy.
set -euo pipefail
cd "$(dirname "$0")/.."
set -a; source .env; set +a
fail=0

project=talent-reservoir
probe_img="curlimages/curl:8.23.0"
echo "1. Egress from the API network (${project}_edge) must be blocked:"
if docker run --rm --network "${project}_edge" "$probe_img" -sS -m 5 -o /dev/null https://example.com 2>/dev/null; then
  echo "   FAIL: a container on the edge network reached the internet. Run scripts/firewall-docker-user.sh."; fail=1
else
  echo "   OK: no egress."
fi

echo "2. Published ports (only api expected):"
published="$(docker compose -f docker-compose.yml ps --format '{{.Service}} {{.Publishers}}' | grep -v '\[\]' || true)"
echo "$published" | sed 's/^/   /'
if echo "$published" | grep -v '^api ' | grep -q 'PublishedPort'; then echo "   FAIL: other services publish ports."; fail=1; else echo "   OK"; fi

echo "3. Kernel ptrace restriction (deploy/sysctl/90-talent-reservoir.conf):"
scope="$(cat /proc/sys/kernel/yama/ptrace_scope 2>/dev/null || echo missing)"
if [[ "$scope" == "2" || "$scope" == "3" ]]; then echo "   OK: ptrace_scope=$scope."
else echo "   FAIL: kernel.yama.ptrace_scope is $scope (want 2). Install deploy/sysctl/90-talent-reservoir.conf."; fail=1; fi

echo "4. From a LAN host that is not Caddy, this must time out:"
echo "     curl -m 5 http://${TALENT_RESERVOIR_BIND_IP}:${TALENT_RESERVOIR_API_PORT:-8080}/health/live"
exit $fail
