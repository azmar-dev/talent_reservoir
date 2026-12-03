#!/usr/bin/env bash
# Production only, run as root (and at boot, after Docker: see deploy/systemd/). Enforces docs/09 §1 and
# ADR 0003 in Docker's DOCKER-USER chain, which Docker evaluates before its own forwarding rules:
#   - the API port is reachable only from the Caddy host;
#   - the API (edge subnet) cannot open connections anywhere: no internet egress.
# Idempotent: rebuilds its own chain each run. Reads deploy/.env.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $EUID -eq 0 ]] || { echo "Run as root." >&2; exit 1; }
set -a; source .env; set +a

EDGE="${TALENT_RESERVOIR_EDGE_SUBNET:?}"
CADDY="${TALENT_RESERVOIR_CADDY_IP:-${TALENT_RESERVOIR_KNOWN_PROXIES%%,*}}"
[[ -n "$CADDY" ]] || { echo "Set TALENT_RESERVOIR_CADDY_IP (or KNOWN_PROXIES) in .env." >&2; exit 1; }
CHAIN=TALENT-RESERVOIR

iptables -N "$CHAIN" 2>/dev/null || iptables -F "$CHAIN"
iptables -C DOCKER-USER -j "$CHAIN" 2>/dev/null || iptables -I DOCKER-USER 1 -j "$CHAIN"

# Replies to connections that were allowed (Caddy -> API, and the API's answers).
iptables -A "$CHAIN" -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN
# Inbound: published API port (8080 inside the container after DNAT) only from Caddy.
iptables -A "$CHAIN" -d "$EDGE" -p tcp --dport 8080 -s "$CADDY" -j RETURN
iptables -A "$CHAIN" -d "$EDGE" -j DROP
# Outbound: nothing new may leave the edge subnet (API has no egress; it talks to postgres/meili/garage on `backend`).
iptables -A "$CHAIN" -s "$EDGE" -j DROP
iptables -A "$CHAIN" -j RETURN

echo "DOCKER-USER rules applied: API reachable only from $CADDY; no egress from $EDGE."
iptables -S "$CHAIN"
