using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record PreviewInput(Guid BankAccountId, string? FileName, string? Content);
public sealed record AllocationPart(Guid InvoiceId, string? Amount);
public sealed record AllocateInput(Guid BankItemId, string? Date, List<AllocationPart>? Allocations);
public sealed record ReverseInput(string? Reason, string? Date);
public sealed record ResolveInput(string? Decision);

public static class Banking
{
    public static async Task<object> ListAccounts(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync("select id, name, iban from bank_account where workspace_id=@ws order by name", new { ws = ctx.WorkspaceId }));
    }

    /// <summary>Existing (fingerprint#occurrence) keys on this bank account: rows already imported from an overlapping export.</summary>
    static async Task<Dictionary<string, Guid>> FindOverlaps(NpgsqlConnection c, NpgsqlTransaction? tx, Ctx ctx, Guid bankAccountId, List<string> keys)
    {
        var rows = await c.QueryAsync("select id, fingerprint from bank_item where workspace_id=@ws and bank_account_id=@ba and fingerprint = any(@keys) and review_status <> 'discarded'",
            new { ws = ctx.WorkspaceId, ba = bankAccountId, keys = keys.ToArray() }, tx);
        return rows.ToDictionary(r => (string)r.fingerprint, r => (Guid)r.id);
    }

    /// <summary>Step 1: parse and validate; store a preview batch when the file is valid. Nothing is posted.</summary>
    public static async Task<object> Preview(Ctx ctx, PreviewInput input)
    {
        ctx.Require(Permission.Post);
        if (input.Content is null) throw AppError.Invalid("Bestand of bankrekening ontbreekt.");
        if (input.Content.Length > 2_000_000) throw AppError.Invalid("Het bestand is te groot (max. 2 MB).");
        await using var c = await ctx.Db.OpenAsync();
        var accountIban = await c.QuerySingleOrDefaultAsync<string>("select iban from bank_account where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = input.BankAccountId })
            ?? throw AppError.NotFound("Bankrekening niet gevonden");
        var statement = BankStatement.Parse(input.Content);
        var parsed = statement.Result;
        // A bank file names its own account: refuse it for a different bank account (only when ours is a real IBAN).
        var ours = BankStatement.NormalizeIban(accountIban);
        if (statement.AccountIban is { } theirs && BankStatement.LooksLikeIban(ours) && theirs != ours)
            parsed = parsed with { Rows = [], Errors = [new RowError(0, $"Dit afschrift hoort bij rekening {theirs}, niet bij {ours}.")] };
        var dup = await c.QuerySingleOrDefaultAsync("select id, status from bank_import where workspace_id=@ws and bank_account_id=@ba and file_sha256=@sha",
            new { ws = ctx.WorkspaceId, ba = input.BankAccountId, sha = parsed.Sha256 });
        if (dup is not null)
            throw AppError.Conflict("DUPLICATE_FILE", "Dit bestand is al eerder ingelezen voor deze rekening.", new { importId = (Guid)dup.id, status = (string)dup.status });
        var keys = BankCsv.OccurrenceKeys(parsed.Rows);
        var overlaps = await FindOverlaps(c, null, ctx, input.BankAccountId, keys);
        var rows = parsed.Rows.Select((r, i) => new
        {
            rowNo = r.RowNo, bookingDate = r.BookingDate.ToString("yyyy-MM-dd"), amount = Money.Str(r.Amount), counterpartyName = r.CounterpartyName,
            counterpartyIban = r.CounterpartyIban, description = r.Description, bankReference = r.BankReference, possibleDuplicate = overlaps.ContainsKey(keys[i]),
        }).ToList();
        var errors = parsed.Errors.Select(e => new { rowNo = e.RowNo, message = e.Message }).ToList();
        var format = statement.ParserVersion;
        if (errors.Count > 0) return new { importId = (Guid?)null, rows, errors, sha256 = parsed.Sha256, format };
        var importId = await Ledger.Command(ctx, async (cc, tx) =>
        {
            var id = await cc.QuerySingleAsync<Guid>(
                """
                insert into bank_import (workspace_id, bank_account_id, file_name, file_sha256, parser_version, raw_content, row_count, created_by)
                values (@ws,@ba,@name,@sha,@pv,@raw,@n,@actor) returning id
                """, new { ws = ctx.WorkspaceId, ba = input.BankAccountId, name = (input.FileName ?? "afschrift.csv")[..Math.Min(200, (input.FileName ?? "afschrift.csv").Length)],
                    sha = parsed.Sha256, pv = statement.ParserVersion, raw = input.Content, n = parsed.Rows.Count, actor = ctx.UserId }, tx);
            await ctx.Audit(cc, tx, "bank_import.previewed", "bank_import", id, new { rows = parsed.Rows.Count, sha256 = parsed.Sha256, format });
            return id;
        });
        return new { importId = (Guid?)importId, rows, errors, sha256 = parsed.Sha256, format };
    }

    static async Task<Guid> PostItem(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid itemId, Guid bankLedger, string date, decimal amount, string description, string counterparty)
    {
        var clearing = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing");
        var abs = Math.Abs(amount);
        var incoming = amount > 0;
        var r = await Ledger.Post(c, tx, ctx, new PostingCommand(date, $"Bank: {counterparty} {description}".Trim(), "bank_item", itemId, $"bank_item:{itemId}",
        [
            new PostingLine(incoming ? bankLedger : clearing, abs, 0, null, description),
            new PostingLine(incoming ? clearing : bankLedger, 0, abs, null, description),
        ]));
        return r.EntryId;
    }

    /// <summary>Step 2: commit a previewed batch. Rows overlapping an earlier import are held for review, not posted.</summary>
    public static async Task<Recorded> Commit(Ctx ctx, Guid importId, string? idemKey)
    {
        ctx.Require(Permission.Post);
        return await Idempotency.Run(ctx, idemKey, "bank_import.commit", new { importId }, async (c, tx) =>
        {
            var batch = await c.QuerySingleOrDefaultAsync("select * from bank_import where workspace_id=@ws and id=@importId for update", new { ws = ctx.WorkspaceId, importId }, tx)
                ?? throw AppError.NotFound("Import niet gevonden");
            if ((string)batch.status == "committed") throw AppError.Conflict("ALREADY_COMMITTED", "Deze import is al verwerkt.");
            Guid ba = batch.bank_account_id;
            // Lock the bank account so concurrent imports see each other's rows when checking overlap.
            var ledgerAccount = await c.QuerySingleAsync<Guid>("select ledger_account_id from bank_account where workspace_id=@ws and id=@ba for update", new { ws = ctx.WorkspaceId, ba }, tx);
            var parsed = BankStatement.Parse((string)batch.raw_content, (string)batch.parser_version).Result;
            var keys = BankCsv.OccurrenceKeys(parsed.Rows);
            var overlaps = await FindOverlaps(c, tx, ctx, ba, keys);
            int posted = 0, held = 0;
            for (var i = 0; i < parsed.Rows.Count; i++)
            {
                var r = parsed.Rows[i];
                var id = Guid.NewGuid();
                Guid? dupOf = overlaps.TryGetValue(keys[i], out var d) ? d : null;
                Guid? entry = null;
                var date = r.BookingDate.ToString("yyyy-MM-dd");
                if (dupOf is null) { entry = await PostItem(c, tx, ctx, id, ledgerAccount, date, r.Amount, r.Description, r.CounterpartyName); posted++; } else held++;
                await c.ExecuteAsync(
                    """
                    insert into bank_item (workspace_id, id, bank_account_id, import_id, row_no, booking_date, amount, counterparty_name, counterparty_iban, description, bank_reference, fingerprint, review_status, duplicate_of, journal_entry_id)
                    values (@ws,@id,@ba,@importId,@rowNo,@date::date,@amount,@cn,@ci,@desc,@ref,@fp,@status,@dupOf,@entry)
                    """,
                    new { ws = ctx.WorkspaceId, id, ba, importId, rowNo = r.RowNo, date, amount = r.Amount, cn = r.CounterpartyName, ci = r.CounterpartyIban, desc = r.Description,
                        @ref = r.BankReference, fp = keys[i], status = dupOf is null ? "posted" : "possible_duplicate", dupOf, entry }, tx);
            }
            await c.ExecuteAsync("update bank_import set status='committed', committed_at=now() where workspace_id=@ws and id=@importId", new { ws = ctx.WorkspaceId, importId }, tx);
            await ctx.Audit(c, tx, "bank_import.committed", "bank_import", importId, new { posted, heldForReview = held });
            return (200, (object)new { importId, posted, heldForReview = held });
        });
    }

    /// <summary>Operator decision on a possible duplicate: post it as a distinct transaction, or discard it.</summary>
    public static async Task<Recorded> Resolve(Ctx ctx, Guid itemId, string? decision, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (decision is not ("distinct" or "discard")) throw AppError.Invalid("Kies \"distinct\" of \"discard\".");
        return await Idempotency.Run(ctx, idemKey, "bank_item.resolve", new { itemId, decision }, async (c, tx) =>
        {
            var item = await c.QuerySingleOrDefaultAsync("select * from bank_item where workspace_id=@ws and id=@itemId for update", new { ws = ctx.WorkspaceId, itemId }, tx)
                ?? throw AppError.NotFound("Banktransactie niet gevonden");
            if ((string)item.review_status != "possible_duplicate") throw AppError.Conflict("NOT_IN_REVIEW", "Deze transactie wacht niet op beoordeling.");
            if (decision == "discard")
                await c.ExecuteAsync("update bank_item set review_status='discarded' where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId }, tx);
            else
            {
                Guid ba = item.bank_account_id;
                var ledger = await c.QuerySingleAsync<Guid>("select ledger_account_id from bank_account where workspace_id=@ws and id=@ba", new { ws = ctx.WorkspaceId, ba }, tx);
                var entry = await PostItem(c, tx, ctx, itemId, ledger, Rows.Date(item.booking_date), (decimal)item.amount, (string)item.description, (string)item.counterparty_name);
                await c.ExecuteAsync("update bank_item set review_status='posted', journal_entry_id=@entry where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId, entry }, tx);
            }
            await ctx.Audit(c, tx, $"bank_item.duplicate_{decision}", "bank_item", itemId, new { duplicateOf = (Guid?)item.duplicate_of });
            return (200, (object)new { id = itemId, decision });
        });
    }

    public static async Task<object> ListItems(Ctx ctx, Guid? bankAccountId)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var rows = Rows.Many(await c.QueryAsync(
            """
            select id, bank_account_id, booking_date, amount, counterparty_name, counterparty_iban, description, bank_reference,
                   review_status, duplicate_of, allocated_total, journal_entry_id, row_no, import_id
              from bank_item where workspace_id=@ws and (@ba::uuid is null or bank_account_id=@ba)
             order by booking_date desc, row_no
            """, new { ws = ctx.WorkspaceId, ba = bankAccountId }));
        foreach (var r in rows)
        {
            var abs = Math.Abs((decimal)r["amount"]!);
            var alloc = (decimal)r["allocated_total"]!;
            r["unallocated"] = Money.Str(abs - alloc);
            r["match_state"] = (string)r["review_status"]! != "posted" ? r["review_status"] : alloc == 0 ? "unmatched" : alloc < abs ? "partially_matched" : "matched";
        }
        return rows;
    }

    /// <summary>Suggested matches with the evidence behind each score. A suggestion never posts anything.</summary>
    public static async Task<object> Suggest(Ctx ctx, Guid itemId)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var item = await c.QuerySingleOrDefaultAsync("select * from bank_item where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId })
            ?? throw AppError.NotFound("Banktransactie niet gevonden");
        decimal amount = item.amount;
        if ((string)item.review_status != "posted") return Array.Empty<object>();
        if (amount < 0)
        {
            List<object> bills = await Payables.Suggest(ctx, item);
            List<object> refunds = await Refunds.Suggest(ctx, item);
            return bills.Concat(refunds).OrderByDescending(x => (int)x.GetType().GetProperty("score")!.GetValue(x)!).Take(5).ToList();
        }
        var open = await c.QueryAsync(
            $"""
            select i.id, i.number, i.gross_total, p.name as customer_name, o.outstanding
              from sales_invoice i join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
              join ({Sales.OutstandingSql}) o on o.id=i.id
             where i.status='issued' and i.kind in ('invoice','opening_item') and o.outstanding > 0
            """, new { ws = ctx.WorkspaceId });
        var unallocated = amount - (decimal)item.allocated_total;
        var text = $"{(string)item.description} {(string)item.bank_reference}".ToLowerInvariant();
        var cp = ((string)item.counterparty_name).ToLowerInvariant();
        var list = new List<(int Score, object Row)>();
        foreach (var inv in open)
        {
            var reasons = new List<string>(); var score = 0;
            decimal outst = inv.outstanding; string number = inv.number; string name = ((string)inv.customer_name).ToLowerInvariant();
            if (text.Contains(number.ToLowerInvariant())) { score += 50; reasons.Add($"Factuurnummer {number} staat in de omschrijving"); }
            if (outst == unallocated) { score += 30; reasons.Add("Bedrag is gelijk aan het openstaande bedrag"); }
            else if (unallocated < outst) { score += 5; reasons.Add("Bedrag is lager dan het openstaande bedrag (deelbetaling?)"); }
            if (cp.Length > 0 && (name.Contains(cp) || cp.Contains(name))) { score += 20; reasons.Add("Naam tegenpartij komt overeen met de klant"); }
            if (score == 0) continue;
            list.Add((score, new
            {
                kind = "invoice", invoiceId = (Guid)inv.id, number, customerName = (string)inv.customer_name, outstanding = Money.Str(outst), score,
                confidence = score >= 70 ? "hoog" : score >= 30 ? "middel" : "laag", reasons, proposedAmount = Money.Str(Math.Min(outst, unallocated)),
            }));
        }
        return list.OrderByDescending(x => x.Score).Take(5).Select(x => x.Row).ToList();
    }

    /// <summary>
    /// Allocate an incoming bank item to one or more sales invoices, atomically. Locks the bank item first,
    /// then the invoices in id order (consistent order avoids deadlocks). Under those locks: the sum stays
    /// within the unallocated bank amount and each part within the invoice's outstanding amount.
    /// </summary>
    public static async Task<Recorded> Allocate(Ctx ctx, AllocateInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (input.Allocations is null || input.Allocations.Count is 0 or > 50) throw AppError.Invalid("Geef 1 tot 50 toewijzingen.");
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        List<(Guid InvoiceId, decimal Amount)> parts;
        try { parts = input.Allocations.Select(a => (a.InvoiceId, Money.Parse(a.Amount))).ToList(); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (parts.Any(p => p.Amount <= 0)) throw AppError.Invalid("Elk bedrag moet groter dan 0 zijn.");
        if (parts.Select(p => p.InvoiceId).Distinct().Count() != parts.Count) throw AppError.Invalid("Elke factuur mag één keer voorkomen.");

        return await Idempotency.Run(ctx, idemKey, "bank.allocate", input, async (c, tx) =>
        {
            var item = await c.QuerySingleOrDefaultAsync("select * from bank_item where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = input.BankItemId }, tx)
                ?? throw AppError.NotFound("Banktransactie niet gevonden");
            if ((string)item.review_status != "posted") throw AppError.Conflict("ITEM_NOT_POSTED", "Deze transactie wacht op beoordeling als mogelijk dubbele regel.");
            decimal amount = item.amount;
            if (amount <= 0) throw AppError.Conflict("NOT_A_RECEIPT", "Alleen ontvangsten kunnen aan verkoopfacturen worden toegewezen.");
            var available = amount - (decimal)item.allocated_total;
            var total = parts.Sum(p => p.Amount);
            if (total > available)
                throw AppError.Conflict("ALLOCATION_EXCEEDS", $"Je wijst {Money.Str(total)} toe, maar er is nog {Money.Str(available)} beschikbaar.", new { available = Money.Str(available) });

            var ids = parts.Select(p => p.InvoiceId).OrderBy(g => g).ToArray();
            var invs = (await c.QueryAsync("select id, number, customer_id, status, kind from sales_invoice where workspace_id=@ws and id = any(@ids) order by id for update",
                new { ws = ctx.WorkspaceId, ids }, tx)).ToDictionary(r => (Guid)r.id);
            if (invs.Count != ids.Length) throw AppError.NotFound("Factuur niet gevonden");
            var outstanding = (await c.QueryAsync($"{Sales.OutstandingSql} and i.id = any(@ids)", new { ws = ctx.WorkspaceId, ids }, tx))
                .ToDictionary(r => (Guid)r.id, r => (decimal)r.outstanding);
            foreach (var (invoiceId, amt) in parts)
            {
                var inv = invs[invoiceId];
                if ((string)inv.status != "issued" || (string)inv.kind is not ("invoice" or "opening_item")) throw AppError.Conflict("NOT_ALLOCATABLE", "Alleen uitgereikte facturen kunnen worden betaald.");
                if (amt > outstanding[invoiceId])
                    throw AppError.Conflict("EXCEEDS_OUTSTANDING", $"Factuur {(string)inv.number} heeft nog {Money.Str(outstanding[invoiceId])} open; het restant blijft op kruisposten staan.",
                        new { invoiceId, outstanding = Money.Str(outstanding[invoiceId]) });
            }
            var allocKey = Guid.NewGuid();
            var clearing = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing");
            var receivables = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "receivables");
            var lines = new List<PostingLine> { new(clearing, total, 0, null, (string)item.description) };
            lines.AddRange(parts.Select(p => new PostingLine(receivables, 0, p.Amount, (Guid)invs[p.InvoiceId].customer_id, $"Betaling {(string)invs[p.InvoiceId].number}")));
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(input.Date ?? Rows.Date(item.booking_date),
                $"Betaling toegewezen: {string.Join(", ", parts.Select(p => (string)invs[p.InvoiceId].number))}", "allocation", allocKey, $"allocation:{allocKey}", lines));
            var created = new List<Guid>();
            foreach (var (invoiceId, amt) in parts)
            {
                var aid = await c.QuerySingleAsync<Guid>(
                    "insert into allocation (workspace_id, bank_item_id, invoice_id, amount, journal_entry_id, created_by) values (@ws,@item,@inv,@amt,@entry,@actor) returning id",
                    new { ws = ctx.WorkspaceId, item = input.BankItemId, inv = invoiceId, amt, entry = posted.EntryId, actor = ctx.UserId }, tx);
                created.Add(aid);
                await ctx.Audit(c, tx, "allocation.created", "allocation", aid, new { bankItemId = input.BankItemId, invoiceId, amount = Money.Str(amt) });
            }
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total + @total where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = input.BankItemId, total }, tx);
            return (201, (object)new { allocationIds = created, journalEntryId = posted.EntryId, allocated = Money.Str(total), remaining = Money.Str(available - total) });
        });
    }

    /// <summary>Reverse one allocation with its own dated, reasoned entry. The bank row stays reconciled to its statement.</summary>
    public static async Task<Recorded> Reverse(Ctx ctx, Guid allocationId, ReverseInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if ((input.Reason ?? "").Trim().Length < 3) throw AppError.Invalid("Geef een reden voor het terugdraaien.");
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        return await Idempotency.Run(ctx, idemKey, "allocation.reverse", new { allocationId, input.Reason, input.Date }, async (c, tx) =>
        {
            var itemId = await c.QuerySingleOrDefaultAsync<Guid?>("select bank_item_id from allocation where workspace_id=@ws and id=@allocationId", new { ws = ctx.WorkspaceId, allocationId }, tx)
                ?? throw AppError.NotFound("Toewijzing niet gevonden");
            await c.ExecuteAsync("select 1 from bank_item where workspace_id=@ws and id=@itemId for update", new { ws = ctx.WorkspaceId, itemId }, tx);
            var a = await c.QuerySingleAsync("select * from allocation where workspace_id=@ws and id=@allocationId for update", new { ws = ctx.WorkspaceId, allocationId }, tx);
            if (a.reversal_entry_id is not null) throw AppError.Conflict("ALREADY_REVERSED", "Deze toewijzing is al teruggedraaid.");
            var inv = await c.QuerySingleAsync("select number, customer_id from sales_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = (Guid)a.invoice_id }, tx);
            decimal amount = a.amount;
            var date = input.Date ?? Sales.Today();
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(date, $"Toewijzing teruggedraaid ({(string)inv.number}): {input.Reason}", "allocation_reversal", allocationId,
                $"allocation_reversal:{allocationId}",
                [
                    new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "receivables"), amount, 0, (Guid)inv.customer_id, $"Terugdraaiing {(string)inv.number}"),
                    new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing"), 0, amount, null, input.Reason!),
                ], (Guid)a.journal_entry_id));
            await c.ExecuteAsync("update allocation set reversal_entry_id=@entry, reversed_at=now(), reversed_by=@actor, reversal_reason=@reason where workspace_id=@ws and id=@allocationId",
                new { ws = ctx.WorkspaceId, allocationId, entry = posted.EntryId, actor = ctx.UserId, reason = input.Reason }, tx);
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total - @amount where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId, amount }, tx);
            await ctx.Audit(c, tx, "allocation.reversed", "allocation", allocationId, new { amount = Money.Str(amount), reason = input.Reason, reversalEntryId = posted.EntryId });
            return (200, (object)new { allocationId, reversalEntryId = posted.EntryId });
        });
    }

    /// <summary>Statement total versus ledger, and what is still unexplained in clearing.</summary>
    public static async Task<object> Reconciliation(Ctx ctx, Guid bankAccountId)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var ledger = await c.QuerySingleOrDefaultAsync<Guid?>("select ledger_account_id from bank_account where workspace_id=@ws and id=@bankAccountId", new { ws = ctx.WorkspaceId, bankAccountId })
            ?? throw AppError.NotFound("Bankrekening niet gevonden");
        var st = await c.QuerySingleAsync("select coalesce(sum(amount),0)::numeric(19,2) as total, max(booking_date) as last_date from bank_item where workspace_id=@ws and bank_account_id=@bankAccountId and review_status='posted'",
            new { ws = ctx.WorkspaceId, bankAccountId });
        var bal = await c.QuerySingleAsync<decimal>("select coalesce(sum(debit-credit),0)::numeric(19,2) from journal_line where workspace_id=@ws and account_id=@ledger", new { ws = ctx.WorkspaceId, ledger });
        var clearing = await c.QuerySingleAsync<decimal>(
            "select coalesce(sum(l.debit-l.credit),0)::numeric(19,2) from journal_line l join account a on a.workspace_id=l.workspace_id and a.id=l.account_id where l.workspace_id=@ws and a.system_role='bank_clearing'",
            new { ws = ctx.WorkspaceId });
        var review = await c.QuerySingleAsync<int>("select count(*)::int from bank_item where workspace_id=@ws and bank_account_id=@bankAccountId and review_status='possible_duplicate'", new { ws = ctx.WorkspaceId, bankAccountId });
        return new
        {
            statementTotal = (decimal)st.total, lastBookingDate = st.last_date is null ? null : (string)Rows.Date(st.last_date), ledgerBalance = bal,
            difference = Money.Str((decimal)st.total - bal), unresolvedClearing = clearing, itemsAwaitingReview = review,
        };
    }
}
