# Feature history and defects found

What each feature does, why, and which migration and fixture belong to it. The current status is in [HANDOVER.md](../HANDOVER.md).
Test counts and "not deployed" remarks inside an item describe the day it was written.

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

## Overview of later pull requests (20 to 22 December 2026)

| PR | Feature | More |
|---|---|---|
| #19 | `main` and `develop` reunited; cost centres renumbered to migration 016 | below |
| #22 | Kostenplaats in the general ledger and accountant export | below |
| #23 | App login without `BYPASSRLS`, migration 017 | [DEPLOY.md](DEPLOY.md) |
| #24 | Change password while logged in; ends the other sessions | `ChangePasswordTests` |
| #25 | Owner resets a member's two-step login | `MemberMfaResetTests` |
| #26 | Logo on invoices, migration 018 | `LogoTests` |
| #28 | camt.053 and MT940 import | [BANK-CSV-FORMAT.md](BANK-CSV-FORMAT.md) |
| #29 | Import of open items from CSV | [OPENING-ITEMS-CSV-FORMAT.md](OPENING-ITEMS-CSV-FORMAT.md) |
| #30 | Match suggestions for bank lines | [BANK-MATCHING.md](BANK-MATCHING.md) |
| #32, #34 | Domain, e-mail settings and shared-server mode | [DEPLOY.md](DEPLOY.md) |
| #36, #40, #41, #42, #44 | Bank lines without an invoice, own accounts, Relaties, invoice e-mail, reminders | below |

## VAT return: rounding and marking as filed (27 December 2026)

The rules come from the published pages of the Belastingdienst, because the bookkeeper's answers were still open. The owner chose to build on them.

