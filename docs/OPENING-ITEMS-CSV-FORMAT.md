# Openstaande posten importeren: CSV-formaat v1 (`openstaande-posten-csv-v1`)

Used on **Beginbalans → Openstaande posten importeren (CSV)** to bring all unpaid sales invoices (debiteuren) and
purchase bills (crediteuren) from a previous system in one go. Each row is booked exactly like an item entered by hand
(PR #4): debiteur = debit 1300 / credit 0990, crediteur = debit 0990 / credit 1600, no VAT (it was declared in the old system).

## File

- UTF-8 (BOM allowed); Windows-1252 from Excel is converted by the browser.
- Delimiter `;`, quotes `"` (a `"` inside a quoted field is written `""`). Max 5,000 rows, 2 MB.
- Header (case-insensitive): `Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag`
- Empty lines and empty Excel rows (`;;;;;`) are skipped.

| Column | Rule | Example |
|---|---|---|
| Soort | `debiteur` (also `klant`, `verkoop`) or `crediteur` (also `leverancier`, `inkoop`) | `debiteur` |
| Relatie | name of an existing customer/supplier; compared case-insensitively, extra spaces ignored | `Klant Testbedrijf B.V.` |
| Factuurnummer | number in the old system (debiteur) or the supplier's invoice number (crediteur), max 50 | `F-2025-117` |
| Factuurdatum | `dd-mm-jjjj`, before the opening date (first day of the first fiscal year) | `15-12-2025` |
| Vervaldatum | `dd-mm-jjjj`, not before Factuurdatum; **empty** = Factuurdatum + payment terms of the relation (30 days for a new relation) | `14-01-2026` or empty |
| Openstaand bedrag | what is still open, incl. VAT, decimal comma, > 0 | `1.210,00` |

```csv
Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag
debiteur;Klant Testbedrijf B.V.;F-2025-117;15-12-2025;14-01-2026;605,00
crediteur;Kantoorartikelen Test;INK-9931;20-12-2025;;242,00
```

## Two steps, all or nothing

1. `POST /opening-items/import/preview` `{ content, fileName, createMissingParties }` checks every row and writes nothing.
   It returns the rows (with the due date that will be used), every error with its line number, the relations that
   would be created and the effect on 0990 (`suspenseBefore` → `suspenseAfter`).
2. `POST /opening-items/import` (Idempotency-Key required) checks again inside one transaction and books **all rows or
   none**. Any error gives `422 IMPORT_INVALID` with `detail.errors`. A replay with the same key returns the stored answer.

Refused per row: unknown relation (unless `createMissingParties`), two relations with the same name, invoice date on or
after the opening date, a debiteur number already used (in the file or booked before), a supplier invoice number already
booked for that supplier (in the file or before). Importing the same file twice is therefore refused.

`createMissingParties` creates a relation with only its name and 30 days payment terms; complete it later.
The audit log gets one `opening_item.imported` event (file name, SHA-256, counts, totals) plus one `*.created` per new relation.

Not supported in v1: negative amounts (open credit notes / prepayments). Enter those by hand as a bank allocation or ask the bookkeeper.
