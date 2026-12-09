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

## Test results (2026-12-09, local PostgreSQL 16, also from a fresh `git clone`)

- `dotnet test tests/Boekhouding.Tests`: **59 passed, 0 failed** (27 domain, 1 slice, 20 safety, 2 operations, 6 supplier payments, 3 credit notes)
- `npm run typecheck:web`: clean
- `npm run test:e2e`: **4 passed** (Chrome)
- GitHub Actions CI (`.github/workflows/ci.yml`): **green** on the first push (run 48416018433): .NET tests, UI typecheck and Playwright e2e.

## Defects found by tests and fixed

1. A Dutch amount `12.50` was read as 1 250. Ambiguous amounts are now rejected.
2. Concurrent retries with the same Idempotency-Key returned `ALLOCATION_EXCEEDS` instead of the replay. Fixed with an advisory lock per key.
3. The invoice status depended on the machine clock. Fixed with an `asOf` parameter.
4. Some HttpContext-only endpoints returned empty 200 responses (RequestDelegate binding). Fixed with the explicit `H()` wrapper.
5. An idempotent replay changed the JSON key order (`jsonb`). Fixed in migration `003` (`json`).
6. Npgsql 11 returns `DateOnly`, which broke date formatting. Fixed with central conversion in `Rows`.

## Known gaps (not built and not claimed)

- Refunds (a credit above the outstanding amount is refused until refunds are built). Opening open items. Year-end close.
- No warning yet for the invoice deadline (R-INV-3: send by the 15th of the next month).
- Retention and erasure jobs (D-REC-1). Background job runner. PostgreSQL RLS as a second isolation layer.
- ASP.NET Core Identity with MFA (D-SEC-1). Rate limiting on login.
- Invoice PDF has a single page (long invoices will overflow). No logo.
- Chart of accounts not yet mapped to RGS (D-COA-1). Whole-euro rounding on the VAT return not confirmed (D-VAT-3).
- Only our own CSV format is accepted. Real bank formats need fixtures.
- Pricing, hosting and subprocessors not decided (D-BIZ-1, D-HOST-1).

## External reviews

| Review | Status |
|---|---|
| Bookkeeper sign-off on `tests/fixtures/slice.expected.json` and the posting rules (§4.1) | **Not done.** Required before milestone F. |
| Independent AI or peer derivation of the fixtures | **Not done.** Give the reviewer only Architecture v2.0 §3, §4.1, the scenario and the fixture inputs. Ask them to derive the results *before* reading the code. |
| Security review | **Not done** |

## Branching

The repository uses `main` (released), `develop` (integration) and `feature/*` branches. See [CONTRIBUTING.md](CONTRIBUTING.md).

## Recent features (each merged into `develop` through a PR)

- **Supplier payments** (PR #1). An outgoing bank row is linked to purchase bills (1600 D / 1090 C), and a link can be reversed with a reason. Fixture: `tests/fixtures/bill-payment.expected.json`.
- **Partial credit notes** (PR #2). Credit whole lines or part of a quantity, several times. The closing credit note takes the VAT rounding remainder. A credit may not exceed the amount outstanding. Fixture: `tests/fixtures/partial-credit.expected.json`. The tests caught two bugs in the new code before the PR: line numbering on multi-line invoices, and the status after a partial credit.

## Next task

**Refunds** (milestone E). When a customer has already paid and is then credited, the money must be paid back. That needs an outgoing bank row linked to the credit note (1300 D / 1090 C). After refunds, the open items (opening balance) import.

## Known gaps (not built and not claimed)

- Refunds (a credit above the outstanding amount is refused until refunds are built). Opening open items. Year-end close.
- No warning yet for the invoice deadline (R-INV-3: send by the 15th of the next month).
- Retention and erasure jobs (D-REC-1). Background job runner. PostgreSQL RLS as a second isolation layer.
- ASP.NET Core Identity with MFA (D-SEC-1). Rate limiting on login.
- Invoice PDF has a single page (long invoices will overflow). No logo.
- Chart of accounts not yet mapped to RGS (D-COA-1). Whole-euro rounding on the VAT return not confirmed (D-VAT-3).
- Only our own CSV format is accepted. Real bank formats need fixtures.
- Pricing, hosting and subprocessors not decided (D-BIZ-1, D-HOST-1).

## External reviews

| Review | Status |
|---|---|
| Bookkeeper sign-off on `tests/fixtures/slice.expected.json` and the posting rules (§4.1) | **Not done.** Required before milestone F. |
| Independent AI or peer derivation of the fixtures | **Not done.** Give the reviewer only Architecture v2.0 §3, §4.1, the scenario and the fixture inputs. Ask them to derive the results *before* reading the code. |
| Security review | **Not done** |

## Branching

The repository uses `main` (released), `develop` (integration) and `feature/*` branches. See [CONTRIBUTING.md](CONTRIBUTING.md).

## Supplier payments (milestone E, item 1), on `feature/supplier-payments`

- An outgoing bank row is allocated to one or more purchase bills: 1600 D / 1090 C. A reversal posts 1090 D / 1600 C. Lock order, idempotency and reasons work the same way as for receipts.
- Hand-derived fixture: `tests/fixtures/bill-payment.expected.json` (€121 bill, €50 + €71 payments, then the €71 reversed).
- Migration `004_bill_payment.sql` also adds the guard triggers that were missing on `allocation`. Before this, an allocation row could be edited with raw SQL.
- Tests: 6 new xUnit tests (56 in total) and 1 new browser test (3 in total). All pass.

## Next task

**Partial credit notes** (milestone E). Credit selected lines or a part of an amount, linked to the original invoice. The open amount and the VAT must reconcile. Write the fixture first.

## Owner actions needed

- Optional: protect `main` on GitHub and require the `ci` check before merging.
- Arrange a bookkeeper review of the fixtures and posting rules.
- Decide D-COA-1 and D-VAT-3 together with the bookkeeper.
