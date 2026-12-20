#!/usr/bin/env bash
# Encrypted backup of the database and of the Data Protection keys (without the keys, MFA secrets in a restored
# database cannot be read). Keeps 14 days on the server. Set OFFSITE_TARGET in deploy/.env (for example an rsync/SSH
# target such as STRATO HiDrive) to also copy the files off the server.
set -euo pipefail
cd "$(dirname "$0")"
val() { grep -E "^$1=" .env | head -1 | cut -d= -f2-; }
PASSPHRASE=$(val BACKUP_PASSPHRASE); OFFSITE=$(val OFFSITE_TARGET || true)
[ -n "$PASSPHRASE" ] || { echo "BACKUP_PASSPHRASE is empty in deploy/.env"; exit 1; }
install -d -m 700 backups
ts=$(date -u +%Y%m%dT%H%M%SZ)
enc() { gpg --batch --yes --quiet --pinentry-mode loopback --symmetric --cipher-algo AES256 --passphrase-fd 3 -o "$1" 3<<<"$PASSPHRASE"; }
docker compose -f compose.yaml exec -T db pg_dump -U postgres -Fc boekhouding | enc "backups/db-$ts.dump.gpg"
docker compose -f compose.yaml exec -T app tar -C /keys -cf - . | enc "backups/keys-$ts.tar.gpg"
find backups -name '*.gpg' -mtime +14 -delete
if [ -n "$OFFSITE" ]; then rsync -a --delete backups/ "$OFFSITE"; fi
echo "backup $ts: $(du -h "backups/db-$ts.dump.gpg" | cut -f1)"
