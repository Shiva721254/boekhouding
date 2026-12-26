# Boekhouding: Dutch bookkeeping for sole traders and small BVs

.NET 10 API + PostgreSQL 16 + Vue 3 (Dutch UI). **Synthetic data only.** Do not connect real bank accounts or load real customer records without the owner's written authorization.

Design: [docs/ARCHITECTURE-v2.0.md](docs/ARCHITECTURE-v2.0.md) · Status and next steps: [HANDOVER.md](HANDOVER.md) · Rules for AI agents: [AGENTS.md](AGENTS.md) · Bank file formats (camt.053, MT940, CSV): [docs/BANK-CSV-FORMAT.md](docs/BANK-CSV-FORMAT.md)

## Prerequisites

- .NET SDK 10.0 (`dotnet --version`)
- Node.js 22+ (for the UI build and the browser tests)
- PostgreSQL 16, or Docker: `docker compose up -d`
- For the backup/restore test: `pg_dump` / `pg_restore` (`postgresql-client`) on the PATH

## Start from a clean checkout

```bash
docker compose up -d                       # PostgreSQL on 127.0.0.1:5432 (postgres/postgres)
# A new Docker volume gets both databases automatically (scripts/docker-initdb). For an existing volume, or your own PostgreSQL:
docker compose exec postgres createdb -U postgres boekhouding
docker compose exec postgres createdb -U postgres boekhouding_test

npm ci && npm run build:web                # builds web/dist, which the API serves

export ConnectionStrings__Default="Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=boekhouding"
export ASPNETCORE_ENVIRONMENT=Development
dotnet run --project src/Boekhouding.Api -- --migrate-only   # apply migrations (also runs automatically at startup)
dotnet run --project src/Boekhouding.Api -- --seed           # demo workspace (synthetic)
dotnet run --project src/Boekhouding.Api --urls http://127.0.0.1:5080
```

Accounts are by invitation only. The owner of a workspace invites bookkeepers and viewers on *Periodes en logboek → Toegang*. A new business owner is invited by the operator from the command line; the command prints a one-time link, valid for 7 days:

```bash
dotnet run --project src/Boekhouding.Api -- --invite-owner nieuwe-ondernemer@voorbeeld.test
```

Set `App__BaseUrl` (for example `http://127.0.0.1:5080`) to print the full link. For local experiments only, `Auth__OpenSignup=true` brings back the *Nieuw account* button.

### Windows (PowerShell)

**Quick setup:** paste this line in PowerShell. [`scripts/setup-windows.ps1`](scripts/setup-windows.ps1) installs what is missing, gets the code in `Desktop\boekhouding`, fills the demo database and copies the prompt for Google Antigravity to the clipboard. It is safe to run again.

```powershell
irm https://raw.githubusercontent.com/Shiva721254/boekhouding/develop/scripts/setup-windows.ps1 | iex
```

Or by hand:

Same steps; set environment variables with `$env:` instead of `export`:

```powershell
docker compose up -d
npm ci; npm run build:web
$env:ConnectionStrings__Default="Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=boekhouding"
$env:ASPNETCORE_ENVIRONMENT="Development"
dotnet run --project src/Boekhouding.Api -- --seed
dotnet run --project src/Boekhouding.Api --urls http://127.0.0.1:5080
```

### Deployment

See [docs/DEPLOY.md](docs/DEPLOY.md) (STRATO VPS, Docker Compose, backups).

### Production database role

Workspace requests run as the restricted PostgreSQL role `boekhouding_app` (row-level security, migration 011). Locally the app connects as `postgres`, which may switch to that role. In production, connect with a login role that is **not** a superuser, has **no** `BYPASSRLS` and is a member of `boekhouding_app`. Row-level security then applies to the login itself: before a workspace is chosen it sees no workspace rows. Sign-up, invitations, the seed and jobs choose their workspace with `Db.ScopeAsync` or `Db.ForWorkspace`. `deploy/initdb/01-roles.sh` creates exactly this role; CI runs the test suite as such a role (with `TEST_ADMIN_CONNECTION_STRING` for the tests' own checks behind the app).

### Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `3D000: database "boekhouding" does not exist` | The Docker volume was created before the init script existed. Run `docker compose exec postgres createdb -U postgres boekhouding` (and `boekhouding_test` for the tests). |
| `service "db" is not running` | The compose service is called `postgres`: use `docker compose exec postgres ...`. |
| `all predefined address pools have been fully subnetted` | Docker ran out of network ranges from old projects. Run `docker network prune`, then `docker compose up -d`. |
| Port 5432 already in use | Another PostgreSQL runs locally. Stop it, or change the port mapping in `docker-compose.yml` and the connection string. |

Open http://127.0.0.1:5080 and log in as **eigenaar@voorbeeld.test** / **demo-wachtwoord-2026**. The bookkeeper account is boekhouder@voorbeeld.test, with the same password. These demo credentials exist only in the seed.

For UI development with hot reload, run `npx vite web`. It proxies `/api` to port 5080.

Configuration keys (see `.env.example`): `ConnectionStrings:Default`, `Session:SecureCookie` (defaults to true outside Development), `Database:MigrateOnStartup`, `WebDist`.

## Demo workflow (the verified slice)

1. **Facturen → Nieuwe factuur.** Choose "Klant Testbedrijf B.V.", enter 10 × € 100,00 at 21% btw, then click *Concept opslaan* and *Factuur uitreiken*. The total is € 1.210,00 and the status is *openstaand*.
2. **Bank → CSV-bestand.** Upload `seed/bank-demo-2026-03.csv`, or a copy with today's date and your invoice number, then click *verwerken*.
3. On the € 484,00 row, click **Koppelen**. The suggestion explains why it matches. Click *Bevestig koppeling*. The invoice now shows € 726,00 open, status *deels betaald*.
4. On the invoice, enter a reason and click **Terugdraaien**. The open amount is € 1.210,00 again, the bank row is still there as *niet gekoppeld*, and **Periodes en logboek** shows every step.
5. **Rapporten:** trial balance, P&L, balance sheet, debtors ageing, VAT overview (concept), general ledger, and the accountant export.

## Tests

```bash
dotnet test tests/Boekhouding.Tests     # all API tests on real PostgreSQL (boekhouding_test; override with TEST_CONNECTION_STRING)
npm run typecheck:web
npm run test:e2e                         # Playwright: fresh seeded DB boekhouding_e2e on port 5199 (PW_CHANNEL=chromium if Chrome is absent)
npm run verify                           # all of the above
```

## Backup and recovery

```bash
pg_dump -h 127.0.0.1 -U postgres -Fc -f boekhouding-$(date +%F).dump boekhouding
createdb -h 127.0.0.1 -U postgres boekhouding_restore
pg_restore -h 127.0.0.1 -U postgres --no-owner -d boekhouding_restore boekhouding-YYYY-MM-DD.dump
```

`OperationsTests.Backup_and_restore_…` proves that a restored database reproduces every report, the PDF hash and every document hash, and that the append-only triggers survive the restore. Migrations only move forward. To recover from a bad migration, restore the last dump taken before the upgrade.
