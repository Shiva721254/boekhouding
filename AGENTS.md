# AGENTS.md: rules for AI coding agents

Read by Google Antigravity (always on), Codex and other agents. People: start with [README.md](README.md).

**Read at the start of a task:** this file, then [HANDOVER.md](HANDOVER.md) (current status, what is next, what waits for the owner). Open other documents only when the task needs them (see the table below). When a document and the code disagree, the code wins: fix the document in the same pull request.

## The project in one paragraph

Dutch bookkeeping for sole traders and small BVs: sales invoices, purchase bills, bank import and matching, VAT overview, reports, year-end close. .NET 10 minimal API + Dapper, PostgreSQL 16, Vue 3 + TypeScript. Owner: Lamichhane (GitHub `Shiva721254`). **Synthetic data only**: no real customers, bank files or credentials until the owner authorizes milestone F.

## Working with the owner

- Chat, code, commits and documentation are in **English**. All text in the product is in **Dutch**, formal "u".
- The owner is a second-year IT student. Explain the concept first, then the specifics with an example. For manual steps, say exactly where to click, which window to use and what to paste, one step at a time. The STRATO control panel is in Dutch.
- Keep reports short: what changed, which checks you ran with their real results, the pull request link, what is open. Never claim a check you did not run.
- Work economically: inspect only what the task needs, run targeted tests while you iterate, do not redo finished work.

## Always ask the owner first

- Merging any pull request, and every release (`develop` to `main`).
- Any deployment, or any command on the server. The owner runs server commands; you write the steps.
- Real customer or bank data, spending money, new external services, rotating secrets.
- Deleting data or branches, force-push, `git reset --hard`, `git clean`, rebasing pushed work.
- Weakening a security control, an accounting rule or a test.

You may do these without asking: create a branch from `develop`, edit, test, commit, push that branch, open a pull request into `develop`.

**This repository is public.** Never commit passwords, tokens, `.env` files, the server's IP address, personal e-mail addresses, invitation or reset links, preview credentials, real invoices or bank files.

## Where things are

| Path | Contents |
|---|---|
| `src/Boekhouding.Api/Http/Api.cs` | All routes, session, CSRF and workspace filter |
| `src/Boekhouding.Api/Modules/` | One file per feature (Sales, Banking, Ledger, Jobs, InvoiceMail, ...) |
| `src/Boekhouding.Api/Domain/` | Pure rules without a database (Money, Vat, bank parsers, matching, PDF) |
| `src/Boekhouding.Api/Migrations/` | SQL migrations `NNN_name.sql` |
| `web/src/views/` | One Vue file per page |
| `tests/Boekhouding.Tests/`, `tests/fixtures/` | xUnit tests on a real PostgreSQL; expected results derived by hand |
| `e2e/` | Playwright tests on the Dutch UI |
| `deploy/` | Compose files, setup, update, backup and restore scripts |

| Read this | When you work on |
|---|---|
| [docs/ARCHITECTURE-v2.0.md](docs/ARCHITECTURE-v2.0.md) | Posting rules (§4.1), decisions and invariants (§5), open decisions (§9) |
| [CONTRIBUTING.md](CONTRIBUTING.md) | Branches, releases, pull request rules |
| [docs/SECURITY-REVIEW.md](docs/SECURITY-REVIEW.md) | Login, sessions, uploads, headers |
| [docs/BANK-CSV-FORMAT.md](docs/BANK-CSV-FORMAT.md), [docs/BANK-MATCHING.md](docs/BANK-MATCHING.md) | Bank import and suggestions |
| [docs/OPENING-ITEMS-CSV-FORMAT.md](docs/OPENING-ITEMS-CSV-FORMAT.md) | Importing open items from another package |
| [docs/DEPLOY.md](docs/DEPLOY.md) | Server, updates, rollback, backups, e-mail |
| [docs/BOOKKEEPER-REVIEW.md](docs/BOOKKEEPER-REVIEW.md) | Worked examples and the questions for the bookkeeper (Dutch) |
| [docs/HISTORY.md](docs/HISTORY.md) | Why an existing feature works the way it does |

