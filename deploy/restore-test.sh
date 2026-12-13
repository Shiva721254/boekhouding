#!/usr/bin/env bash
# Proves the newest backup can be restored: decrypts it into a temporary database next to the live one, compares row
# counts of the main tables, then drops the temporary database. The live database is not touched.
set -euo pipefail
cd "$(dirname "$0")"
PASSPHRASE=$(grep -E '^BACKUP_PASSPHRASE=' .env | cut -d= -f2-)
latest=$(ls -1 backups/db-*.dump.gpg | tail -1)
echo "restoring $latest"
dc() { docker compose -f compose.yaml exec -T db "$@"; }
dc psql -U postgres -qc "drop database if exists restore_test with (force)" -c "create database restore_test"
gpg --batch --quiet --pinentry-mode loopback --decrypt --passphrase-fd 3 "$latest" 3<<<"$PASSPHRASE" | dc pg_restore -U postgres --no-owner -d restore_test
q="select (select count(*) from workspace)||' '||(select count(*) from journal_entry)||' '||(select count(*) from journal_line)||' '||(select count(*) from sales_invoice)||' '||(select count(*) from app_user)"
live=$(dc psql -U postgres -d boekhouding -tAc "$q"); restored=$(dc psql -U postgres -d restore_test -tAc "$q")
dc psql -U postgres -qc "drop database restore_test with (force)"
echo "workspaces, entries, lines, invoices, users  live: $live  restored: $restored"
[ "$live" = "$restored" ] && echo "RESTORE OK" || { echo "RESTORE DIFFERS (expected if the app wrote data after the backup)"; exit 1; }
