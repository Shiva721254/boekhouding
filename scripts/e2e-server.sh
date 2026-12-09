#!/usr/bin/env bash
# Starts the API against a fresh, seeded, throw-away database for the browser tests.
set -euo pipefail
cd "$(dirname "$0")/.."
: "${PGHOST:=127.0.0.1}" "${PGPORT:=5432}" "${PGUSER:=postgres}" "${PGPASSWORD:=postgres}"
export PGHOST PGPORT PGUSER PGPASSWORD
DB=boekhouding_e2e
psql -q -d postgres -c "drop database if exists $DB with (force)" -c "create database $DB"
export ConnectionStrings__Default="Host=$PGHOST;Port=$PGPORT;Username=$PGUSER;Password=$PGPASSWORD;Database=$DB"
export Session__SecureCookie=false ASPNETCORE_ENVIRONMENT=Development
dotnet build -c Release -v q src/Boekhouding.Api >/dev/null
dotnet run -c Release --no-build --project src/Boekhouding.Api -- --seed
exec dotnet run -c Release --no-build --project src/Boekhouding.Api --urls http://127.0.0.1:5199
