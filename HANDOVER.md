# Handover

Current status and next steps. Rules for AI agents are in [AGENTS.md](AGENTS.md); what each feature does and why is in [docs/HISTORY.md](docs/HISTORY.md).

| | |
|---|---|
| Updated | 1 January 2027 |
| Repository | https://github.com/Shiva721254/boekhouding (public) |
| Stack | .NET 10, PostgreSQL 16, Vue 3 |
| Data | Synthetic only. No real customers, banks or credentials. |
| Latest migration | `043_party_erasure.sql`; the next one is 044 |

Check the live state before you rely on this page: `git fetch`, `git log origin/main..origin/develop --oneline`, and the open pull requests on GitHub.

## Status

Milestones A to E are built. Milestone F (first real users) waits for the owner and a bookkeeper's sign-off.

| Where | Version |
|---|---|
| `main` | Release PR #116 (`403191d`, 1 January 2027), migration 042. New since PR #110: the KIA amounts of 2027; a warning for the € 10,000 limit on sales to consumers in other EU countries; demo data and tests that follow the year |
| `develop` | Not released yet: remove the details of a customer or supplier on request (migration 043) |
| Test site `shivaboekhouding.nl` | Release PR #116 (`403191d`), updated by the owner and checked in the browser on 1 January 2027 (migrations 041 and 042). Behind a preview password, on the owner's shared STRATO VPS, synthetic data only. A backup and restore test on that server succeeded. |

## Next steps

**1. Releases up to 1 January 2027: done**

Release PRs #110 and #116 are merged and the test site runs them; the version, migrations 041 and 042 and the health check were read on the server. Checked in the browser: the year 2027 added to the books; the cash basis set from 1 April 2027 and removed again (the invoice basis applies); the KIA limits of 2027; the form for assets from earlier books. Not seen on the server, but covered by the automated tests: a payment under the cash basis, an asset taken over, and the warning for sales to consumers in other EU countries.

Release PR #106 is merged and the test site runs it; the version and migration 040 were read on the server. Checked in the browser with made-up data: the KIA block counts a laptop of € 1,500 and gives € 0, because the total is not above € 2,900; for 2025 it says that the app does not know the amounts; a purchase bill marked for 10 years and set back again; the report Privé en vermogen names the last booking.

Release PR #101, earlier that day: the version, migrations 037 to 039 and the health check were read on the server. Checked in the browser with made-up data: own account 8100, an invoice of € 100 on it (€ 100 on 8100 in the profit and loss, 21% in box 1a, the VAT report agrees with the ledger); the Dutch VAT name on invoices and in the VAT report; the report Privé en vermogen agrees with the profit and loss; an RGS code saved and removed; 4100 no longer marked for 10 years. Still not seen on the server, but covered by the automated tests: a private withdrawal or deposit in that report, the RGS column in the export, marking a return as filed and a suppletie, closing a year to equity, an active KOR, and a recurring draft made by the server on its date.

**2. Owner actions**

| Action | Why |
|---|---|
| Turn on Dependabot alerts: GitHub → Settings → Advanced Security → Dependabot alerts → Enable | The monthly update proposals are in the repository and start after the next release; alerts about known vulnerabilities are a setting only the owner can change |
| Confirm the open point of section 3 | Cash or invoice basis; the app supports both |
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
| V4 | What counts as real estate (10 years) | Purchase, new build and renovation, rights on property, VAT-taxed letting, revision calculations, and since 2026 services of € 30,000 or more on a property | Chosen per account or per purchase bill |
| V5 | The last credit note takes the VAT rounding difference | Right, with a reference to the original invoice | Built |
| V6 | Opening items through 0990 without VAT | Right under the invoice basis (factuurstelsel) only | Built for the invoice basis |
| New | Account 1830, and 4990 for the rounding advantage | Right | Built |
| New | Number ranges for own accounts | Right; also allow own turnover accounts | Added (8000 to 8999) |
| D-COA-1 | RGS | Not mandatory; an optional code per account helps | Added; no mapping is proposed |
| New | VAT boxes, KOR and depreciation | Right | Built |

Still open for the owner:

- **Cash basis (kasstelsel).** The app supports both; the invoice basis is the default. Shiva Computers sells services, software and product keys now and products later. By the rules of the Belastingdienst the invoice basis then seems to fit now, and a shop or webshop normally falls under the cash basis unless it chooses not to use it. The owner has to confirm this with the Belastingdienst or a bookkeeper before the first real return, and switch the cash basis on at *Periodes en logboek* before the first invoice of that quarter if it applies.

Known gaps, not built: open customer invoices from earlier books under the cash basis, the EU small business scheme (EU-KOR), and for the KIA the addition after a sale within 5 years.

Every January: add the new KIA table to `Domain/InvestmentAllowance.cs`, with a fixture. 2026 and 2027 are in.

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
| 29 Dec 2026 | Rent (4100) is kept 7 years again, which replaces the 10 years of 27 December. |
| 22 Dec 2026 | The old PHP bookkeeping app is removed from the `shivacomputers` repository. This repository is the only active one. |

The plan is to keep all Shiva Computers bookkeeping in this app from 1 April 2027.

## Known gaps (not built and not claimed)

- Profit appropriation for a BV (0900 to reserves or dividend) and accruals. A sole trader can move 0900 and 0510 to 0500.
- Depreciation: assets come from a purchase bill, one asset per bill, or are taken over one by one from earlier books. Goodwill, buildings and land are not built.
- Two-step login is required for everyone (D-SEC-1). The owner can reset a member's two-step login (Periodes en logboek → Toegang, with a reason in the audit log), but only for a member of that workspace alone; a person with access to several workspaces, or an owner, still needs a database action by an administrator.
- Retention: every account starts at 7 years, rent included; the owner marks accounts with data on real estate (10 years). OSS/IOSS (also 10 years) is blocked in the product, so it has no retention rule yet.
- RGS: an optional code per account, filled in by the owner; the app proposes no mapping (D-COA-1).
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
