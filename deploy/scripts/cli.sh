#!/usr/bin/env bash
# Runs a `talent-reservoir` command inside the running API container on a server, e.g.
#   deploy/scripts/cli.sh init-org --name "Example Org" --slug example --time-zone Europe/Berlin --phone-region DE
#   deploy/scripts/cli.sh create-admin --org example --email admin@example.org
#   deploy/scripts/cli.sh reindex
# For the local review stack use dev-cli.sh instead.
set -euo pipefail
cd "$(dirname "$0")/.."
exec docker compose exec -T api dotnet TalentReservoir.Api.dll "$@"
