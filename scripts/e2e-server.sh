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
# Both instances share one build; the lock keeps them from building at the same time.
flock /tmp/boekhouding-e2e-build.lock dotnet build -c Release -v q src/Boekhouding.Api >/dev/null
dotnet run -c Release --no-build --project src/Boekhouding.Api -- --seed
exec dotnet run -c Release --no-build --project src/Boekhouding.Api --urls "http://127.0.0.1:$E2E_PORT"
