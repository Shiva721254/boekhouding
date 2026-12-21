#!/usr/bin/env bash
# Encrypted backup of the database and of the Data Protection keys (without the keys, MFA secrets in a restored
# database cannot be read). Keeps 14 days on the server. Set OFFSITE_TARGET in deploy/.env (for example an rsync/SSH
# target such as STRATO HiDrive) to also copy the files off the server. Set HEALTHCHECK_URL (for example a free
# healthchecks.io check) to be e-mailed when a backup fails or does not run.
set -Eeuo pipefail
cd "$(dirname "$0")"
val() { grep -E "^$1=" .env | head -1 | cut -d= -f2- || true; }
PASSPHRASE=$(val BACKUP_PASSPHRASE); OFFSITE=$(val OFFSITE_TARGET); PING=$(val HEALTHCHECK_URL)
ping_hc() { [ -z "$PING" ] || curl -fsS -m 10 --retry 3 -o /dev/null "$PING$1" || true; }
trap 'ping_hc /fail' ERR
[ -n "$PASSPHRASE" ] || { echo "BACKUP_PASSPHRASE is empty in deploy/.env"; ping_hc /fail; exit 1; }
install -d -m 700 backups
ts=$(date -u +%Y%m%dT%H%M%SZ)
enc() { gpg --batch --yes --quiet --pinentry-mode loopback --symmetric --cipher-algo AES256 --passphrase-fd 3 -o "$1" 3<<<"$PASSPHRASE"; }
# Written to .part first and renamed only when complete, so a failed run never leaves a file that looks like a backup.
rm -f backups/*.part
docker compose -f compose.yaml exec -T db pg_dump -U postgres -Fc boekhouding | enc "backups/db-$ts.dump.gpg.part"
docker compose -f compose.yaml exec -T app tar -C /keys -cf - . | enc "backups/keys-$ts.tar.gpg.part"
mv "backups/db-$ts.dump.gpg.part" "backups/db-$ts.dump.gpg"
mv "backups/keys-$ts.tar.gpg.part" "backups/keys-$ts.tar.gpg"
find backups -name '*.gpg' -mtime +14 -delete
# No --delete: if the files on this server are wiped (by mistake or by an attacker), the off-site copies stay.
# Old files on the target are cleaned up there (for example with HiDrive's own snapshots or retention).
if [ -n "$OFFSITE" ]; then rsync -a "backups/" "$OFFSITE"; fi
echo "backup $ts: $(du -h "backups/db-$ts.dump.gpg" | cut -f1)"
ping_hc ""
