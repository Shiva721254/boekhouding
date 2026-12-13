#!/bin/bash
# Runs once, when the database volume is first created.
# boekhouding_app: the restricted role every workspace request switches to (row-level security applies to it).
# boekhouding:     the app's login. Not a superuser. BYPASSRLS so sign-up, invitations, migrations and background jobs can
#                  write workspace rows before a workspace is chosen; workspace requests still run as boekhouding_app,
#                  where row-level security applies (RLS checks the current role after SET ROLE).
set -euo pipefail
psql -v ON_ERROR_STOP=1 --username postgres --set=pw="$APP_DB_PASSWORD" <<'SQL'
create role boekhouding_app nologin nosuperuser nobypassrls;
create role boekhouding login password :'pw' nosuperuser nocreatedb nocreaterole bypassrls;
grant boekhouding_app to boekhouding;
create database boekhouding owner boekhouding;
\connect boekhouding
alter schema public owner to boekhouding;
SQL
