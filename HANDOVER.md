# Handover

| | |
|---|---|
| Date | 2026-12-09 |
| Branch / commit | `main` on https://github.com/Shiva721254/boekhouding |
| Stack | .NET 10 + PostgreSQL 16 + Vue 3, as in Architecture v1.0 D01 (confirmed by the owner) |
| Data | Synthetic only. No real customers, banks or credentials. |

## Status

Milestones **A–D are built and verified**. The agreed slice passes end to end in the API tests and in a real browser:

| Step | Expected (hand-derived fixture) | Verified |
|---|---|---|
| Issue invoice 10 × €100 + 21% | 1300 D 1 210 / 8000 C 1 000 / 1810 C 210, status *openstaand* | xUnit + Playwright |
| Import €484 receipt | 1000 D 484 / 1090 C 484 | xUnit + Playwright |
| Allocate | 1090 D 484 / 1300 C 484; outstanding **€726**, *deels betaald*, clearing 0 | xUnit + Playwright |
| Reverse (with reason) | 1300 D 484 / 1090 C 484; outstanding **€1 210**, bank row kept, item *niet gekoppeld*, audit `allocation.reversed` | xUnit + Playwright |
| Reports, March | trial balance 2 783 / 2 783; VAT 1a 1 000/210, 5b 100/21, net 189; P&L 1 000 − 100 = 900 | xUnit |

Screenshots: `docs/evidence/1-na-koppeling-726.png`, `2-na-terugdraaien-1210.png`, `3-bankregel-behouden.png`.

## Test results (2026-12-12, local PostgreSQL 16)

- `dotnet test tests/Boekhouding.Tests`: **110 passed, 0 failed** (5 password reset, 5 invitations, 5 security hardening, 27 domain, 1 slice, 20 safety, 2 operations, 6 supplier payments, 3 credit notes, 3 refunds, 2 opening items, 5 invoice deadline, 2 year-end close, 4 MFA, 3 login rate limiting, 3 row-level security, 5 background jobs, 3 retention, 2 mandatory MFA, 4 invoice PDF)
- `npm run typecheck:web`: clean
- `npm run test:e2e`: **16 passed** (Chrome; a second server on port 5198 with its own database runs with two-step login required)
- GitHub Actions CI (`.github/workflows/ci.yml`): **green** on the first push (run 48416018433): .NET tests, UI typecheck and Playwright e2e.

## Defects found by tests and fixed

1. A Dutch amount `12.50` was read as 1 250. Ambiguous amounts are now rejected.
2. Concurrent retries with the same Idempotency-Key returned `ALLOCATION_EXCEEDS` instead of the replay. Fixed with an advisory lock per key.
3. The invoice status depended on the machine clock. Fixed with an `asOf` parameter.
4. Some HttpContext-only endpoints returned empty 200 responses (RequestDelegate binding). Fixed with the explicit `H()` wrapper.
5. An idempotent replay changed the JSON key order (`jsonb`). Fixed in migration `003` (`json`).
6. Npgsql 11 returns `DateOnly`, which broke date formatting. Fixed with central conversion in `Rows`.
7. The UI used the UTC date as "today", so just after midnight Dutch time the dashboard used yesterday. It now uses Europe/Amsterdam.
8. A bank CSV picked before the bank account list had loaded gave "Er ging iets mis." and no preview (seen once in CI). The import now waits for the list; an e2e test slows the list down on purpose to cover it.
9. The invoice PDF stopped at the bottom of page 1: on a long invoice the later lines **and the total** were silently left out, and long descriptions ran past the right edge. The PDF now continues on as many pages as needed (page numbers, "(vervolg)" header) and wraps long lines; checked with poppler and pypdf on a 200-line invoice.

## Kostenplaatsen (14 December 2026)

Migration `016_cost_centres.sql` (renumbered from 004 when main and develop were reunited; it adds row-level security to `cost_centre`), API `GET/POST /cost-centres`, `PATCH /cost-centres/{id}`, kostenplaats on invoice lines and bills, `GET /reports/profit-and-loss?costCentre=CODE` and `GET /reports/profit-and-loss-by-cost-centre`, UI in Instellingen, Facturen, Inkoop and Rapporten. Tests: 4 new xUnit tests + 1 Playwright test. Part of the plan to keep all Shiva Computers bookkeeping in this app (switch planned 1 April 2027). The general ledger report and the accountant export (`accountant-export-v2`) show the kostenplaats per line; the export also has `kostenplaatsen.csv` (result per kostenplaats).

## Bank lines without an invoice (21 December 2026)

