#!/usr/bin/env bash
# One-time preparation of a fresh Ubuntu server (tested package names: Ubuntu 26.04). Run as root:
#   bash setup-server.sh
# It installs Docker, a firewall (only SSH, HTTP and HTTPS open), automatic security updates and fail2ban for SSH,
# clones the app to /opt/boekhouding and installs a daily encrypted backup. It does not start the app.
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run as root."; exit 1; }
REPO=${REPO:-https://github.com/Shiva721254/boekhouding.git}
BRANCH=${BRANCH:-main}
DIR=/opt/boekhouding

export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get -y upgrade
apt-get install -y docker.io docker-compose-v2 git ufw unattended-upgrades fail2ban gnupg rsync
systemctl enable --now docker

# Firewall: deny everything incoming except SSH, HTTP (redirects to HTTPS) and HTTPS (also HTTP/3 over UDP).
# Docker only publishes ports 80 and 443 (Caddy); the database port is never published.
ufw default deny incoming
ufw default allow outgoing
ufw allow OpenSSH
ufw allow 80/tcp
ufw allow 443/tcp
ufw allow 443/udp
ufw --force enable

# Security updates are installed automatically every day.
dpkg-reconfigure -f noninteractive unattended-upgrades
# fail2ban blocks addresses that keep guessing SSH passwords (default sshd jail).
systemctl enable --now fail2ban

if [ ! -d "$DIR/.git" ]; then git clone --branch "$BRANCH" "$REPO" "$DIR"; fi
install -d -m 700 "$DIR/deploy/backups"
if [ ! -f "$DIR/deploy/.env" ]; then
  umask 077
  sed -e "s|^POSTGRES_PASSWORD=.*|POSTGRES_PASSWORD=$(openssl rand -hex 24)|" \
      -e "s|^APP_DB_PASSWORD=.*|APP_DB_PASSWORD=$(openssl rand -hex 24)|" \
      -e "s|^BACKUP_PASSPHRASE=.*|BACKUP_PASSPHRASE=$(openssl rand -hex 24)|" \
      "$DIR/deploy/.env.example" > "$DIR/deploy/.env"
  echo "Created $DIR/deploy/.env with random passwords. Edit DOMAIN, ACME_EMAIL and the mail settings."
fi

# Daily backup at 02:30 server time.
cat > /etc/systemd/system/boekhouding-backup.service <<UNIT
[Unit]
Description=Boekhouding encrypted database backup
After=docker.service
[Service]
Type=oneshot
ExecStart=/usr/bin/bash $DIR/deploy/backup.sh
UNIT
cat > /etc/systemd/system/boekhouding-backup.timer <<UNIT
[Unit]
Description=Daily Boekhouding backup
[Timer]
OnCalendar=*-*-* 02:30:00
Persistent=true
[Install]
WantedBy=timers.target
UNIT
systemctl daemon-reload
systemctl enable --now boekhouding-backup.timer

echo
echo "Done. Next: edit $DIR/deploy/.env, point the domain's DNS A record to this server, then:"
echo "  cd $DIR && docker compose -f deploy/compose.yaml up -d --build"
echo "Keep a copy of BACKUP_PASSPHRASE from deploy/.env in your password manager."
