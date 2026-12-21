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

# Preflight: Caddy needs ports 80 and 443. STRATO images can come with Plesk (or Apache/nginx), which already uses them.
if [ -d /usr/local/psa ]; then
  echo "Plesk is installed on this server (/usr/local/psa). It uses ports 80/443 and its own firewall."
  echo "Reinstall the VPS without Plesk (plain Ubuntu) in the STRATO customer panel, then run this script again."
  exit 1
fi
busy=$(ss -Hltnp '( sport = :80 or sport = :443 )' || true)
if [ -n "$busy" ]; then
  echo "Ports 80/443 are already in use. Stop or remove these programs first:"; echo "$busy"; exit 1
fi

export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get -y upgrade
apt-get install -y docker.io docker-compose-v2 git ufw unattended-upgrades fail2ban gnupg rsync curl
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
sleep 2
fail2ban-client status sshd >/dev/null 2>&1 && echo "fail2ban: sshd jail active" \
  || echo "WARNING: the fail2ban sshd jail is not active. Check: fail2ban-client status sshd; journalctl -u fail2ban"

# SSH: key-only login. Only switched on when root already has an SSH key, so this script cannot lock you out.
if grep -qsE '^(ssh-|ecdsa-|sk-)' /root/.ssh/authorized_keys; then
  cat > /etc/ssh/sshd_config.d/10-boekhouding.conf <<'CONF'
# Written by deploy/setup-server.sh: log in with an SSH key only.
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin prohibit-password
CONF
  sshd -t && systemctl reload ssh && echo "SSH: password login turned off (key only)."
else
  echo "WARNING: root has no SSH key in /root/.ssh/authorized_keys, so password login stays on."
  echo "         Add your key (ssh-copy-id root@<server>) and run this script again to switch to key-only login."
fi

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
echo "Done. Next: edit $DIR/deploy/.env, point the domain's DNS A records (@ and www) to this server, then:"
echo "  bash $DIR/deploy/check-dns.sh      # wait until it says 'DNS is ready'"
echo "  cd $DIR && docker compose -f deploy/compose.yaml up -d --build"
echo "Keep a copy of BACKUP_PASSPHRASE from deploy/.env in your password manager."