Migration `019_bank_booking.sql`, API `POST /bank-bookings` and `POST /bank-bookings/{id}/reverse`, on the Bank page under *Koppelen → Zonder factuur boeken*. Before this, a bank fee could never leave 1090 Kruisposten, which also blocked the year-end close (`BANK_ITEMS_OPEN`). New account 1830 Btw-afdracht for VAT paid to or received from the Belastingdienst; existing workspaces get it from the migration. Rules in ARCHITECTURE §4.1; fixture `bank-booking.expected.json`. For the bookkeeper to confirm: the use of 1830.

## Own ledger accounts (21 December 2026)

Migration `020_ledger_accounts.sql`, API `POST /accounts` and `PATCH /accounts/{id}`, card *Grootboekrekeningen* on *Periodes en logboek*. For example 0800 Lening bank or 9100 Rentebaten. Rules in ARCHITECTURE §4.1; fixture `ledger-accounts.expected.json`. Renaming is possible through the API only.

## Editing customers and suppliers (22 December 2026)

Page *Relaties*: add and change customers and suppliers, including e-mail address, KVK number and payment term. No migration. Rules in ARCHITECTURE §4.1; fixture `edit-party.expected.json`. Relations cannot be deleted or merged.

## Sending invoices by e-mail (22 December 2026)

Migration `021_invoice_email.sql`, API `POST /sales-invoices/{id}/email` and `PUT /invoice-reply-to`, button *E-mailen naar klant* on an issued invoice or credit note. The owner first sets the reply address on *Periodes en logboek*. Rules in ARCHITECTURE §4.1; fixture `invoice-email.expected.json`. Tested with captured messages and `.eml` files only, not yet with a real mail server. "Sent" means accepted by our mail server: a bounce afterwards arrives in the sender mailbox and is not read by the app. The text of the message is fixed.

## Payment reminders (22 December 2026)

Migration `022_payment_reminder.sql`, API `POST /sales-invoices/{id}/reminder`, button *Herinnering sturen* on an overdue invoice. Rules in ARCHITECTURE §4.1; fixture `payment-reminder.expected.json`. Not built: collection costs, interest, a formal notice, automatic sending, and reminders for opening items (they have no PDF here).

## Known gaps (not built and not claimed)

