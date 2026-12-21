# Bank statement formats

The bank import reads three formats. It detects the format from the **content** of the file, not from its name, and stores the parser it used on the import (`parser_version`), so the commit step reads the file exactly as the preview did.

| Format | `parser_version` | Typical file | Where it comes from |
|---|---|---|---|
| ISO 20022 **camt.053** (versions .001.02 to .001.13) | `camt053-v1` | `.xml` | Every Dutch bank (ING, Rabobank, ABN AMRO, bunq, ASN, Triodos) offers it as the standard daily statement. **Preferred.** |
| SWIFT **MT940** | `mt940-v1` | `.sta`, `.940`, `.txt` | Older but still widely offered. |
| Our CSV template | `boekhouding-csv-v1` | `.csv` | For any other source: convert the export to the template below. |

## camt.053 and MT940: what is read

| Field in the app | camt.053 | MT940 |
|---|---|---|
| Account (checked) | `Stmt/Acct/Id/IBAN` | `:25:` (an IBAN, a trailing `EUR` is ignored) |
| Booking date | `Ntry/BookgDt` (`Dt` or `DtTm`) | `:61:` entry date (MMDD) if present, else the value date |
| Amount and sign | `Ntry/Amt` + `CdtDbtInd` (CRDT +, DBIT −) | `:61:` C / D, and RC (reversed credit, −) / RD (reversed debit, +) |
| Counterparty name and IBAN | `TxDtls/RltdPties`: the debtor for money in, the creditor for money out (`Nm` or `Pty/Nm`) | `:86:` `/CNTP/account/BIC/name/city/`, or `/IBAN/` and `/NAME/` |
| Description | `RmtInf/Ustrd`, else the structured reference, else `AddtlTxInf` / `AddtlNtryInf` | `:86:` `/REMI/` (USTD or STRD), else the free text of `:86:` |
| Reference | `AcctSvcrRef`, else the end-to-end id | bank reference after `//` in `:61:`, else `/EREF/`, else the customer reference |

Rules:

- **EUR only.** Any other currency, on the account, a balance or an entry, makes the whole file invalid.
- **Only booked entries.** camt.053 entries with status PDNG or INFO are skipped.
- **One row per booked entry.** A batch (one entry with several transactions, for example a salary run) stays one row with the booked total and is described as `Verzamelboeking (n posten)`.
- **Balance check.** For every statement in the file, opening balance (camt `OPBD` or `PRCD`, MT940 `:60F:`/`:60M:`) plus the entries must equal the closing balance (`CLBD`, `:62F:`/`:62M:`). A file that fails this is probably cut off and is refused.
- **Right account.** When the bank account in the app has a real IBAN, a file for another IBAN is refused. A file with statements for more than one account is refused.
- **Safe XML.** DTDs and external entities are refused.
- **Encoding.** The browser reads the file as UTF-8. MT940 uses the SWIFT character set (plain ASCII), so this only matters for accented names in camt.053, which is UTF-8 by definition.

Overlap detection (below) compares date, amount, counterparty IBAN, description and reference. The same transaction imported once as CSV and once as camt.053 usually has a different description, so it is **not** recognised as a duplicate across formats: stick to one format per bank account.

The fixtures in `tests/fixtures/bank/` are synthetic. Before relying on a specific bank, import one real export in a test workspace and compare the totals with the bank's own statement.

# CSV template (`boekhouding-csv-v1`)

For a source that offers neither camt.053 nor MT940, convert the export to this format.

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

These steps are the same for all three formats.

1. **Preview** (`POST /bank-imports`) parses the whole file and reports the detected `format`. If any row is invalid, the preview lists the errors and **nothing is stored**.
2. **Same file again** (identical SHA-256) → `409 DUPLICATE_FILE`.
3. Each row gets a fingerprint: date, amount, counterparty IBAN, description and reference, plus an *occurrence number*. Two identical rows in one file (for example, two €25 parking charges) are therefore both kept.
4. A row whose fingerprint and occurrence already exist from an earlier import is **held** as `possible_duplicate`. It is not posted until someone chooses *Is een aparte transactie* (post it) or *Negeren* (discard it). Both choices are audited.
5. **Commit** posts every accepted row: Bank ⇄ 1090 Kruisposten.