## Rules that must not break

**Accounting**
1. Derive expected journal lines and balances by hand in `tests/fixtures/*.expected.json` **before** writing code. Never generate a fixture from the program's output.
2. Every ledger write goes through `Ledger.Post`. Entries balance. Posted data is never edited or deleted: a correction is a reversal with a reason.
3. Issued invoices are frozen snapshots with gapless numbers. Closed periods accept no postings.
4. Every financial command requires an `Idempotency-Key`.
5. Do not invent tax rules. Exempt, 0%, OSS and goods sold to other EU countries are blocked on purpose until a bookkeeper confirms them. The rules for KOR, reverse charge and EU services come from the Belastingdienst pages linked in ARCHITECTURE (R-VAT-4 to R-VAT-8); the owner decided on 27 December 2026 to build them. The cash basis (R-VAT-9) was added on the owner's decision of 30 December 2026.

**Security**
1. Every query on workspace data filters by `workspace_id` and runs through `Db.ForWorkspace` or `Db.ScopeAsync`. A new workspace table needs a row-level security policy in the same migration, plus its name in `tests/fixtures/row-level-security.expected.json`.
2. The production database login is not a superuser and has no `BYPASSRLS`. Do not add either.
3. Keep: two-step login for everyone, invitation-only accounts, login rate limits, CSRF header, CSP, hashed tokens.
4. SQL uses parameters only. No Entity Framework (decision D02).

**Migrations**
1. Forward only: add the next number, never edit an existing file. Keep each one safe for existing data, and expand-only where possible so the previous version still runs.
2. A data change on a table with row-level security silently touches no rows. CONTRIBUTING.md shows the safe pattern.
3. `OperationsTests.cs` contains the list of migrations: add yours there.

## Commands

Local setup is in [README.md](README.md) (Docker for PostgreSQL, .NET SDK 10, Node 22+).

```bash
dotnet test tests/Boekhouding.Tests --filter InvoiceEmailTests   # one test class while you iterate
dotnet test tests/Boekhouding.Tests                              # all API tests; needs database boekhouding_test
npm run typecheck:web
npm run build:web
npm run test:e2e                                                 # needs bash, psql and Chrome
```

- **Windows:** the browser tests start bash scripts, so run them in WSL, or let GitHub Actions run them on the pull request and say that you did not run them locally.
- The backup test needs `pg_dump` and `pg_restore` on the PATH.
- The browser tests rewrite screenshots in `docs/evidence/`. Do not commit those changes unless the screenshot is the point.
- CI runs the API tests twice, the second time as the restricted production database role. A test that passes only as `postgres` fails there.

## Workflow for each task

1. `git switch develop && git pull`, then `git switch -c feature/<short-name>`.
2. Write a short plan. For anything financial, write the fixture first.
3. Make the smallest complete change that follows the existing patterns. **One functionality per branch and per pull request**, with clear commits: split a task that adds two things.
4. Run targeted tests, then the full checks before the pull request.
5. Update HANDOVER.md, and ARCHITECTURE §4.1 if a posting rule changed, in the same pull request.
6. Open a pull request into `develop` using the template. Wait until the CI jobs `verify` and `image` are green before asking the owner to merge. Merge with **Create a merge commit**, never squash or rebase ([CONTRIBUTING.md](CONTRIBUTING.md#one-merge-per-functionality)).

## Server warnings

The test site `shivaboekhouding.nl` runs on a VPS that **also serves the owner's live websites** (repository `Shiva721254/shivacomputers`, private).

- Never run `deploy/setup-server.sh` there: it is for an empty server and changes the firewall and SSH.
- Never run plain `site-deploy main-web` there without the pin file `sources/main-web.env`: it would replace the live website with an older one.
- The shared Caddy belongs to the other repository. Do not also add `deploy/shared/Caddyfile.snippet` there.
- Never publish a port for the `db` service.
