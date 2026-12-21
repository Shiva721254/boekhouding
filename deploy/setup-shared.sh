#!/usr/bin/env bash
# One-time installation on a server that ALREADY runs other sites behind its own Caddy (for example the owner's STRATO
# VPS with the Shiva Computers websites). Run with sudo:
#   sudo bash setup-shared.sh
# Unlike setup-server.sh it changes NOTHING that the other sites depend on: no packages, no firewall (ufw), no SSH
# settings, no fail2ban, no ports. It only:
#   1. creates the Docker network boekhouding-edge (the one link between the existing Caddy and the app),
#   2. clones the app to /opt/boekhouding and writes deploy/.env with random passwords (shared-server mode),
#   3. installs the daily encrypted backup timer.
# It does not start the app and does not touch the existing Caddy: docs/DEPLOY.md "Shared server" says what to add there.
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run with sudo: sudo bash setup-shared.sh"; exit 1; }
REPO=${REPO:-https://github.com/Shiva721254/boekhouding.git}
BRANCH=${BRANCH:-main}
DIR=/opt/boekhouding
NET=boekhouding-edge
SUBNET=${EDGE_SUBNET:-10.89.0.0/24}

command -v docker >/dev/null && docker compose version >/dev/null 2>&1 \
  || { echo "Docker with the compose plugin is not installed. This script expects a server that already runs Docker."; exit 1; }
command -v git >/dev/null || { echo "git is not installed: apt-get install -y git"; exit 1; }
command -v gpg >/dev/null || { echo "gpg is not installed (needed for encrypted backups): apt-get install -y gnupg"; exit 1; }

# 1. Shared network. Its address range must not overlap any network that already exists on this server.
if docker network inspect "$NET" >/dev/null 2>&1; then
  echo "Network $NET exists: $(docker network inspect -f '{{range .IPAM.Config}}{{.Subnet}} {{end}}' "$NET")"
else
  existing=$(docker network inspect -f '{{range .IPAM.Config}}{{.Subnet}} {{end}}' $(docker network ls -q) 2>/dev/null | tr ' ' '\n' | grep -v '^$' || true)
  existing="$existing
$( { ip -o -4 addr show 2>/dev/null || true; } | awk '{print $4}')"
  if EXISTING="$existing" python3 -c '
import ipaddress, os, sys
new = ipaddress.ip_network(sys.argv[1], strict=False)
clash = [n for n in os.environ["EXISTING"].split() if ":" not in n and ipaddress.ip_network(n, strict=False).overlaps(new)]
print("\n".join(clash)); sys.exit(1 if clash else 0)' "$SUBNET"
  then
    docker network create --driver bridge --subnet "$SUBNET" --label boekhouding=edge "$NET" >/dev/null
    echo "Created network $NET ($SUBNET)."
  else
    echo "The range $SUBNET overlaps a network that exists already (listed above). Pick another one, for example:"
    echo "  sudo EDGE_SUBNET=10.90.0.0/24 bash setup-shared.sh   (and set the same EDGE_SUBNET in deploy/.env)"
    exit 1
  fi
fi

# 2. Code and settings.
if [ ! -d "$DIR/.git" ]; then git clone --branch "$BRANCH" "$REPO" "$DIR"; fi
install -d -m 700 "$DIR/deploy/backups"
if [ ! -f "$DIR/deploy/.env" ]; then
  umask 077
  sed -e "s|^POSTGRES_PASSWORD=.*|POSTGRES_PASSWORD=$(openssl rand -hex 24)|" \
      -e "s|^APP_DB_PASSWORD=.*|APP_DB_PASSWORD=$(openssl rand -hex 24)|" \
      -e "s|^BACKUP_PASSPHRASE=.*|BACKUP_PASSPHRASE=$(openssl rand -hex 24)|" \
      -e "s|^#COMPOSE_FILE=.*|COMPOSE_FILE=compose.yaml:compose.shared.yaml|" \
      -e "s|^#EDGE_SUBNET=.*|EDGE_SUBNET=$SUBNET|" \
      "$DIR/deploy/.env.example" > "$DIR/deploy/.env"
  echo "Created $DIR/deploy/.env (shared-server mode, random passwords). Set SMTP_PASSWORD and MAIL_REPLY_TO."
fi

# 3. Daily encrypted backup at 02:30.
bash "$DIR/deploy/install-backup-timer.sh"

caddy=$(docker ps --format '{{.Names}} {{.Image}}' | awk '$2 ~ /^caddy/ {print $1; exit}')
echo
echo "Done. Nothing is running yet, and the existing sites were not touched. Next (docs/DEPLOY.md, \"Shared server\"):"
echo "  1. Connect the existing Caddy${caddy:+ ($caddy)} to network $NET. On the Shiva Computers VPS: follow"
echo "     sites/vps-hosting/BOOKKEEPING-PREVIEW.md in the shivacomputers repo (do not also add the snippet)."
echo "     Elsewhere: add the site blocks from $DIR/deploy/shared/Caddyfile.snippet to its Caddyfile."
echo "  2. bash $DIR/deploy/check-dns.sh      # must say 'DNS is ready'"
echo "  3. cd $DIR/deploy && docker compose up -d --build"
echo "Keep a copy of BACKUP_PASSPHRASE from deploy/.env in your password manager."
