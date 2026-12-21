# Bank match suggestions

After a bank import (CSV, camt.053 or MT940) the Bank page proposes, for every line that is not yet fully linked,
the open sales invoice, purchase bill or refund it most likely belongs to. **A proposal books nothing.** The user
ticks the proposals they agree with and presses *geselecteerde koppeling(en) bevestigen*; each confirmation goes
through the existing endpoints (`POST /bank-allocations`, `/bill-payments`, `/refunds`), with their locks, limits and
idempotency.

Code: `Domain/BankMatching.cs` (the rules, no database) and `Modules/BankSuggestions.cs` (loads the open items).

## Scoring

| Evidence | Points | Example |
|---|---|---|
| Invoice number in description or reference | +50 | `F2025117`, `f 2025 117` and `F-2025-117` all match F-2025-117; `F-2025-1170` does not |
| Amount equals what is still open | +30 | €605 against an invoice with €605 open |
| Amount lower than open (partial payment) | +10 | €200 against €605: proposal €200, "na koppeling blijft 405.00 open" |
| Amount higher than open | 0 | proposal is only the open amount; the rest stays on kruisposten (1090) |
| Counterparty IBAN was linked to this relation before (confirmed, not reversed) | +25 | a payment from the same IBAN under another name |
| Name equal (ignoring case, punctuation, B.V./VOF/…) | +20 | `KLANT TESTBEDRIJF BV` = `Klant Testbedrijf B.V.` |
| Name shares a distinctive word (5+ letters, not "groep", "services", …) | +10 | `Testbedrijf Amsterdam` ~ `Klant Testbedrijf` |

Confidence: **hoog** from 70, **middel** from 30. Proposals under 30 are not shown. When two proposals share the top
score neither is *hoog* ("Meerdere voorstellen passen even goed: kies zelf").

## Several invoices in one payment

- Several quoted numbers whose open amounts fit in the payment become one combined proposal.
- For a payer recognised by IBAN or name, open items that add up exactly to the payment (oldest first, at most 12
  items searched) become one combined proposal. Refunds are never combined.

## One invoice, one line

In the overview (`GET /bank-items/suggestions?bankAccountId=`) each open item is proposed for at most one bank line,
strongest line first, so confirming everything at once can never pay an invoice twice. A line whose options were all
taken shows `claimedElsewhere: true`; its own *Koppelen* button still lists every option.
