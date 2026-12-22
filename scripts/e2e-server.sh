#!/usr/bin/env bash
# Starts the API against a fresh, seeded, throw-away database for the browser tests.
# E2E_PORT, E2E_DB and E2E_MFA_REQUIRED select the instance: the main one (5199) runs with two-step login optional so
# the bookkeeping tests can log in with a password; a second one (5198) runs with it required (D-SEC-1).
set -euo pipefail
cd "$(dirname "$0")/.."
: "${PGHOST:=127.0.0.1}" "${PGPORT:=5432}" "${PGUSER:=postgres}" "${PGPASSWORD:=postgres}"
: "${E2E_PORT:=5199}" "${E2E_DB:=boekhouding_e2e}" "${E2E_MFA_REQUIRED:=false}"
export PGHOST PGPORT PGUSER PGPASSWORD
psql -q -d postgres -c "drop database if exists $E2E_DB with (force)" -c "create database $E2E_DB"
export ConnectionStrings__Default="Host=$PGHOST;Port=$PGPORT;Username=$PGUSER;Password=$PGPASSWORD;Database=$E2E_DB"
export Session__SecureCookie=false ASPNETCORE_ENVIRONMENT=Development Auth__MfaRequired=$E2E_MFA_REQUIRED
# Outgoing e-mail (forgot password) is written as .eml files here; the browser tests read the link from them.
export Mail__PickupDirectory="${E2E_MAIL_DIR:-$PWD/test-results/mail-$E2E_PORT}"
rm -rf "$Mail__PickupDirectory"
export Jobs__PollSeconds=1 # send queued invoice e-mails at once
# Playwright starts the web servers one after the other, so the second instance (E2E_SKIP_BUILD=1) reuses the first
# one's build instead of rebuilding the files that the running first instance was started from.
if [ "${E2E_SKIP_BUILD:-0}" != "1" ]; then dotnet build -c Release -v q src/Boekhouding.Api >/dev/null; fi
dotnet run -c Release --no-build --project src/Boekhouding.Api -- --seed
exec dotnet run -c Release --no-build --project src/Boekhouding.Api --urls "http://127.0.0.1:$E2E_PORT"