- **Rounding (PR #84).** Every box is added up over all rates and rounded once: due VAT and turnover down, deductible VAT up. Before, deductible VAT was rounded down and per VAT code. Code `Domain/VatReturn.cs`, fixture `vat-rounding.expected.json`.
- **Marking a return as filed.** Migration `030_vat_return.sql`, *Rapporten → Btw → Aangifte ingediend?*. Filing itself stays outside the app. The clearing entry is dated on the filing date, so a month that is already locked is no problem. The filed period is closed for VAT only, not for other entries: locking the months would block the year-end close, which posts on 31 December. The account numbers 1830 and 4990 are a choice, not an official rule. Fixture `vat-return.expected.json`.
- **Correcting filed VAT.** Migration `031_vat_correction.sql`. A late bill or a reversal in a filed period is booked on a later date and remembers what it corrects. Above € 1,000 the next return is blocked until the suppletie is marked. The limit is checked per filed return and for all together, because the official page does not say which one counts. Fixture `vat-correction.expected.json`.

## Purchases from abroad and reverse-charged VAT (27 December 2026)

A purchase bill can now be a service or goods from another EU country (box 4b), a service from outside the EU (4a) or reverse-charged in the Netherlands (2a). The supplier is owed the net amount; the VAT is booked as due and as deductible at once, so nothing is paid on balance. The landcode of the supplier must fit the choice. Not covered: goods from outside the EU (customs), foreign VAT charged by the supplier, other rates, Northern Ireland, and businesses that may not deduct all VAT. Migration `032_bill_supply_date.sql`, fixture `purchases-abroad.expected.json`.

## Business assets and depreciation (27 December 2026)

Tick *Dit is een bedrijfsmiddel* when booking a bill at *Inkoop*. The cost goes to 0200 instead of a cost account. *Bedrijfsmiddelen* books the depreciation of a year for all assets at once, in order of years; closing a year is refused while its depreciation is missing. Yearly amounts are differences of rounded totals, so they always add up to cost minus residual value. A sold or broken asset leaves the books and its book value becomes a cost. The bill is kept 7 years after the last entry on the asset. Migration 036. Fixture: `tests/fixtures/depreciation.expected.json`.

Assets bought before the administration started are entered at *Beginbalans* (29 December 2026, migration 041): cost and depreciation so far against 0990, and the rest is spread over the months that are left. Fixture: `tests/fixtures/opening-asset.expected.json`.

## Result of a closed year to equity (27 December 2026)

*Periodes en logboek → Jaarafsluiting* offers this for a closed year, for a sole trader only. On 1 January of the next year, 0900 and 0510 go to zero against 0500, so the balance sheet of 31 December still shows them apart. Reopening the year takes the entry back. It uses the balances up to 31 December, so earlier years that were never moved go along. Migration 035. Fixture: `tests/fixtures/result-to-equity.expected.json`.

## Warning for sales to consumers in other EU countries (1 January 2027)

Shiva Computers sells software and product keys. For digital sales to consumers in other EU countries, Dutch VAT applies only up to € 10,000 a year. The app now warns from € 8,000 and above the limit, when an invoice is issued and on the VAT return. It does not calculate foreign VAT. Rule: R-VAT-10 in [ARCHITECTURE](ARCHITECTURE-v2.0.md). Fixture: `eu-consumer-limit.expected.json`.

## Remove someone's details on request (1 January 2027)

The owner decided to have this before real use: someone who never received an invoice can ask to be removed, and until now the app only did that after 7 years. The page *Relaties* has a button *Gegevens verwijderen* per customer and supplier, for the owner only. A relation with an invoice, a purchase bill or an accepted quote stays. Quotes that were not accepted go along, because the person asked and nothing is booked on them; without a request they stay 7 years. Migration 043. Fixture: `party-erasure.expected.json`.

## KIA amounts for 2027 (1 January 2027)

The page *Bedrijfsmiddelen* now also knows the table of 2027, from the Staatscourant of 22 December 2026 (nr. 43889): an investment total above € 3,000 and up to € 404,428 gives an allowance. Fixture: `kia.expected.json`.

## The demo data and the tests follow the year (1 January 2027)

On 1 January 2027 four API tests and nineteen browser tests failed: the demo workspace had only the books of 2026, and the tests book on today. The app itself was right to refuse. The demo workspace now starts in the current year, and tests that need dates in the past add 2023 themselves (`e2e/year.ts`). The message about a missing year now says where to add it.

## Cash basis for VAT (30 December 2026)

The owner asked for the kasstelsel as a second option. It is off by default. With it, the VAT on an invoice waits on account 1815 and becomes due on the day of the payment, so the VAT report and the return work the same way for both. Rules and choices are in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1. Migration 042. Fixture: `tests/fixtures/cash-basis.expected.json`.

## KOR, the small business scheme (27 December 2026)

The owner sets the start date at *Periodes en logboek*, and later the first day with normal VAT. In between, sales have no VAT and the invoice mentions the exemption; the VAT on a bill is part of the cost. The invoice that takes the turnover of the calendar year over € 20.000 is refused, because it must already have VAT. VAT that the buyer calculates (a service from abroad) stays due and is not deducted. Not built: herziening, and services to businesses in other EU countries during the KOR. Migration 033. Fixture: `tests/fixtures/small-business-scheme.expected.json`.

## Reverse-charged sales and the ICP list (27 December 2026)

An invoice line can be reverse-charged in the Netherlands (box 1e) or be a service to a business in another EU country (box 3b). The invoice carries "btw verlegd" and the customer's VAT number. *Rapporten → Btw* shows the ICP list per VAT number; it comes from the same facts as box 3b, so the totals agree. The user checks the number on the VIES site; the app does not call it. No migration. Fixture `reverse-charge-sales.expected.json`.

## Kostenplaatsen (14 December 2026)

Migration `016_cost_centres.sql` (renumbered from 004 when main and develop were reunited; it adds row-level security to `cost_centre`), API `GET/POST /cost-centres`, `PATCH /cost-centres/{id}`, kostenplaats on invoice lines and bills, `GET /reports/profit-and-loss?costCentre=CODE` and `GET /reports/profit-and-loss-by-cost-centre`, UI in Instellingen, Facturen, Inkoop and Rapporten. Tests: 4 new xUnit tests + 1 Playwright test. Part of the plan to keep all Shiva Computers bookkeeping in this app (switch planned 1 April 2027). The general ledger report and the accountant export (`accountant-export-v2`) show the kostenplaats per line; the export also has `kostenplaatsen.csv` (result per kostenplaats).

## Bank lines without an invoice (21 December 2026)

Migration `019_bank_booking.sql`, API `POST /bank-bookings` and `POST /bank-bookings/{id}/reverse`, on the Bank page under *Koppelen → Zonder factuur boeken*. Before this, a bank fee could never leave 1090 Kruisposten, which also blocked the year-end close (`BANK_ITEMS_OPEN`). New account 1830 Btw-afdracht for VAT paid to or received from the Belastingdienst; existing workspaces get it from the migration. Rules in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1; fixture `bank-booking.expected.json`. For the bookkeeper to confirm: the use of 1830.

## Own ledger accounts (21 December 2026)

Migration `020_ledger_accounts.sql`, API `POST /accounts` and `PATCH /accounts/{id}`, card *Grootboekrekeningen* on *Periodes en logboek*. For example 0800 Lening bank or 9100 Rentebaten. Rules in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1; fixture `ledger-accounts.expected.json`. Renaming is possible through the API only.

## Editing customers and suppliers (22 December 2026)

Page *Relaties*: add and change customers and suppliers, including e-mail address, KVK number and payment term. No migration. Rules in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1; fixture `edit-party.expected.json`. Relations cannot be deleted or merged.

## Sending invoices by e-mail (22 December 2026)

Migration `021_invoice_email.sql`, API `POST /sales-invoices/{id}/email` and `PUT /invoice-reply-to`, button *E-mailen naar klant* on an issued invoice or credit note. The owner first sets the reply address on *Periodes en logboek*. Rules in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1; fixture `invoice-email.expected.json`. Tested with captured messages and `.eml` files only, not yet with a real mail server. "Sent" means accepted by our mail server: a bounce afterwards arrives in the sender mailbox and is not read by the app. The text of the message is fixed.

## Creditors report (27 December 2026)

*Rapporten → Crediteuren*, API `GET /reports/payables-ageing`: what is owed per supplier, per age and per bill on any date, rebuilt from posting dates and compared with account 1600. The accountant export has it as `openstaande_inkoop.csv` (schema `accountant-export-v3`). Fixture `payables-ageing.expected.json`. No migration.

## Payment reminders (22 December 2026)

Migration `022_payment_reminder.sql`, API `POST /sales-invoices/{id}/reminder`, button *Herinnering sturen* on an overdue invoice. Rules in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1; fixture `payment-reminder.expected.json`. Not built: collection costs, interest, a formal notice, automatic sending, and reminders for opening items (they have no PDF here).

## Closing the known gaps (27 December 2026)

- **QR code for two-step login.** Drawn in the browser with the `uqr` package (`web/src/components/AuthenticatorSteps.vue`), because the code holds the secret: it never goes to an outside service. The key and link remain for people who cannot scan. The browser test reads the code back with `jsqr`.
- **Reset or invitation link while logged in.** The app now explains it and offers *Uitloggen en doorgaan* or *Ingelogd blijven*. An invitation that no longer works has a way back to the login form.
- **Unused customers and suppliers.** The retention job erases them 7 years after the year of their last change, the same count as for the records (D-REC-1). A party on an existing draft is kept, also when all its older invoices are erased. Fixture `retention.expected.json`, `unusedParties`. No migration.
- **Dependabot.** `.github/dependabot.yml`: monthly update proposals into `develop`.

## Deleting a draft invoice (27 December 2026)

Button *Concept verwijderen* with a confirmation, API `DELETE /sales-invoices/{id}`. Rules in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1. No migration.

## Quotes (27 December 2026)

Page *Offertes*, chosen by the owner. Kept apart from the invoices (own tables, own number series), because a quote is not part of the books and must not touch the gapless invoice numbers. Valid for 30 days unless another date is chosen. Rules in [ARCHITECTURE](ARCHITECTURE-v2.0.md) §4.1. Migration 024, fixture `quote.expected.json`.

## Features 9 to 13 December 2026

- **Deployment to the STRATO VPS** (PR #17; D-HOST-1 decided 2026-12-13). `Dockerfile`, `deploy/compose.yaml` (app + PostgreSQL 16 + Caddy), `deploy/setup-server.sh`, encrypted daily `deploy/backup.sh` and `deploy/restore-test.sh`; guide in [docs/DEPLOY.md](DEPLOY.md). The app's database login is not a superuser (member of `boekhouding_app`; `BYPASSRLS` was removed in PR #23); CI now runs the test suite a second time as that role and builds the image.
- **Forgot password** (PR #16; owner decision 2026-12-12, review finding S-8). *Wachtwoord vergeten?* on the login page sends a one-time link (30 minutes, SHA-256 hash stored, a newer request replaces older links). The answer is the same for every address and mail is sent in the background, so nothing reveals whether an account exists; at most 3 mails per address and 20 requests per IP per 15 minutes. Resetting ends all sessions and clears the login lock; two-step login still applies afterwards. Links use `App:BaseUrl` (the Host header only in Development). Mail: SMTP via MailKit (`Mail:*`), `.eml` files in `Mail:PickupDirectory` for development, otherwise nothing is sent. Migration `015_password_reset.sql`. Fixture: `tests/fixtures/password-reset.expected.json`.
- **Invitation-only accounts** (PR #15; owner decision 2026-12-12, review finding S-7). Open sign-up is off (`Auth:OpenSignup`, default false). The owner invites a bookkeeper or viewer on *Periodes en logboek → Toegang*: an existing user is added at once, otherwise the owner gets a one-time link (7 days, only for that address, can be withdrawn). The operator invites a new business owner with `--invite-owner <email>`; accepting creates the user and the workspace. Only a SHA-256 hash of the token is stored and the token sits after `#` in the link, so it never reaches server logs. Workspace invitations are protected by RLS; the cleanup job deletes unused ones 30 days after expiry. Migration `014_invitations.sql`. Fixture: `tests/fixtures/invitations.expected.json`. Screenshot: `docs/evidence/13-uitnodiging.png`.
- **Security hardening** (PR #14). From the internal security review: enabling or resetting MFA ends the user's other sessions (a password-only session could otherwise become a full one); turning off MFA is rate-limited; CSP, HSTS (over HTTPS), Permissions-Policy and COOP headers; no `postgres/postgres` fallback outside Development; opt-in forwarded headers (`ReverseProxy:KnownProxies`); constant-time CSRF check. Fixture: `tests/fixtures/security.expected.json`; browser test `e2e/security-headers.spec.ts`.

- **Background job runner** (PR #10). A hosted service runs `pdf_retry` (creates invoice PDFs that failed at issue time, with backoff and at most 10 attempts) and `cleanup` (expired sessions, MFA challenges, old login counters, unfinished MFA set-ups, old job runs; never financial data). Each job holds a PostgreSQL advisory lock, so several app instances do not run it twice at once, and every run is logged in `job_run`. Settings `Jobs:*` (see `.env.example`); tests turn the runner off and call `Jobs.RunOnce`. Migration `012_background_jobs.sql` (the new `pdf_retry` table has RLS, and the RLS guard test now lists 21 tables). Also fixed: the web UI used the UTC date as "today", which is yesterday between 00:00 and 01:00/02:00 Dutch time; the browser tests caught it when run just after midnight.
- **Row-level security** (PR #9). A second wall between workspaces inside PostgreSQL. Every workspace request runs as the restricted role `boekhouding_app` with `app.workspace_id` set on the connection (`Db.ForWorkspace`); a `workspace_isolation` policy on all 20 tenant tables hides other workspaces' rows and refuses writes for them, even if a query forgets its `workspace_id` filter. Sign-up, login, migrations and the seed run unrestricted. Migration `011_row_level_security.sql`; the expected table list is in `tests/fixtures/row-level-security.expected.json`, and a test fails when a new tenant table has no policy. Production needs a non-superuser login role (see README).
- **Login rate limiting** (PR #8). 10 failed passwords per e-mail address (unknown addresses too, so nothing reveals whether an account exists), 100 per client IP, and 10 wrong MFA codes per user within 15 minutes lock that key for 15 minutes (429 *Te veel mislukte pogingen*). Counters are stored in PostgreSQL with hashed keys and checked before the password is hashed. Limits are configurable (`Auth:*`, see `.env.example`). Behind a reverse proxy, configure forwarded headers first. Migration `010_login_throttle.sql`. Fixture: `tests/fixtures/login-throttle.expected.json`.
- **Two-step login (MFA)** (PR #7). On the *Beveiliging* page a user sets up an authenticator app (TOTP, RFC 6238; the key is shown for manual entry plus an `otpauth://` link, no QR code yet), confirms with a first code and receives 10 single-use recovery codes. Login then asks for a code after the password (5 minutes, 5 attempts). Codes cannot be replayed. The secret is encrypted with ASP.NET Core Data Protection: set `DataProtection:KeysPath` to a persistent private folder in production. Disabling needs the password and a code. Optional per user at first; required for everyone since PR #12. Fixture: RFC 6238 vectors in `tests/fixtures/mfa-totp.expected.json`. Migration `009_mfa.sql`.
- **Year-end close** (PR #6). On *Periodes en logboek → Jaarafsluiting*: a preview of the closing entry, blockers and warnings, then the close. Revenue and expense accounts go to 0900 *Resultaat lopend boekjaar (afsluiting)* on 31 December, all periods of the year are locked and the next year is created if needed. The P&L report ignores the closing entry. Blocked while: the year has not ended, the previous year with entries is open, 1090 is not zero (unmatched bank rows), 0990 is not zero, or December is locked. Draft invoices dated in the year give a warning. Only the owner can reopen (reason required): the entry is reversed and the periods open again; a period of a closed year cannot be opened on its own. Migration `008_year_end_close.sql`. Fixture: `tests/fixtures/year-end-close.expected.json`.
- **Invoice deadline warning, R-INV-3** (PR #5). The law asks for the invoice by the 15th of the month after supply. Drafts show how many days are left (warning from 5 days) or that the deadline passed; the invoice list flags them. Issuing late is still allowed, because the obligation to invoice remains, but the response carries a warning and the audit log records the days late. `Today()` now uses the Dutch date instead of UTC. Fixture: `tests/fixtures/invoice-deadline.expected.json`. Screenshot: `docs/evidence/8-factuurtermijn.png`.
- **Opening open items** (PR #4). Open customer and supplier invoices from the old system are entered per item on the *Beginbalans* page. Each posts against 0990 *Tussenrekening beginbalans* (customer 1300 D / 0990 C, supplier 0990 D / 1600 C, no VAT, dated on the opening date). The regular opening balance then includes 0990 so the suspense account closes at € 0,00; 1300 and 1600 are refused in the opening balance itself. Items age and get paid like normal invoices, but cannot be credited and have no PDF. They use their own number series, so the gapless sales series is untouched. Fixture: `tests/fixtures/opening-items.expected.json`.

- **Supplier payments** (PR #1). An outgoing bank row is linked to purchase bills (1600 D / 1090 C), and a link can be reversed with a reason. Fixture: `tests/fixtures/bill-payment.expected.json`.
- **Refunds** (PR #3). A credit note on a paid invoice is allowed once the user confirms a refund. The invoice shows *te restitueren*, and an outgoing bank row is linked as the refund (1300 D / 1090 C), which can be reversed. Fixture: `tests/fixtures/refund.expected.json`. The new tests also exposed a connection leak (the data source was not disposed on shutdown), which is now fixed.
- **Partial credit notes** (PR #2). Credit whole lines or part of a quantity, several times. The closing credit note takes the VAT rounding remainder. A credit may not exceed the amount outstanding. Fixture: `tests/fixtures/partial-credit.expected.json`. The tests caught two bugs in the new code before the PR: line numbering on multi-line invoices, and the status after a partial credit.

