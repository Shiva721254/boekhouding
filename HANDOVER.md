# Handover

Current status and next steps. Rules for AI agents are in [AGENTS.md](AGENTS.md); what each feature does and why is in [docs/HISTORY.md](docs/HISTORY.md).

| | |
|---|---|
| Updated | 27 December 2026 |
| Repository | https://github.com/Shiva721254/boekhouding (public) |
| Stack | .NET 10, PostgreSQL 16, Vue 3 |
| Data | Synthetic only. No real customers, banks or credentials. |
| Latest migration | `038_account_rgs_code.sql` (`main` has 036); the next one is 039 |

Check the live state before you rely on this page: `git fetch`, `git log origin/main..origin/develop --oneline`, and the open pull requests on GitHub.

## Status

Milestones A to E are built. Milestone F (first real users) waits for the owner and a bookkeeper's sign-off.

| Where | Version |
|---|---|
| `main` | Release PR #93 (`d9dcf0f`, 27 December 2026), migration 036. New since PR #82: VAT return rounded per box in the entrepreneur's favour (D-VAT-3, answered from the published rule); a VAT return can be marked as filed, which clears 1810/1820 against 1830 (migration 030); VAT of a filed return can be corrected, with a suppletie above € 1,000 (migration 031); purchases from abroad and with reverse-charged VAT (boxes 2a, 4a, 4b; migration 032); reverse-charged sales and services to EU businesses, with the ICP list (boxes 1e, 3b); the KOR, with its dates and turnover limit (migration 033); rent on 4100 kept 10 years (migration 034); the result and private withdrawals of a closed year to equity, for a sole trader (migration 035); business assets with depreciation, page Bedrijfsmiddelen (migration 036) |
| `develop` | Not released yet: own turnover accounts (8xxx) on invoices, quotes and products (migration 037); the Dutch VAT name instead of a code on invoices and quotes; private withdrawals and deposits per year for the income tax return, page Rapporten; optional RGS code per account in the export (migration 038) |
| Test site `shivaboekhouding.nl` | Release PR #93, updated by the owner and checked in the browser on 27 December 2026 (migration 036). Behind a preview password, on the owner's shared STRATO VPS, synthetic data only. A backup and restore test on that server succeeded. |

## Next steps

**1. Release of 27 December 2026: done**

Release PR #93 is merged and the test site runs it. Checked there with made-up data: a laptop of € 1,500 booked as a business asset and depreciated (€ 150 for 2026, book value € 1,350); a service from Germany (box 4b, € 21, deducted in 5b); an invoice to a German business without VAT (box 3b and the ICP list); the VAT report agrees with the ledger; the KOR block; rent on 4100 kept 10 years. Not seen there: marking a return as filed and a suppletie (the quarter was still running), closing a year to equity (the year was still running), and an active KOR. The automated tests cover these. The commit on the server was not read back; the new pages and rules show that the release runs. A recurring draft made by the server on its date has not been seen there either.

**2. Owner actions**

| Action | Why |
|---|---|
| Turn on Dependabot alerts: GitHub → Settings → Advanced Security → Dependabot alerts → Enable | The monthly update proposals are in the repository and start after the next release; alerts about known vulnerabilities are a setting only the owner can change |
| Answer the two open points of section 3 | Cash or invoice basis, and rent at 7 or 10 years |
| Import one real bank export per bank, in a test workspace, **after** deciding that this is allowed | camt.053 and MT940 were tested with synthetic files only |
| Protect `main` and `develop` on GitHub, requiring the `verify` and `image` checks | Neither branch is protected now |
| Delete merged branches on GitHub | Many old `feature/*` and `claude/*` branches remain; everything in them is merged |

**3. Answers to the bookkeeper questions**

On 28 December 2026 the owner supplied two documents with answers to all ten open questions and accepted them as the answers. They are research checked against official sources, **not a review signed by a bookkeeper**: the sign-off under *Reviews* stays open. The worked examples are in [docs/BOOKKEEPER-REVIEW.md](docs/BOOKKEEPER-REVIEW.md).

