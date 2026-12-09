# Bank statement CSV format (`boekhouding-csv-v1`)

Real bank exports (ING, Rabobank, ABN AMRO, bunq) each use their own format. They are **not** accepted yet: each one needs a fixture and a parser of its own (decision D-BANK-1). Until then, convert the export to this format.

| Rule | Value |
|---|---|
| Encoding | UTF-8 (a BOM is allowed) |
| Delimiter | `;` (semicolon). Fields may be quoted with `"`, and `""` stands for a literal quote. |
| Line ending | `\n` or `\r\n`. Blank lines are ignored. |
| Header (exact) | `Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie` |
| Datum | `dd-MM-yyyy`, for example `16-03-2026` |
| Bedrag | Dutch notation. A decimal comma with at most 2 decimals. A thousands dot is optional, but only in valid groups (`1.234,56`). Use a minus sign for money going out. **`12.50` is rejected**, because it is ambiguous. |
| Max rows | 5 000 per file |

## Example

```
Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie
16-03-2026;484,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Deelbetaling factuur 2026-0001;REF-0001
18-03-2026;-12,50;NL00TEST0555555555;Bank Test;Kosten zakelijke rekening maart;REF-0002
```

## Import behaviour

1. **Preview** (`POST /bank-imports`) parses the whole file. If any row is invalid, the preview lists the errors and **nothing is stored**.
2. **Same file again** (identical SHA-256) → `409 DUPLICATE_FILE`.
3. Each row gets a fingerprint: date, amount, counterparty IBAN, description and reference, plus an *occurrence number*. Two identical rows in one file (for example, two €25 parking charges) are therefore both kept.
4. A row whose fingerprint and occurrence already exist from an earlier import is **held** as `possible_duplicate`. It is not posted until someone chooses *Is een aparte transactie* (post it) or *Negeren* (discard it). Both choices are audited.
5. **Commit** posts every accepted row: Bank ⇄ 1090 Kruisposten.
