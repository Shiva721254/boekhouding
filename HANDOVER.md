# Handover

Current status and next steps. Rules for AI agents are in [AGENTS.md](AGENTS.md); what each feature does and why is in [docs/HISTORY.md](docs/HISTORY.md).

| | |
|---|---|
| Updated | 26 December 2026 |
| Repository | https://github.com/Shiva721254/boekhouding (public) |
| Stack | .NET 10, PostgreSQL 16, Vue 3 |
| Data | Synthetic only. No real customers, banks or credentials. |
| Latest migration | `022_payment_reminder.sql`; the next one is 023 |

Check the live state before you rely on this page: `git fetch`, `git log origin/main..origin/develop --oneline`, and the open pull requests on GitHub.

## Status

Milestones A to E are built. Milestone F (first real users) waits for the owner and a bookkeeper.

| Where | Version |
|---|---|
| `main` | Release PR #43 (`36fae7d`, 22 December 2026): everything up to e-mailing invoices, migration 021 |
| `develop` | `main` plus payment reminders (PR #44, migration 022), save confirmations that stay in view (PR #45) and this documentation |
| Test site `shivaboekhouding.nl` | `36fae7d`, updated 22 December 2026. Behind a preview password, on the owner's shared STRATO VPS, synthetic data only. A backup and restore test on that server succeeded. |

## Next steps

**1. Next small release (needs the owner's OK)**

1. Open a release pull request `develop` to `main` and wait for green CI.
2. After the owner merges it, the owner updates the test site: [docs/DEPLOY.md, "Test site: update, check and go back"](docs/DEPLOY.md#test-site-update-check-and-go-back). Migration 022 is applied at start-up.

**2. Owner actions**

| Action | Why |
|---|---|
| Send the first real invoice e-mail to your own address from the test site | E-mail was tested with captured messages only, never with the real STRATO mail server. Steps: [docs/DEPLOY.md](docs/DEPLOY.md#first-real-e-mail-test) |
| Confirm that login with two-step login works on the test site | The account exists; not yet confirmed |
| Get the bookkeeper's answers | See the next table |
| Import one real bank export per bank, in a test workspace, **after** deciding that this is allowed | camt.053 and MT940 were tested with synthetic files only |
| Protect `main` and `develop` on GitHub, requiring the `verify` and `image` checks | Neither branch is protected now |
| Delete merged branches on GitHub | Many old `feature/*` and `claude/*` branches remain; everything in them is merged |

**3. Questions for the bookkeeper**

The review pack with worked examples is [docs/BOOKKEEPER-REVIEW.md](docs/BOOKKEEPER-REVIEW.md) (Dutch, sent by the owner on 12 December 2026). No answers have been recorded yet.

| # | Question | What waits for it |
|---|---|---|
| V1 | Year result to 0900, or straight to 0500? | Profit appropriation |
| V2 | Whole-euro rounding on the VAT return (D-VAT-3) | Filing any return; clearing 1810/1820 against 1830 |
| V3, V4 | Retention of 7 and 10 years, and what counts as real estate | Confirmation of the built rules |
| V5 | The last credit note takes the VAT rounding difference | Confirmation |
| V6 | Opening items without VAT through 0990 | Confirmation |
| New | Use of account 1830 Btw-afdracht for VAT paid or received (added after the pack was sent) | Confirmation |
| New | Number ranges for own ledger accounts: balance sheet 0 to 3, expenses 4 to 7 and 9, other income 9 | Confirmation |
| D-COA-1 | Map the chart of accounts to RGS? | RGS mapping |

**4. Before real customer data (milestone F)**

- the bookkeeper's sign-off on the fixtures and posting rules;
- an independent security test by a person ([docs/SECURITY-REVIEW.md](docs/SECURITY-REVIEW.md));
- a dedicated VPS ([docs/DEPLOY.md](docs/DEPLOY.md#moving-to-a-separate-vps-later)), off-site backups (`OFFSITE_TARGET`) and backup alerts (`HEALTHCHECK_URL`);
- a privacy statement and processing agreements;
- the owner's explicit yes.

**5. Ideas that need no outside answer (the owner chooses)**

- Copy an earlier invoice into a new draft (offered on 22 December; the owner chose payment reminders first).
- Dependabot alerts for vulnerable packages (recommended by the security review).
- A QR code when setting up two-step login (now a key and a link).

## Owner decisions that stand

| Date | Decision |
|---|---|
| 9 Dec 2026 | .NET 10, PostgreSQL and Vue 3. Branches `main`, `develop` and `feature/*`; merges need the owner's OK. |
| 11 Dec 2026 | Retention: 7 years, 10 for real estate, then automatic erasure of personal data; amounts stay. No account counts as real estate by default. |
| 12 Dec 2026 | Two-step login for everyone; accounts by invitation only; forgotten-password e-mail. |
| 13 Dec 2026 | Hosting on the owner's STRATO VPS with Docker Compose. |
| 21 Dec 2026 | Same VPS as the owner's websites, isolated, for synthetic data only. Dedicated VPS before the first real customer. |
| 21 Dec 2026 | E-mail from `noreply@shivaboekhouding.nl` through the STRATO mailbox, with a reply address. |
| 22 Dec 2026 | The old PHP bookkeeping app is removed from the `shivacomputers` repository. This repository is the only active one. |

The plan is to keep all Shiva Computers bookkeeping in this app from 1 April 2027.

## Known gaps (not built and not claimed)

- Profit appropriation (moving 0900 into equity or reserves after the year), depreciation and accruals.
- Two-step login is required for everyone (D-SEC-1). The owner can reset a member's two-step login (Periodes en logboek → Toegang, with a reason in the audit log), but only for a member of that workspace alone; a person with access to several workspaces, or an owner, still needs a database action by an administrator.
- Retention: which accounts hold data on real estate (10 years) is marked by the owner; a bookkeeper should confirm. OSS/IOSS (also 10 years) is blocked in the product, so it has no retention rule yet. Customers or suppliers that never had an invoice or bill are not erased by the retention job (that is a separate privacy feature).
- A reset or invitation link opened while someone is logged in shows the app instead (log out first).
- Chart of accounts not yet mapped to RGS (D-COA-1). Whole-euro rounding on the VAT return not confirmed (D-VAT-3).
- Bank match suggestions (docs/BANK-MATCHING.md): invoice number, amount, earlier IBAN and name are scored; partial and combined payments are proposed; nothing is booked without the user confirming. Not yet tried on a real bank export.
- Bank files: camt.053 and MT940 are read next to our CSV template (docs/BANK-CSV-FORMAT.md). Tested with synthetic fixtures only: import one real export per bank in a test workspace before relying on it. No live bank connection (PSD2, D-BANK-1).
- E-mail: a bounce arrives in the sender mailbox and is not read by the app. Reminders carry no collection costs or interest and are never sent automatically.
- Pricing (D-BIZ-1) and a live bank connection (PSD2, D-BANK-1) are not decided.

## Reviews

| Review | Status |
|---|---|
| Bookkeeper sign-off on the fixtures and posting rules | **Not done.** Required before milestone F. |
| Independent derivation of the fixtures by a person or another AI | **Not done.** Give the reviewer only ARCHITECTURE §3 and §4.1, the scenario and the fixture inputs, and let them derive the results before reading the code. |
| Security review | Internal review done on 12 December 2026, findings fixed. An independent review by a person is still needed. |

## Tests

CI (`.github/workflows/ci.yml`) runs all API tests twice (as superuser and as the restricted production role), the typecheck, the browser tests and the Docker build. Last full run: 198 API tests and 28 browser tests passed. Commands: [AGENTS.md](AGENTS.md#commands).
