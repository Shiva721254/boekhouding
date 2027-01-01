# Dutch Bookkeeping Software: Architecture v2.0

| | |
|---|---|
| Version | 2.0, 9 December 2026 (supersedes v1.0 of the same date) |
| Status | Draft for owner review. Milestones A–D are built and verified on synthetic data. |
| Stack | .NET 10 (C#, ASP.NET Core minimal APIs) + PostgreSQL 16 + Vue 3 (D01, confirmed) |
| Audience | Engineering. The product UI is Dutch, and this document is English. |

## 1. What changed from v1.0

| Area | v1.0 | v2.0 |
|---|---|---|
| Requirements | Listed without sources | Register with source URL, date checked and the status of each rule in the product (§3) |
| Data access | EF Core implied | **SQL-first migrations + Dapper** (D02, §5.1). The ledger invariants live in the database, where every code path has to pass them. |
| Invariants | Described | Enforced by triggers and constraints, and each one is tested (§5.3) |
| Unsupported VAT cases | Not addressed | Each one is blocked with a Dutch explanation until it has a verified rule, a fixture and a review (§3.3) |
| Verification | Planned | 50 xUnit tests on real PostgreSQL and 2 browser tests, run against hand-derived fixtures (§8) |
| Milestones | A–F | A–D done, E–F planned, with exit criteria (§7) |

## 2. Market and audience

**Target user:** a Dutch sole trader (eenmanszaak / zzp) or a small BV that sells services, has one business bank account and an external bookkeeper. This user issues invoices, records receipts, reconciles the bank and prepares the quarterly VAT return. The bookkeeper reviews the books and files the returns.

**Existing products in this space:** Moneybird, e-Boekhouden.nl, Jortt, Rompslomp, SnelStart and Exact Online. All of them offer invoicing, bank feeds and VAT returns. That basic feature set is expected, so it does not set a product apart.

**Proposed position:** "the books your bookkeeper trusts". The product offers these features:
- an audit trail that cannot be edited;
- explainable bank matches ("why this invoice?");
- no silent edits after an invoice is issued;
- an accountant export with hashes;
- an honest refusal of VAT cases the product cannot yet handle correctly.

**Not yet verified:** competitor prices and features change often. They were not re-checked for this version. Decision D-BIZ-1 (pricing) stays open until they have been checked again with dates.

## 3. Requirements register (Netherlands)

All sources were checked on **2026-12-09**. "Product status" says what the code does today.

### 3.1 Invoicing and records

| ID | Requirement | Source | Product status |
|---|---|---|---|
| R-INV-1 | An invoice must state: full name and address of both parties; the seller's VAT ID; the KVK number (if registered); the issue date; an invoice number; the type and quantity of goods or the type and scope of services; the supply date (or prepayment date); the amount excluding VAT; the VAT rate; the VAT amount. | [Belastingdienst – Factuureisen](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/administratie_bijhouden/facturen_maken/factuureisen/factuureisen) | **Enforced.** Issuing runs a checklist of particulars and returns 422 with Dutch problems. Tested in `Issue_requires_mandatory_particulars`. |
| R-INV-2 | Invoice numbers are unique and sequential (a series per prefix is allowed). | Same source (invoice number). The sequential rule is general Belastingdienst guidance. | **Enforced.** A gapless series with a row lock assigns the number only when the invoice is issued. A posting that fails does not use up a number. Tested in `Parallel_issuance_…` and `Closed_periods_…`. |
| R-INV-3 | Send the invoice no later than the 15th day of the month after the supply. | [Belastingdienst – Facturen maken](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/administratie_bijhouden/facturen_maken) | **Warning, not a block** (a late invoice must still be sent). Deadline = 15th of the month after the supply date, compared with the later of the invoice date and the Dutch issue date. Drafts show *ok / soon (≤ 5 days) / late*; issuing late returns `LATE_INVOICE` and the audit event records `daysLate`. Not covered: advance-payment invoices (no supply date yet), credit notes, opening items. |
| R-INV-4 | Round the VAT amount arithmetically to 2 decimals (0.005 rounds up). Round either per item/line or on the total. Do not mix the two methods. Apply the chosen method consistently. | [Belastingdienst – Btw-bedrag afronden](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/administratie_bijhouden/facturen_maken/btw-bedrag_afronden) | **Enforced.** `MidpointRounding.AwayFromZero`. The method is set once per workspace (`per_invoice` or `per_line`) and cannot be changed through the API. It is frozen on each issued invoice. A credit note reuses the original's method. |
| R-INV-5 | An issued invoice is not changed. Corrections go through a credit note. A document that amends an invoice must refer specifically and unambiguously to the original invoice, and is treated as an invoice itself. | [EU VAT Directive 2006/112/EC art. 219](https://www.legislation.gov.uk/eudr/2006/112/article/219/adopted/data.html) (checked 2026-12-09); Belastingdienst invoice rules | **Enforced.** A DB trigger freezes issued invoices. Credit notes are whole or partial (per line and quantity). Each one has its own number in the series, a reference to the original number (snapshot and PDF), and a link from each credit line to the original line. A credit above what is still owed needs an explicit refund confirmation. The invoice then shows *te restitueren* until an outgoing bank payment is linked as a refund. The closing credit takes the VAT rounding remainder, so the VAT nets to zero. |
| R-REC-1 | Keep the basic records (general ledger, debtors, creditors, purchases, sales) for 7 years. Keep real estate and OSS/IOSS records for 10 years. The period starts when a record stops being current. | [Belastingdienst – Administratie bewaren](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/administratie_bijhouden/administratie_bewaren) | **Met (D-REC-1, decided 2026-12-11).** The daily `retention` job erases a case from 1 January of (last posting year + 7, or + 10 when an owner-marked real-estate account is involved) + 1, only when it is settled and its year is closed. Erasure removes personal data and content (snapshot, PDF, descriptions, bank counterparty, raw bank file, audit details, party details); amounts, accounts, dates and VAT facts stay. A customer or supplier that never had an issued invoice or a bill is erased from 1 January of the year of its last change + 7 + 1, unless a draft still uses it. A legal hold stops it. Fixture `retention.expected.json`. |

### 3.2 VAT return

| ID | Requirement | Source | Product status |
|---|---|---|---|
| R-VAT-1 | Rubric 1a: domestic supplies at the high rate. Enter turnover excluding VAT and the VAT amount. Rubric 5b: deductible input VAT (voorbelasting). | [Belastingdienst – Hoe vul ik de btw-aangifte in](https://www.belastingdienst.nl/wps/wcm/connect/nl/btw/content/ik-moet-btw-aangifte-doen-hoe-vul-ik-die-in) | **Enforced.** Every posting writes `tax_fact` rows with a rubric. The VAT overview is built from these rows and reconciled with the ledger (1810/1820). |
| R-VAT-2 | Rubric 1b: domestic supplies at the low rate (9%). | Same form. That page does not explain 1b, so it was checked against the official instructions for the return (`toelichting bij btw-aangifte`). | **Enforced** for NL_LOW_9. The fixture still needs sign-off from a bookkeeper. |
| R-VAT-3 | VAT amounts on the return are in whole euros and may be rounded in the entrepreneur's own favour. | [Belastingdienst – Btw-bedrag afronden](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/administratie_bijhouden/facturen_maken/btw-bedrag_afronden) (checked 2026-12-27). The direction for turnover comes from the [page for associations](https://stichtingenvereniging.belastingdienst.nl/aangifte/aangifte-omzetbelasting/invullen-rubrieken/). | **Enforced** in `Domain/VatReturn.cs`: add up per box over all rates, then round once; due VAT and turnover down, deductible VAT (5b) up. Fixture `vat-rounding.expected.json`. Nothing is filed by the app. |
| R-VAT-5 | An error in a filed return of € 1,000 or less goes in the next return, in the same box. Above that a suppletie is needed, within 8 weeks of finding the error, up to 5 years back. | [Belastingdienst – Btw-aangifte corrigeren](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/btw_aangifte_doen_en_betalen/aangifte_corrigeren/aangifte_corrigeren) (checked 2026-12-27) | **Enforced** in `Modules/VatCorrections.cs`. The page does not say whether the limit counts per return or for all corrections together, nor how a suppletie is rounded. The app uses the strictest reading (either one above the limit) and the same rounding as the return. Fixture `vat-correction.expected.json`. |
| R-VAT-4 | KOR (small business scheme): turnover of at most €20,000 per calendar year, in the year of joining and the year before. No VAT on sales, no deduction on purchases. The invoice that goes over the limit has VAT on its full amount. After leaving, no return in the rest of that year and the next. | Belastingdienst: [conditions](https://www.belastingdienst.nl/wps/wcm/connect/nl/btw/content/kor-voorwaarden), [leaving](https://www.belastingdienst.nl/wps/wcm/connect/nl/btw/content/afmelden-kor), [taking part](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/hoe_werkt_de_btw/kleineondernemersregeling/wat-betekent-meedoen-met-de-kleineondernemersregeling/) (checked 2026-12-27) | **Enforced** in `Modules/SmallBusiness.cs` by delivery date (sales) or VAT date (purchases). VAT the buyer calculates (2a, 4a, 4b) stays due and becomes part of the cost. Not built: revision of VAT deducted earlier (herziening), and services to businesses in other EU countries while taking part. |
| R-VAT-6 | On a purchase from abroad, or one with reverse-charged VAT, the buyer calculates the Dutch VAT. It is due in box 2a (Netherlands), 4a (services from outside the EU) or 4b (goods and services from the EU), and deductible in 5b for taxable turnover. | Belastingdienst: [EU purchases](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/zakendoen_met_het_buitenland/goederen_en_diensten_afnemen_uit_andere_eu_landen/aangifte_doen/aangifte-doen-van-goederen-en-diensten-uit-andere-eu-landen), [reverse charge](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/btw_berekenen_aan_uw_klanten/waarover_btw_berekenen/verleggingsregeling/hoe_werkt_btw_verleggen). Box 4a: [KVK](https://www.kvk.nl/internationaal/alles-over-btw-en-internationaal-zakendoen/), because the Belastingdienst page could not be opened (all checked 2026-12-27) | **Enforced** for purchase bills. Fixture `purchases-abroad.expected.json`. |
| R-VAT-7 | A service from another EU country counts in the period of delivery. Goods and other services count on the bill date, but at the latest on the 15th of the month after delivery. | [Belastingdienst – Factuurdatum of leverdatum](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/zakendoen_met_het_buitenland/goederen_en_diensten_afnemen_uit_andere_eu_landen/aangifte_doen/factuurdatum_of_leverdatum/aangifte_doen_factuurdatum_of_leverdatum) (checked 2026-12-27) | **Enforced** in `Domain/CrossBorder.cs` when the user fills in the delivery date; without it the bill date counts. |
| R-VAT-8 | A reverse-charged sale has no VAT. The invoice says "btw verlegd" and shows the customer's VAT number. Box 1e for a Dutch customer, 3b for a service to a business in another EU country. Those services also go on the ICP statement, in the period of delivery; the total must equal box 3b, and a correction goes in the next statement. | Belastingdienst: [reverse charge](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/btw_berekenen_aan_uw_klanten/waarover_btw_berekenen/verleggingsregeling/hoe_werkt_btw_verleggen), [services to EU customers](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/zakendoen_met_het_buitenland/goederen_en_diensten_naar_andere_eu_landen/btw_berekenen_bij_diensten/btw_berekenen_bij_diensten_aan_afnemers_in_andere_eu_landen), [ICP](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/zakendoen_met_het_buitenland/goederen_en_diensten_naar_andere_eu_landen/opgaaf_icp/opgaaf_icp) (checked 2026-12-27) | **Enforced** when an invoice is issued: country and shape of the VAT number must fit, and an EU service has its own invoice. The user checks the number on the VIES site and decides whether the scheme applies; the app does not check that. Fixture `reverse-charge-sales.expected.json`. |
| R-VAT-9 | Cash basis (kasstelsel): VAT on sales is due in the period in which the money is received. Input VAT is deducted by invoice date, as on the invoice basis. It applies to listed trades (shops, webshops and others that sell to consumers), who may leave it unused if their records show that; others need permission. | Belastingdienst: [how it works](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/btw_aangifte_doen_en_betalen/bereken_het_bedrag/hoe_berekent_u_het_btw_bedrag/kasstelsel/kasstelsel), [who it applies to](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/btw/btw_aangifte_doen_en_betalen/bereken_het_bedrag/hoe_berekent_u_het_btw_bedrag/kasstelsel/voor_wie_geldt_het_kasstelsel) (checked 2026-12-30) | **Enforced** in `Modules/CashBasis.cs` when the owner switches it on. The app does not judge whether the business may use it. |
| R-VAT-10 | Digital services and goods for consumers in other EU countries have Dutch VAT up to and including €10,000 per calendar year, all countries together, without VAT. Above it, or when it is expected to be passed, the VAT of the customer's country applies, also in the next calendar year. | Belastingdienst: [services to consumers in the EU](https://www.belastingdienst.nl/wps/wcm/connect/nl/btw/content/btw-diensten-particulieren) (checked 2027-01-01) | **Warning only** in `Modules/EuConsumers.cs`, when an invoice is issued and on the return. The VAT of another country (OSS) stays blocked. |
| R-IT-1 | Depreciation is (cost − residual value) ÷ years of use, at most 20% of the cost a year. In a part of a year only that part counts. Cost is without VAT when the VAT is deductible. Under € 450 the full amount may be a cost at once. On a sale, price minus book value is profit or loss. | Belastingdienst: [depreciation](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/winst/inkomstenbelasting/inkomstenbelasting_voor_ondernemers/afschrijving/hoe_berekent_u_het_bedrag_van_de_afschrijving), [assets](https://www.belastingdienst.nl/wps/wcm/connect/bldcontentnl/belastingdienst/zakelijk/winst/inkomstenbelasting/inkomstenbelasting_voor_ondernemers/investeren_in_bedrijfsmiddelen) (checked 2026-12-27) | **Enforced** in `Domain/Depreciation.cs` and `Modules/FixedAssets.cs`. Our choice: the month in which use starts counts as a whole month. The € 450 limit is a hint, not a block. Goodwill (10%), buildings and land are not built. |

### 3.3 Supported and blocked VAT treatments (rule version `nl-vat-2026.4`)

| Code | Status | Reason shown to the user (Dutch in the UI) |
|---|---|---|
| NL_HIGH_21 | Enabled (1a / 5b) | n/a |
| NL_LOW_9 | Enabled (1b / 5b) | n/a |
| EU_SERVICES_21, EU_GOODS_21, EU_GOODS_9 | Enabled for purchases (4b / 5b) | Supplier in another EU country |
| NON_EU_SERVICES_21 | Enabled for purchases (4a / 5b) | Supplier outside the EU. Goods from outside the EU go through customs and stay out |
| REVERSE_CHARGE_NL_21, REVERSE_CHARGE_NL_9 | Enabled for purchases (2a / 5b) | Supplier in the Netherlands |
| KOR | Enabled while the business takes part (no box) | Set the dates at Periodes en logboek. Outside those dates the API answers `KOR_NOT_ACTIVE`; inside them other sales treatments and deductible purchases answer `KOR_APPLIES` |
| EXEMPT, NL_ZERO_0 | Blocked | The legal basis and the wording that must appear on the invoice are not yet verified. |
| REVERSE_CHARGE_NL, REVERSE_CHARGE_NL_LOW | Enabled for sales (1e) | Dutch customer with a VAT number. Two codes, because the invoice shows the amount per rate that would have applied |
| EU_B2B_SERVICES | Enabled for sales (3b and ICP) | Customer in another EU country with a VAT number. Goods to other EU countries stay out |
| OSS | Blocked | Needs per-country rates and 10-year retention. |

A blocked treatment is still shown in the UI, marked "nog niet beschikbaar" (not yet available), and cannot be selected. The API refuses it even when the UI is bypassed.

## 4. Architecture

```
Vue 3 SPA (Dutch UI) ──HTTPS, cookie + X-CSRF-Token──▶ ASP.NET Core minimal API (/api/v1)
                                                        │  Modules: Identity · Sales · Purchases · Banking
                                                        │           Ledger (single posting path) · Reporting · Idempotency
                                                        ▼
                                             PostgreSQL 16 (invariants in triggers/constraints)
```

- **Modular monolith.** There is one deployable unit. Modules call each other in-process, and **only `Ledger.Post` writes journal entries**.
- **Workspace = tenant.** Every table has `workspace_id`, and every query filters on it. The route filter answers 404 (not 403) to non-members, so a caller cannot even tell that a workspace exists.
- **Money** is a C# `decimal`, stored as `numeric(18,2)` and sent as a JSON string (`"1210.00"`). It is never a binary float.
- **Dates** are ISO `yyyy-MM-dd` in the API. Display uses Europe/Amsterdam with Dutch formatting (`09-12-2026`, `€ 1.210,00`).

### 4.1 Posting rules (the A–D slice)

| Event | Debit | Credit |
|---|---|---|
| Issue invoice | 1300 Debiteuren (gross) | 8000 Omzet or the own 8xxx account of the line (net), 1810 Te betalen btw (VAT) |
| Issue invoice on the cash basis | 1300 Debiteuren (gross) | 8000 or 8xxx (net), 1815 Btw op nog niet betaalde facturen (VAT) |
| Payment on such an invoice (a second entry on the day of the receipt) | 1815 (the paid share of the VAT) | 1810 Te betalen btw |
| Payment taken back, or a refund, on such an invoice | 1810 | 1815 |
| Import bank row (receipt) | 1000 Bank | 1090 Kruisposten |
| Import bank row (payment) | 1090 Kruisposten | 1000 Bank |
| Allocate receipt to invoice | 1090 Kruisposten | 1300 Debiteuren |
| Reverse allocation | 1300 Debiteuren | 1090 Kruisposten (`reverses_entry_id` links back) |
| Pay purchase bill (outgoing bank row) | 1600 Crediteuren | 1090 Kruisposten |
| Reverse bill payment | 1090 Kruisposten | 1600 Crediteuren (`reverses_entry_id` links back) |
| Refund to customer (outgoing bank row, after a credit note on a paid invoice) | 1300 Debiteuren | 1090 Kruisposten |
| Reverse refund | 1090 Kruisposten | 1300 Debiteuren (`reverses_entry_id` links back) |
| Book bank line without invoice, paid (fee, private withdrawal, VAT paid) | chosen account: expense, 0510 Privé or 1830 Btw-afdracht | 1090 Kruisposten |
| Book bank line without invoice, received (fee refunded, private deposit, VAT received) | 1090 Kruisposten | chosen account |
| Reverse such a booking | mirror of the booking, same kostenplaats (`reverses_entry_id`) | |
| Post purchase bill | expense (4xxx), 1820 Voorbelasting | 1600 Crediteuren |
| Post purchase bill where the buyer calculates the VAT (on the VAT date, R-VAT-7) | expense (net), 1820 Voorbelasting (calculated VAT) | 1600 Crediteuren (net), 1810 Te betalen btw (the same VAT) |
| Post a purchase bill for a business asset | 0200 Bedrijfsmiddelen (cost), 1820 Voorbelasting | 1600 Crediteuren |
| Depreciation (31 December, one entry per asset) | 4800 Afschrijvingskosten | 0290 Afschrijving bedrijfsmiddelen |
| Asset sold or no longer used | 0290 (depreciated so far), 4800 (book value) | 0200 (cost); the price of a sale is a normal invoice |
| Take back the last entry of an asset | mirror of that entry (`reverses_entry_id`) | |
| Reverse a wrongly booked purchase bill (on the bill date) | 1600 Crediteuren | expense (4xxx), 1820 Voorbelasting |
| Opening open item, customer (from the old system, no VAT) | 1300 Debiteuren | 0990 Tussenrekening beginbalans |
| Opening open item, supplier (no VAT) | 0990 Tussenrekening beginbalans | 1600 Crediteuren |
| Business asset from the old system (opening date) | 0200 (cost) | 0290 (depreciated so far), 0990 Tussenrekening beginbalans (book value) |
| Opening balance (other balance accounts; 1300/1600/1090 refused) | assets, 0990 if it has a credit balance | equity, liabilities; 0990 if it has a debit balance |
| Result to equity, sole trader (first day of the next year) | 0900 for a profit | 0500 for the total; 0510 for net private withdrawals (a loss or net deposits: the other side) |
| Year-end close (last day of the year; ignored by the P&L report) | each revenue account; 0900 if a loss | each expense account; 0900 Resultaat lopend boekjaar if a profit |
| Mark a suppletie as filed (on its filing date) | 1820 (corrected deductible VAT that falls away); 4990 (rounding advantage that falls away) | 1830 (whole euros payable); mirrored when the correction is a claim, with 1810 for due VAT |
| Mark a VAT return as filed (on the filing date) | 1810 (exact due VAT); 1830 if the return is a claim | 1820 (exact deductible VAT); 1830 (whole euros payable); 4990 Afrondingsverschillen btw (rounding advantage) |
| Undo that mark (owner, with reason) | mirror of the clearing entry (`reverses_entry_id`) | |
| Reopen a closed year (owner, with reason) | mirror of the closing entry (`reverses_entry_id`) | |
| Credit note (whole or partial) | mirror of the credited lines (negative quantities, original price, VAT code and rounding) | |

**Bank lines without an invoice (migration 019).** `POST /bank-bookings` moves (part of) a bank line from 1090 to an account. Allowed: expense accounts, 0510, 1830 and the user's own accounts. Refused (409 `ACCOUNT_NOT_ALLOWED`): control accounts, which have their own posting paths, and turnover (8xxx), which needs an invoice with VAT facts. No VAT is posted; a cost with VAT is entered as a purchase bill. VAT paid to the Belastingdienst goes to 1830 and not to 1810/1820, because those two are reconciled with the VAT overview per period; on the balance sheet the three accounts together show what is still owed.

**Filed VAT returns (migration 030).** `POST /vat-returns` keeps the filed boxes and posts the clearing entry above; `POST /vat-returns/{id}/undo` takes back a mark made by mistake, latest return first. A return covers a calendar month, quarter or year that has ended, may not overlap another active one, and needs a VAT overview that agrees with the ledger. From then on the trigger `tax_fact_not_in_filed_return` refuses new VAT in that period (409 `VAT_RETURN_FILED`). The months themselves stay open, so entries without VAT (the year-end close, bank costs) still work. The agreement check leaves out the clearing entries and the opening balance. VAT still owed from an old system therefore belongs on 1830 in the opening balance, not on 1810.

**Own ledger accounts (migration 020).** `POST /accounts` and `PATCH /accounts/{id}`. The first digit has to fit the type: balance sheet 0–3, expenses 4–7 or 9, turnover 8, other income without VAT 9. Code and type are fixed, accounts are switched off instead of deleted (trigger `account_guard`), and system accounts always stay on (`account_system_active`).

**Limit for consumers in other EU countries.** The app does not know which sales are digital, so it adds up everything sold to customers in another EU country without a VAT number. That total is the most that can count; advice and other non-digital services do not. It warns from € 8,000 (our choice, because whoever expects to pass the limit must act earlier) and again above € 10,000. It never blocks. Fixture: `eu-consumer-limit.expected.json`.

**Cash basis (migration 042).** `cash_basis_period` holds from when the kasstelsel applies (page *Periodes en logboek*, `/cash-basis`). It starts and ends on the first day of a quarter from which no invoices exist yet. `sales_invoice.vat_on_receipt` keeps the basis an invoice was issued on, so after a change no VAT is counted twice or missed. After every payment, refund, reversal and credit note, `CashBasis.Settle` compares the VAT that should be due with what was declared and books the difference:

- A payment covers all lines in proportion. The share is taken from the total received so far, so the parts add up to exactly the VAT on the invoice.
- The VAT date is the date of the bank row, not the date on which it is matched. If the return over that date is already filed, it counts on a later date as a correction.
- Money received above what is owed after a credit note keeps its VAT until it is paid back.
- The return warns about receipts that are not matched yet, because their VAT is still missing.

Our choices, to be confirmed by the bookkeeper: an invoice keeps its basis after a change; a reverse-charged sale (box 1e, 3b) still counts by invoice or delivery date, because its customer owes the VAT. Not built: open customer invoices from earlier books under the cash basis (refused, because the app cannot know whether their VAT was declared), and the flat-rate methods for splitting shop receipts. Fixture: `cash-basis.expected.json`.

**Equity overview.** `GET /reports/equity?from&to` (tab *Privé en vermogen*) gives what a sole trader needs for the income tax return: equity at the end + withdrawals − equity at the start − deposits = result. Withdrawals and deposits are the movements on 0510; a booking and its reversal in the period count as one movement. The opening balance counts as the start, and the transfer to 0500 on 1 January is not a movement. No split of 0510 into two accounts was needed. Fixture `equity-overview.expected.json`.

**Business assets from earlier books (migration 041).** `POST /assets/opening` (page *Beginbalans*) takes over an asset that was bought before the opening date. The user gives the cost, the total years of use and what was depreciated before that date; the rest is spread evenly over the months that are left, at most 20% of the cost a year. When the old books used the same method, the yearly amounts simply continue. `POST /assets/{id}/reverse-opening` takes a mistake back, as long as nothing is booked on the asset. Fixture: `opening-asset.expected.json`.

**Investment allowance (KIA).** `GET /assets/allowance?year&exclude` (page *Bedrijfsmiddelen*) gives an indication for the income tax return and books nothing. It adds up the assets with a bill date in that year that cost € 450 or more, and applies the table in `Domain/InvestmentAllowance.cs` ([Belastingdienst, KIA](https://belastingdienst.nl/wps/wcm/connect/nl/ondernemers/content/ik-heb-een-investering-gedaan-heb-ik-recht-op-de-kleinschaligheidsinvesteringsaftrek-kia), amounts of 2026; [Staatscourant 2026, 43889](https://zoek.officielebekendmakingen.nl/stcrt-2026-43889.html), amounts of 2027). A year without a table gets no amount. The user unticks assets the law leaves out. Not calculated: an asset paid but not used in the year, and the addition after a sale within 5 years. Fixture `kia.expected.json`.

**RGS code (migration 038).** Every account, system accounts included, can carry an optional RGS reference code (`POST /accounts/{code}/rgs`). It is a label: no posting or report depends on it. Only the format is checked; the app holds no RGS list and proposes no mapping, that is the bookkeeper's choice. The export has it as the last column of `grootboek.csv` and `proefbalans.csv` (schema v4). Fixture `rgs-code.expected.json`.

**Own turnover accounts (migration 037).** An own revenue account in the 8000 series can be chosen on an invoice line, a quote line and a product (`revenueAccount`); a line without one goes to 8000. Only an invoice books on these accounts: a bank line on them is refused, so all turnover has VAT facts. Issuing splits the turnover per VAT rate, account and kostenplaats; the VAT itself does not depend on the account. The choice travels from product to quote, invoice, copy and recurring draft, where an account that was switched off falls back to 8000. A credit note always uses the account of the original line. Fixture `turnover-accounts.expected.json`.

**Products and services (migration 029).** `GET`/`POST`/`PUT`/`DELETE /products` keep a name, price and VAT code. Choosing one fills in an invoice or quote line in the browser; the line keeps its own copy, so there is no link and a changed or deleted product never changes a document. A product passes the same checks as an invoice line, including the blocked VAT types. No stock and no postings.

**Recurring invoices (migration 028).** `POST /recurring-invoices` repeats an issued invoice every 1, 3 or 12 months. The issued invoice is the template, because it cannot change. On each date the job `recurring_invoice` (hourly, `Jobs:RecurringMinutes`) makes a normal draft with that date as invoice and supply date; nothing is numbered, booked or sent. The draft and the next date are saved in one transaction under a row lock, so a repeated run makes no second draft. Dates count from the first one (31 January, end of February, 31 March). After an outage missed dates are made; dates passed during a pause are skipped. A schedule stops after its end date, or by hand, and an invoice has at most one running schedule. Fixture `recurring-invoice.expected.json`.

**Correcting filed VAT (migration 031).** A purchase bill dated in a filed return, or the reversal of one, needs a later booking date (`bookingDate` on `POST /purchase-bills`, `date` on the reversal). Without it the answer is 409 `VAT_RETURN_FILED`. The entry and its `tax_fact` get that later date, and `tax_fact.corrects_date` remembers the original one. `GET /vat-corrections` adds the open corrections up per filed return. Up to € 1,000 net they simply count in the return of the period they are booked in (R-VAT-5). Above that, that return cannot be marked (409 `SUPPLEMENT_REQUIRED`) until the user has filed a suppletie and marked it with `POST /vat-returns/{id}/supplements`. The amount is the corrected return minus what was already filed, both in whole euros; the exact VAT is cleared from 1810/1820 and the difference goes to 4990. Those facts then stay out of the ordinary return and out of the check against the ledger. `POST /vat-supplements/{id}/undo` takes back a mark made by mistake, as long as no later return or suppletie depends on it. A filed return with corrections cannot be undone any more. Sales need nothing extra: a credit note has its own, later date. Fixture `vat-correction.expected.json`.

**Reversing a purchase bill (migration 027).** `POST /purchase-bills/{id}/reverse` corrects an input mistake. It posts the exact mirror of the bill's entry and a negated `tax_fact`, both on the date the bill was booked, so the period and the VAT overview end at zero for that bill. The bill stays visible as *teruggedraaid*, and the supplier's number can be booked again. Refused: a bill with an active payment (reverse that first), an opening item, and a bill in a closed period (409 `PERIOD_CLOSED`) whose VAT return is not marked as filed. When the return is marked as filed, the reversal is a correction, see above. The database guard allows these four reversal fields to be set once and nothing else. Fixture `reverse-bill.expected.json`.

**Editing customers and suppliers.** `PATCH /customers/{id}` and `PATCH /suppliers/{id}` change only the fields that are sent (an empty text clears a field). An issued invoice keeps the name and address in its snapshot, on screen and in the PDF; drafts and later credit notes take the current details when they are issued. The audit event `customer.updated` / `supplier.updated` holds the old and new value per field, and the retention job blanks it together with the relation. Erased relations are refused (409 `PARTY_ERASED`).

**Removing a customer or supplier on request (migration 043, GDPR art. 17).** `POST /customers/{id}/erase` and `POST /suppliers/{id}/erase` (owner only, page *Relaties*) remove the details without waiting for the retention period. Refused with 409 when the relation has an issued invoice or a purchase bill (`PARTY_IN_RECORDS`: the law requires the record, art. 17(3)(b)), has an accepted quote (`PARTY_QUOTE_ACCEPTED`: an agreement), or during a legal hold (`RETENTION_HOLD`). Drafts and quotes that were not accepted are deleted together with the relation, although they are otherwise kept 7 years. The request only sets `party.erase_requested_at`; the `party_erasure` job (every poll, `Modules/PartyErasure.cs`) checks everything again and erases name, address, e-mail, KVK and VAT number, the quotes with their queued messages, the audit details and the stored API answers. That way the rule of migration 013 stays: no API request can use the erasure path. The audit log keeps `party.erase_requested` (who and when) and `party.erased`, without personal data. Not covered: bank lines, uploaded documents, e-mails already delivered, and backups until they expire.

**Sending invoices by e-mail (migration 021).** `POST /sales-invoices/{id}/email` queues a row in `invoice_email`; the `invoice_mail` job sends it with the stored PDF. Subject and text come from the issued snapshot, so they always match the PDF. The message goes only to the customer's own address, and the request repeats the address the user saw: if it changed, nothing is sent (409 `CUSTOMER_EMAIL_CHANGED`). The sender address stays the configured one, with the business name as label; answers go to the reply address the owner sets per workspace (`PUT /invoice-reply-to`), which is required. A failure that certainly happened before delivery is retried after 2, 4, 8 and 16 minutes; a refusal, or a connection lost during delivery, is not retried, because the customer could receive the invoice twice. One pending message per invoice, at most 100 per workspace per day. The row is append-only; the retention job blanks its two addresses together with the invoice. Sending books nothing in the ledger.

**Deleting a draft.** `DELETE /sales-invoices/{id}` with `If-Match` removes a draft, which has no number and no postings. An issued invoice is refused (409 `IMMUTABLE`, and by the database trigger). The audit event `invoice.draft_deleted` stays.

**Quotes (offertes, migration 024).** `/quotes` with the tables `quote` and `quote_line`. A quote never reaches the ledger, the VAT overview or an invoice number. Amounts use the same calculation as invoices, and the same VAT treatments are blocked. A draft is changed or deleted with `If-Match`; `POST /quotes/{id}/finalize` gives it a number from its own series per quote year (`O2026-0001`) and a snapshot, after which triggers refuse every change. The PDF is drawn from the snapshot each time, so it is always the same file and is not stored. The retention job deletes a quote 7 years after the year of the quote; until then its customer is kept.

**From quote to invoice (migration 025).** `POST /quotes/{id}/accept` and `/decline` record the customer's answer; it can be corrected until there is an invoice, and an expired quote may still be accepted. `POST /quotes/{id}/invoice` (idempotency key) makes one draft invoice from an accepted quote: same lines and amounts, dated today, due by the customer's payment terms. Nothing is booked until that invoice is issued. A quote has at most one invoice; deleting the draft frees the quote again. The retention job keeps such a quote as long as its invoice is not erased.

**Sending a quote by e-mail (migration 026).** `POST /quotes/{id}/email` uses the queue, job, address checks, retries and daily limit of the invoices below. Only a final quote that is not answered and not expired is sent. The retention job deletes the messages together with the quote.

**Payment reminders (migration 022).** `POST /sales-invoices/{id}/reminder` uses the same queue, with `kind = 'reminder'` and the amount the user confirmed. Allowed from the day after the due date while something is owed, at most once every 7 days per invoice. The job compares the amount owed again just before sending; if a payment or credit note changed it, nothing is sent (`failure = 'changed'`). The text is friendly and claims no costs or interest: collection costs from a consumer need the notice and term the law prescribes, which is not built. Reminders are never sent without a user confirming each one.

**Kostenplaatsen (migration 016).** One workspace is one ledger and one VAT return. Projects are kostenplaatsen: a label on revenue (8xxx) and expense (4xxx) lines only. An invoice posts revenue per VAT group *and* kostenplaats (the group base is the sum of line nets, so the split is exact and the VAT is unchanged). A bill posts its expense line on the chosen kostenplaats. A document line without one gets the workspace default (`ALG Algemeen` on signup and on upgrade). A credit note copies the kostenplaatsen of the original lines. Lines posted before 016 have none and show as "zonder kostenplaats" in `GET /reports/profit-and-loss-by-cost-centre`.

**Why a clearing account?** The bank row is booked the moment it is imported, so the bank ledger always equals the statement, whether the row has been matched yet or not. Matching only moves money from 1090 to 1300. Reversing a match moves it back. The statement row itself is never touched, which is how the slice requirement "statement row and audit preserved" is met.

## 5. Decisions

| ID | Decision | Rationale |
|---|---|---|
| D01 | .NET 10 + PostgreSQL + Vue 3 (**confirmed** by the owner on 2026-12-09 after a brief switch to TypeScript) | Matches v1.0. The `decimal` type and strong typing suit accounting code. .NET 10 is an LTS release. |
| D02 | SQL-first migrations (embedded `Migrations/NNN_*.sql`, recorded in `schema_migration`) + Dapper. **EF Core is not used.** | The key guarantees (append-only, balanced entries, closed periods, issued-invoice immutability) must hold for *any* writer: a bug, a script or an admin console. Triggers give that. With SQL-first migrations, the migration file *is* the reviewed contract. Dapper keeps each query visible and reviewable. **Cost:** more SQL to write by hand, and no change tracking. |
| D03 | Cookie session (`bk_sid`, HttpOnly, SameSite=Strict, Secure outside dev) + CSRF header. Only the SHA-256 hash of the token is stored. Passwords use PBKDF2-SHA256 with 210k iterations. | Simple and safe for a first-party SPA. Two-step login (TOTP, RFC 6238) is **required for everyone** (D-SEC-1, `Auth:MfaRequired`, default on): a user without it who gives the right password gets a session that can only reach `/me`, the set-up endpoints and logout (403 `MFA_SETUP_REQUIRED` for everything else, checked per request); turning it off becomes a reset for a new phone that limits the session again. With it set up: the password step gives a 5-minute challenge with 5 attempts instead of a session; codes are accepted once (replay protection, ±1 step drift); 10 single-use recovery codes stored as SHA-256 hashes; the secret is encrypted with ASP.NET Core Data Protection (`DataProtection:KeysPath`). Login rate limiting: 10 failed passwords per e-mail address (also unknown addresses), 100 per client IP and 10 wrong MFA codes per user within 15 minutes lock that key for 15 minutes (429); counters live in PostgreSQL with hashed keys, and are checked before the password is hashed. The owner can reset the two-step login of a member who belongs to that workspace only. Behind a reverse proxy, `ReverseProxy:KnownProxies` makes the IP limit see the real client. |
| D04 | Idempotency-Key is required on every financial command. The key is stored in the same transaction as the work, with an advisory lock per key. A replay returns the **byte-identical** response. | A network retry must never post twice. Tested with 8 parallel retries. |
| D05 | Invoice PDF is rendered once at issue time, from the frozen snapshot, and stored with its hash. | The document the customer received can be reproduced exactly. |

### 5.3 Invariants and where they are enforced

| Invariant | Mechanism | Test |
|---|---|---|
| Journal entries balance | Deferred constraint trigger (`UNBALANCED`, P0003) | `Database_refuses_edits_…` (raw SQL) |
| Posted data is append-only | `forbid_change` triggers on journal_entry, journal_line, document, purchase_bill (except its one-time reversal, 027), tax_fact, audit_event | same |
| Issued invoices are frozen | Trigger on sales_invoice and its lines | same, plus `Issued_invoices_are_frozen_…` |
| No posting into a closed or locked period | Period trigger, and `FOR SHARE` on the period row during posting | `Closed_periods_block_…` |
| Periods do not overlap | `btree_gist` exclusion constraint | schema |
| Allocations and bill payments cannot be edited or deleted (only reversed once) | `allocation_guard` / `bill_payment_guard` triggers (migration 004) | `Database_refuses_changes_to_payments_and_allocations` |
| The same for bookings without an invoice | `bank_booking_guard` trigger (migration 019) | `Competing_bookings_retries_…` |
| Allocations ≤ bank amount, ≤ invoice outstanding | `check allocated_total ≤ |amount|`, and row locks (bank item first, then invoices by id) | both `Competing_allocations_…` tests |
| Gapless invoice numbers | `number_series … FOR UPDATE`, number assigned inside the posting transaction | `Parallel_issuance_…` (15 concurrent) |
| Tenant isolation | `workspace_id` in every query, and the route filter returns 404 | `Another_workspace_cannot_…` |
| Tenant isolation, second layer | Row-level security (migration 011): workspace requests run as role `boekhouding_app` with `app.workspace_id` set (`Db.ForWorkspace`); the `workspace_isolation` policy on all tenant tables (24 since migration 019) hides and refuses other workspaces' rows | `RowLevelSecurityTests` (queries without a workspace filter; a schema guard that fails when a new tenant table lacks RLS; a check that API requests really run as the role) |
| Every revenue/expense line has a kostenplaats; balance-sheet lines never have one | `check_line_cost_centre` trigger (P0004), composite FK to `cost_centre`; the default kostenplaats cannot be deactivated (P0005); cost centres are never deleted | `Database_requires_a_cost_centre_…`, `Cost_centre_rules_…` |

## 6. Operations

- **Startup:** the API applies pending migrations at start (`Database:MigrateOnStartup`). It can also be run once with `--migrate-only`.
- **Migrations are forward-only.** Each migration must keep existing data valid. This is tested by applying `001` alone, inserting data, then upgrading.
- **Backup:** `pg_dump -Fc`. **Restore:** `pg_restore` into an empty database. The test restores a dump and compares every report, the invoice state, the PDF hash and every document's SHA-256, and checks that the triggers still refuse edits after the restore.
- **Background jobs** (migration 012, `Modules/Jobs.cs`): a hosted service in the web process runs idempotent jobs, each under a PostgreSQL advisory lock so only one instance runs a job at a time. `pdf_retry` (every 5 min) creates invoice PDFs that failed at issue time, as the issuing user under RLS, with exponential backoff (2^n minutes, max a day) and at most 10 attempts; the last error stays in `pdf_retry`. `cleanup` (hourly) removes expired sessions, MFA challenges, old login counters, unfinished MFA set-ups and job runs older than 30 days; financial records are never deleted by it. `retention` (daily, migration 013, `Modules/Retention.cs`) erases personal data and content after the retention period (see R-REC-1); the append-only triggers allow exactly those columns, and only when `boekhouding.retention_erase` is on and the role is not `boekhouding_app`, so no API request can use this path. `party_erasure` (every poll, migration 043) removes a relation on request in the same way. Every run is logged in `job_run`. Settings: `Jobs:*`.
- **Accountant export:** CSV files (grootboek, proefbalans, openstaande posten of customers and of suppliers, btw, kostenplaatsen) and `manifest.json` with SHA-256 hashes. All files are read in one REPEATABLE READ snapshot, and a guard prevents formula injection.

## 7. Milestones

| | Scope | Status |
|---|---|---|
| A | Foundation: workspaces, auth, roles, chart of accounts, fiscal year and periods, ledger posting path, audit | **Done** |
| B | Sales: customers, drafts, issuing with particulars check, PDF, full and partial credit notes, VAT treatments gate | **Done** |
| C | Purchases: receipt upload (sniffed type, 10 MB limit), bills with VAT check, duplicate detection, supplier payments | **Done** |
| D | Bank: CSV import with duplicate handling, explainable suggestions, allocation and reversal, reconciliation, reports, export | **Done and verified end to end** |
| E | Reliability and compliance: ~~supplier payments~~ (done), ~~partial credit notes~~ (done), ~~refunds~~ (done), ~~opening open items~~ (done), ~~R-INV-3 warning~~ (done), ~~year-end close~~ (done), ~~MFA~~ (done, required for everyone), ~~login rate limiting~~ (done), ~~RLS as a second layer~~ (done), ~~job runner~~ (done), ~~retention (D-REC-1)~~ (done) | Done |
| F | Launch readiness: bookkeeper review of the fixtures, external security review, hosting and subprocessors (DPA), pricing, real bank feed (PSD2), and authorization before any real data | Planned. **Needs owner authorization.** |

## 8. Verification

The expected results are **derived by hand** from the posting rules in `tests/fixtures/slice.expected.json` *before* any code is run, and the code is then tested against them. A second reviewer should receive only §3, §4.1 and the scenario, derive the numbers independently, and compare them with the fixture.

The table below is the state of 2026-12-10. Later totals are in [HANDOVER.md](../HANDOVER.md#tests).

| Suite | Count | Result (2026-12-10) |
|---|---|---|
| Domain (money, VAT, CSV, export, PDF, file sniffing) | 27 | pass |
| Slice scenario (€1,210 → €484 → €726 → reversal → €1,210, reports) | 1 | pass |
| Safety (idempotency, concurrency, duplicates, isolation, roles, periods, immutability, VAT gates, uploads) | 20 | pass |
| Operations (migration on existing data, backup and restore) | 2 | pass |
| Supplier payments, credit notes, refunds, opening items, invoice deadline, year-end close, MFA, login rate limiting, row-level security, background jobs, retention, mandatory MFA | 41 | pass |
| Browser (Playwright, Chrome, Dutch UI) | 10 | pass |

**Defect found by the new tests:** an idempotent replay returned the same JSON with a *different key order*, because `jsonb` normalizes keys. Fixed in migration `003_idempotency_exact_replay.sql` (column changed to `json`).

**Not yet verified:**
- independent review by a bookkeeper (registeraccountant or AA);
- external security test;
- load beyond 15 concurrent writers;
- real bank exports: camt.053 and MT940 parsers are tested against synthetic files built from the published specifications, not yet against a real export of each bank.

## 9. Open decisions

| ID | Question | Owner | Recommended |
|---|---|---|---|
| D-COA-1 | Map the chart of accounts to RGS (Referentie Grootboekschema) now, or at milestone E? | Owner + bookkeeper | Map at E. Keep the current codes stable. |
| D-VAT-3 | Whole-euro rounding on the return | **Decided 2026-12-27** from the published rule (R-VAT-3) | In the entrepreneur's favour: due down, deductible up, per box |
| D-REC-1 | Retention and erasure policy (7 and 10 years, GDPR) | Owner | **Decided 2026-12-11:** 7 years, 10 for real estate, then automatic erasure of personal data and content; amounts stay. **Changed 2026-12-27:** rent (4100) is also kept 10 years. **Changed 2026-12-29:** rent is kept 7 years again (migration 039). One purchase bill can be kept 10 years without marking its account (migration 040); the longer term counts. |
| D-SEC-1 | Make two-step login mandatory (for owners, or for every member of a workspace) before any real users | Owner | **Decided 2026-12-12:** required for everyone, set up at first login. |
| D-HOST-1 | Hosting region and subprocessors | Owner | **Decided 2026-12-13 and 2026-12-21:** the owner's STRATO VPS in the EU, shared with other sites for synthetic data only; a dedicated VPS and processing agreements before real data. |
| D-BIZ-1 | Pricing and whether prices are shown including VAT | Owner | Show prices including VAT to sole traders |
| D-BANK-1 | Bank connectivity: file import only, or a PSD2 provider | Owner | File import (camt.053, MT940, CSV) until F. Live connections need authorization. |
