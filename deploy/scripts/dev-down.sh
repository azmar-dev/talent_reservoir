#!/usr/bin/env bash
# Stops the local stack. Data in deploy/.data and secrets are kept.
# To start from scratch: dev-down.sh, then delete deploy/.data yourself.
set -euo pipefail
cd "$(dirname "$0")/.."
docker compose -f docker-compose.yml -f docker-compose.dev.yml down
