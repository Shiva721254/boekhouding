#!/usr/bin/env bash
# Installs the daily encrypted backup (deploy/backup.sh) as a systemd timer at 02:30 server time. Run as root.
# Used by setup-server.sh and setup-shared.sh; safe to run again.
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run as root (sudo)."; exit 1; }
DIR=$(cd "$(dirname "$0")/.." && pwd)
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
echo "Backup timer active: daily at 02:30 (systemctl list-timers boekhouding-backup.timer)."
