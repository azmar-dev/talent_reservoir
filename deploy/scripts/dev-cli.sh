#!/usr/bin/env bash
# Runs a `talent-reservoir` command inside the running local API container, e.g.
#   deploy/scripts/dev-cli.sh init-org --name "Example Org" --slug example --time-zone Europe/Berlin --phone-region DE
#   deploy/scripts/dev-cli.sh create-admin --org example --email admin@example.test
# On a server use the same command without the dev override:
#   docker compose exec api dotnet TalentReservoir.Api.dll <command> ...
set -euo pipefail
cd "$(dirname "$0")/.."
exec docker compose -f docker-compose.yml -f docker-compose.dev.yml exec -T api dotnet TalentReservoir.Api.dll "$@"