- Profit appropriation (moving 0900 into equity or reserves after the year), depreciation and accruals.
- Two-step login is required for everyone (D-SEC-1). The owner can reset a member's two-step login (Periodes en logboek → Toegang, with a reason in the audit log), but only for a member of that workspace alone; a person with access to several workspaces, or an owner, still needs a database action by an administrator.
- Retention: which accounts hold data on real estate (10 years) is marked by the owner; a bookkeeper should confirm. OSS/IOSS (also 10 years) is blocked in the product, so it has no retention rule yet. Customers or suppliers that never had an invoice or bill are not erased by the retention job (that is a separate privacy feature).
- A reset or invitation link opened while someone is logged in shows the app instead (log out first). No SMTP provider chosen yet (needed for password reset in production).
- Chart of accounts not yet mapped to RGS (D-COA-1). Whole-euro rounding on the VAT return not confirmed (D-VAT-3).
- Bank match suggestions (docs/BANK-MATCHING.md): invoice number, amount, earlier IBAN and name are scored; partial and combined payments are proposed; nothing is booked without the user confirming. Not yet tried on a real bank export.
- Bank files: camt.053 and MT940 are read next to our CSV template (docs/BANK-CSV-FORMAT.md). Tested with synthetic fixtures only: import one real export per bank in a test workspace before relying on it. No live bank connection (PSD2, D-BANK-1).
- Pricing, hosting and subprocessors not decided (D-BIZ-1, D-HOST-1). Hosting decided 2026-12-13: the owner's STRATO VPS (docs/DEPLOY.md).
- Production database role: `deploy/initdb/01-roles.sh` creates a login role without superuser and without `BYPASSRLS` (since 2026-12-21; review finding 10 on PR #17). Sign-up, invitations, seed and jobs choose their workspace themselves; checked by running the whole suite as such a role.
- Not set up yet: off-site backups (`OFFSITE_TARGET`), SMTP provider, a domain name for the server.

## External reviews

| Review | Status |
|---|---|
| Bookkeeper sign-off on `tests/fixtures/slice.expected.json` and the posting rules (§4.1) | **Not done.** Required before milestone F. |
| Independent AI or peer derivation of the fixtures | **Not done.** Give the reviewer only Architecture v2.0 §3, §4.1, the scenario and the fixture inputs. Ask them to derive the results *before* reading the code. |
| Security review | **Internal review done 2026-12-12** ([docs/SECURITY-REVIEW.md](docs/SECURITY-REVIEW.md)): 6 findings fixed, 2 open (sign-up policy, account recovery). An independent review by a person is still needed before milestone F. |

## Branching

The repository uses `main` (released), `develop` (integration) and `feature/*` branches. See [CONTRIBUTING.md](CONTRIBUTING.md).

## Recent features (each merged into `develop` through a PR)

- **Deployment to the STRATO VPS** (feature/deploy-vps, PR pending; D-HOST-1 decided 2026-12-13). `Dockerfile`, `deploy/compose.yaml` (app + PostgreSQL 16 + Caddy), `deploy/setup-server.sh`, encrypted daily `deploy/backup.sh` and `deploy/restore-test.sh`; guide in [docs/DEPLOY.md](docs/DEPLOY.md). The app's database login is not a superuser (`BYPASSRLS`, member of `boekhouding_app`); CI now runs the test suite a second time as that role and builds the image. Nothing deployed yet.
- **Forgot password** (PR #16; owner decision 2026-12-12, review finding S-8). *Wachtwoord vergeten?* on the login page sends a one-time link (30 minutes, SHA-256 hash stored, a newer request replaces older links). The answer is the same for every address and mail is sent in the background, so nothing reveals whether an account exists; at most 3 mails per address and 20 requests per IP per 15 minutes. Resetting ends all sessions and clears the login lock; two-step login still applies afterwards. Links use `App:BaseUrl` (the Host header only in Development). Mail: SMTP via MailKit (`Mail:*`), `.eml` files in `Mail:PickupDirectory` for development, otherwise nothing is sent. Migration `015_password_reset.sql`. Fixture: `tests/fixtures/password-reset.expected.json`.
- **Invitation-only accounts** (PR #15; owner decision 2026-12-12, review finding S-7). Open sign-up is off (`Auth:OpenSignup`, default false). The owner invites a bookkeeper or viewer on *Periodes en logboek → Toegang*: an existing user is added at once, otherwise the owner gets a one-time link (7 days, only for that address, can be withdrawn). The operator invites a new business owner with `--invite-owner <email>`; accepting creates the user and the workspace. Only a SHA-256 hash of the token is stored and the token sits after `#` in the link, so it never reaches server logs. Workspace invitations are protected by RLS; the cleanup job deletes unused ones 30 days after expiry. Migration `014_invitations.sql`. Fixture: `tests/fixtures/invitations.expected.json`. Screenshot: `docs/evidence/13-uitnodiging.png`.
- **Security hardening** (PR #14). From the internal security review: enabling or resetting MFA ends the user's other sessions (a password-only session could otherwise become a full one); turning off MFA is rate-limited; CSP, HSTS (over HTTPS), Permissions-Policy and COOP headers; no `postgres/postgres` fallback outside Development; opt-in forwarded headers (`ReverseProxy:KnownProxies`); constant-time CSRF check. Fixture: `tests/fixtures/security.expected.json`; browser test `e2e/security-headers.spec.ts`.

- **Background job runner** (this branch, PR pending). A hosted service runs `pdf_retry` (creates invoice PDFs that failed at issue time, with backoff and at most 10 attempts) and `cleanup` (expired sessions, MFA challenges, old login counters, unfinished MFA set-ups, old job runs; never financial data). Each job holds a PostgreSQL advisory lock, so several app instances do not run it twice at once, and every run is logged in `job_run`. Settings `Jobs:*` (see `.env.example`); tests turn the runner off and call `Jobs.RunOnce`. Migration `012_background_jobs.sql` (the new `pdf_retry` table has RLS, and the RLS guard test now lists 21 tables). Also fixed: the web UI used the UTC date as "today", which is yesterday between 00:00 and 01:00/02:00 Dutch time; the browser tests caught it when run just after midnight.
- **Row-level security** (PR #9). A second wall between workspaces inside PostgreSQL. Every workspace request runs as the restricted role `boekhouding_app` with `app.workspace_id` set on the connection (`Db.ForWorkspace`); a `workspace_isolation` policy on all 20 tenant tables hides other workspaces' rows and refuses writes for them, even if a query forgets its `workspace_id` filter. Sign-up, login, migrations and the seed run unrestricted. Migration `011_row_level_security.sql`; the expected table list is in `tests/fixtures/row-level-security.expected.json`, and a test fails when a new tenant table has no policy. Production needs a non-superuser login role (see README).
- **Login rate limiting** (PR #8). 10 failed passwords per e-mail address (unknown addresses too, so nothing reveals whether an account exists), 100 per client IP, and 10 wrong MFA codes per user within 15 minutes lock that key for 15 minutes (429 *Te veel mislukte pogingen*). Counters are stored in PostgreSQL with hashed keys and checked before the password is hashed. Limits are configurable (`Auth:*`, see `.env.example`). Behind a reverse proxy, configure forwarded headers first. Migration `010_login_throttle.sql`. Fixture: `tests/fixtures/login-throttle.expected.json`.
- **Two-step login (MFA)** (PR #7). On the *Beveiliging* page a user sets up an authenticator app (TOTP, RFC 6238; the key is shown for manual entry plus an `otpauth://` link, no QR code yet), confirms with a first code and receives 10 single-use recovery codes. Login then asks for a code after the password (5 minutes, 5 attempts). Codes cannot be replayed. The secret is encrypted with ASP.NET Core Data Protection: set `DataProtection:KeysPath` to a persistent private folder in production. Disabling needs the password and a code. Optional per user for now. Fixture: RFC 6238 vectors in `tests/fixtures/mfa-totp.expected.json`. Migration `009_mfa.sql`.
- **Year-end close** (PR #6). On *Periodes en logboek → Jaarafsluiting*: a preview of the closing entry, blockers and warnings, then the close. Revenue and expense accounts go to 0900 *Resultaat lopend boekjaar (afsluiting)* on 31 December, all periods of the year are locked and the next year is created if needed. The P&L report ignores the closing entry. Blocked while: the year has not ended, the previous year with entries is open, 1090 is not zero (unmatched bank rows), 0990 is not zero, or December is locked. Draft invoices dated in the year give a warning. Only the owner can reopen (reason required): the entry is reversed and the periods open again; a period of a closed year cannot be opened on its own. Migration `008_year_end_close.sql`. Fixture: `tests/fixtures/year-end-close.expected.json`.
- **Invoice deadline warning, R-INV-3** (PR #5). The law asks for the invoice by the 15th of the month after supply. Drafts show how many days are left (warning from 5 days) or that the deadline passed; the invoice list flags them. Issuing late is still allowed, because the obligation to invoice remains, but the response carries a warning and the audit log records the days late. `Today()` now uses the Dutch date instead of UTC. Fixture: `tests/fixtures/invoice-deadline.expected.json`. Screenshot: `docs/evidence/8-factuurtermijn.png`.
- **Opening open items** (PR #4). Open customer and supplier invoices from the old system are entered per item on the *Beginbalans* page. Each posts against 0990 *Tussenrekening beginbalans* (customer 1300 D / 0990 C, supplier 0990 D / 1600 C, no VAT, dated on the opening date). The regular opening balance then includes 0990 so the suspense account closes at € 0,00; 1300 and 1600 are refused in the opening balance itself. Items age and get paid like normal invoices, but cannot be credited and have no PDF. They use their own number series, so the gapless sales series is untouched. Fixture: `tests/fixtures/opening-items.expected.json`.

- **Supplier payments** (PR #1). An outgoing bank row is linked to purchase bills (1600 D / 1090 C), and a link can be reversed with a reason. Fixture: `tests/fixtures/bill-payment.expected.json`.
- **Refunds** (PR #3). A credit note on a paid invoice is allowed once the user confirms a refund. The invoice shows *te restitueren*, and an outgoing bank row is linked as the refund (1300 D / 1090 C), which can be reversed. Fixture: `tests/fixtures/refund.expected.json`. The new tests also exposed a connection leak (the data source was not disposed on shutdown), which is now fixed.
- **Partial credit notes** (PR #2). Credit whole lines or part of a quantity, several times. The closing credit note takes the VAT rounding remainder. A credit may not exceed the amount outstanding. Fixture: `tests/fixtures/partial-credit.expected.json`. The tests caught two bugs in the new code before the PR: line numbering on multi-line invoices, and the status after a partial credit.

## Next task

All milestone E items are done, including retention (D-REC-1, decided 2026-12-11: 7 years, 10 for real estate, then automatic erasure of personal data and content; amounts stay). Two-step login is mandatory for everyone (D-SEC-1, decided 2026-12-12): set up at first login. No owner decisions block milestone F (first real users) any more. A bookkeeper should review the fixtures and posting rules, and a deployment target has to be chosen (with forwarded headers and a non-superuser database role).

## Owner actions needed

- Optional: protect `main` and `develop` on GitHub and require the `verify` check before merging (see CONTRIBUTING.md).
- Arrange a bookkeeper review of the fixtures and posting rules.
- Decide D-COA-1 and D-VAT-3 together with the bookkeeper.
