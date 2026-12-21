#!/usr/bin/env bash
# Updates the app to the newest code on the checked-out branch AND refreshes the base images (postgres:16, caddy:2,
# dotnet/aspnet:10.0), so their security fixes reach the server. Ubuntu's automatic updates do not touch images.
# Run as root on the server: bash /opt/boekhouding/deploy/update.sh   (at least monthly, and after every release)
set -euo pipefail
cd "$(dirname "$0")"
# docker compose reads COMPOSE_FILE from deploy/.env: compose.yaml alone (own server) or with compose.shared.yaml.
dc() { docker compose "$@"; }
echo "1/4 backup before the update"; bash backup.sh
echo "2/4 new code";                 git -C .. pull --ff-only
echo "3/4 newest base images";       dc pull --ignore-buildable; dc build --pull app
echo "4/4 restart changed services"; dc up -d
docker image prune -f >/dev/null
dc ps