| # | Question | Answer | In the app |
|---|---|---|---|
| V1 | Result from 0900 to 0500 | Right for a sole trader; the income tax return also needs private withdrawals and deposits | Built; report *Privé en vermogen* added |
| V2 | Whole euros on the VAT return | Round per box, in the entrepreneur's favour | Built |
| V3 | Retention of 7 and 10 years | Right; the term starts when a record is no longer current, and anonymising must be final | Built |
| V4 | What counts as real estate (10 years) | Purchase, new build and renovation, rights on property, VAT-taxed letting, revision calculations, and since 2026 services of € 30,000 or more on a property | Chosen per account, not per bill (gap below) |
| V5 | The last credit note takes the VAT rounding difference | Right, with a reference to the original invoice | Built |
| V6 | Opening items through 0990 without VAT | Right under the invoice basis (factuurstelsel) only | Built for the invoice basis |
| New | Account 1830, and 4990 for the rounding advantage | Right | Built |
| New | Number ranges for own accounts | Right; also allow own turnover accounts | Added (8000 to 8999) |
| D-COA-1 | RGS | Not mandatory; an optional code per account helps | Added; no mapping is proposed |
| New | VAT boxes, KOR and depreciation | Right | Built |

Still open for the owner:

- **Cash basis (kasstelsel).** The app supports only the invoice basis. Which one applies to Shiva Computers has to be confirmed with the Belastingdienst or a bookkeeper before real use: under the cash basis VAT is due on payment, so the VAT overview would be wrong.
- **Rent (4100) at 10 years.** The two documents disagree: one allows it when the privacy statement gives the reason, the other says a private landlord's data may not be kept three years longer as a precaution. The decision of 27 December (10 years) stands until the owner changes it.

Known gaps, not built: a 10-year mark per single bill (for property services of € 30,000 or more), the small-scale investment allowance (KIA) and the EU small business scheme (EU-KOR).

**4. Before real customer data (milestone F)**

- the bookkeeper's sign-off on the fixtures and posting rules;
- an independent security test by a person ([docs/SECURITY-REVIEW.md](docs/SECURITY-REVIEW.md));
- a dedicated VPS ([docs/DEPLOY.md](docs/DEPLOY.md#moving-to-a-separate-vps-later)), off-site backups (`OFFSITE_TARGET`) and backup alerts (`HEALTHCHECK_URL`);
- a privacy statement and processing agreements;
- the owner's explicit yes.

**5. Ideas that need no outside answer (the owner chooses)**

- None left.

## Owner decisions that stand

| Date | Decision |
|---|---|
| 9 Dec 2026 | .NET 10, PostgreSQL and Vue 3. Branches `main`, `develop` and `feature/*`; merges need the owner's OK. |
| 11 Dec 2026 | Retention: 7 years, 10 for real estate, then automatic erasure of personal data; amounts stay. No account counts as real estate by default. |
| 12 Dec 2026 | Two-step login for everyone; accounts by invitation only; forgotten-password e-mail. |
| 13 Dec 2026 | Hosting on the owner's STRATO VPS with Docker Compose. |
| 21 Dec 2026 | Same VPS as the owner's websites, isolated, for synthetic data only. Dedicated VPS before the first real customer. |
| 21 Dec 2026 | E-mail from `noreply@shivaboekhouding.nl` through the STRATO mailbox, with a reply address. |
| 27 Dec 2026 | One pull request per functionality, merged with a merge commit instead of a squash. |
| 27 Dec 2026 | The business is a sole trader (eenmanszaak). Rent (4100) is kept 10 years, which replaces the default of 11 December. The open rule questions are answered from official Dutch sources instead of waiting for the bookkeeper. |
| 28 Dec 2026 | The answers to the ten bookkeeper questions are accepted from two source-checked documents. A bookkeeper's sign-off is still required before milestone F. |
| 22 Dec 2026 | The old PHP bookkeeping app is removed from the `shivacomputers` repository. This repository is the only active one. |

The plan is to keep all Shiva Computers bookkeeping in this app from 1 April 2027.

## Known gaps (not built and not claimed)

- Profit appropriation for a BV (0900 to reserves or dividend) and accruals. A sole trader can move 0900 and 0510 to 0500.
- Depreciation: assets come from a purchase bill, one asset per bill. Assets bought before this administration started cannot be added yet. Goodwill, buildings and land are not built.
- Two-step login is required for everyone (D-SEC-1). The owner can reset a member's two-step login (Periodes en logboek → Toegang, with a reason in the audit log), but only for a member of that workspace alone; a person with access to several workspaces, or an owner, still needs a database action by an administrator.
- Retention: rent (4100) is kept 10 years by the owner's decision; other accounts with data on real estate are marked by the owner. OSS/IOSS (also 10 years) is blocked in the product, so it has no retention rule yet.
- Chart of accounts not yet mapped to RGS (D-COA-1).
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

CI (`.github/workflows/ci.yml`) runs all API tests twice (as superuser and as the restricted production role), the typecheck, the browser tests and the Docker build. Last full run: 205 API tests and 29 browser tests passed. Commands: [AGENTS.md](AGENTS.md#commands).
