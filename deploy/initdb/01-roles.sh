#!/bin/bash
# Runs once, when the database volume is first created.
# boekhouding_app: the restricted role every workspace request switches to (row-level security applies to it).
# boekhouding:     the app's login. Not a superuser and no BYPASSRLS: row-level security applies to it too. Without a
#                  workspace chosen it sees no workspace rows at all, so a code path that forgets to choose one fails
#                  closed. Sign-up, invitations, the seed and background jobs choose the workspace they work on
#                  (Db.ScopeAsync / Db.ForWorkspace); workspace requests switch to boekhouding_app.
#                  Backups (backup.sh) run as postgres, because pg_dump needs to see every workspace.
set -euo pipefail
psql -v ON_ERROR_STOP=1 --username postgres --set=pw="$APP_DB_PASSWORD" <<'SQL'
create role boekhouding_app nologin nosuperuser nobypassrls;
create role boekhouding login password :'pw' nosuperuser nocreatedb nocreaterole nobypassrls;
grant boekhouding_app to boekhouding;
create database boekhouding owner boekhouding;
\connect boekhouding
alter schema public owner to boekhouding;
SQL
