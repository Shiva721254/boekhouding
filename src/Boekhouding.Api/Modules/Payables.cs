using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

public sealed record BillPaymentPart(Guid BillId, string? Amount);
public sealed record PayBillsInput(Guid BankItemId, string? Date, List<BillPaymentPart>? Payments);

/// <summary>
/// Outgoing bank payments allocated to purchase bills. Mirrors receipt allocation:
/// import posts 1090 D / 1000 C, payment posts 1600 D / 1090 C, reversal posts 1090 D / 1600 C.
/// </summary>
public static class Payables
{
    public const string OutstandingSql = """
        select b.id,
          b.gross - coalesce((select sum(p.amount) from bill_payment p where p.workspace_id=b.workspace_id and p.bill_id=b.id and p.reversal_entry_id is null),0) as outstanding
        from purchase_bill b where b.workspace_id=@ws
        """;

    public static string DisplayStatus(decimal outstanding, decimal gross, string dueDate, string today) =>
        outstanding == 0 ? "betaald"
        : string.CompareOrdinal(dueDate, today) < 0 ? "vervallen"
        : outstanding < gross ? "deels betaald"
        : "openstaand";

    public static async Task<object> ListBills(Ctx ctx, string? asOf)
    {
        ctx.Require(Permission.Read);
        if (asOf is not null && !Sales.IsDate(asOf)) throw AppError.Invalid("Ongeldige datum");
        await using var c = await ctx.Db.OpenAsync();
        var rows = Rows.Many(await c.QueryAsync(
            $"""
            select b.id, b.supplier_reference, b.bill_date, b.due_date, b.description, b.vat_code, b.net, b.vat, b.gross, b.document_id,
                   p.name as supplier_name, o.outstanding, cc.code as cost_centre
              from purchase_bill b join party p on p.workspace_id=b.workspace_id and p.id=b.supplier_id
              join ({OutstandingSql}) o on o.id=b.id
              left join cost_centre cc on cc.workspace_id=b.workspace_id and cc.id=b.cost_centre_id
             where b.workspace_id=@ws order by b.bill_date desc, b.supplier_reference
            """, new { ws = ctx.WorkspaceId }));
        foreach (var r in rows)
            r["display_status"] = DisplayStatus((decimal)r["outstanding"]!, (decimal)r["gross"]!, (string)r["due_date"]!, asOf ?? Sales.Today());
        return rows;
    }

    public static async Task<object> GetBill(Ctx ctx, Guid id, string? asOf)
    {
        var all = (List<Dictionary<string, object?>>)await ListBills(ctx, asOf);
        var bill = all.FirstOrDefault(b => (Guid)b["id"]! == id) ?? throw AppError.NotFound("Inkoopfactuur niet gevonden");
        await using var c = await ctx.Db.OpenAsync();
        bill["payments"] = Rows.Many(await c.QueryAsync(
            """
            select p.id, p.amount, p.journal_entry_id, p.reversal_entry_id, p.reversed_at, p.reversal_reason, i.booking_date, i.description as bank_description
              from bill_payment p join bank_item i on i.workspace_id=p.workspace_id and i.id=p.bank_item_id
             where p.workspace_id=@ws and p.bill_id=@id order by p.created_at
            """, new { ws = ctx.WorkspaceId, id }));
        return bill;
    }

    /// <summary>Suggestions for an outgoing bank item, with the evidence behind each score. Never posts.</summary>
    public static async Task<List<object>> Suggest(Ctx ctx, dynamic item)
    {
        await using var c = await ctx.Db.OpenAsync();
        var open = await c.QueryAsync(
            $"""
            select b.id, b.supplier_reference, b.gross, p.name as supplier_name, o.outstanding
              from purchase_bill b join party p on p.workspace_id=b.workspace_id and p.id=b.supplier_id
              join ({OutstandingSql}) o on o.id=b.id where o.outstanding > 0
            """, new { ws = ctx.WorkspaceId });
        var unallocated = -(decimal)item.amount - (decimal)item.allocated_total;
        var text = $"{(string)item.description} {(string)item.bank_reference}".ToLowerInvariant();
        var cp = ((string)item.counterparty_name).ToLowerInvariant();
        var list = new List<(int Score, object Row)>();
        foreach (var b in open)
        {
            var reasons = new List<string>(); var score = 0;
            decimal outst = b.outstanding; string reference = b.supplier_reference; string name = ((string)b.supplier_name).ToLowerInvariant();
            if (reference.Length >= 2 && text.Contains(reference.ToLowerInvariant())) { score += 50; reasons.Add($"Factuurnummer {reference} staat in de omschrijving"); }
            if (outst == unallocated) { score += 30; reasons.Add("Bedrag is gelijk aan het openstaande bedrag"); }
            else if (unallocated < outst) { score += 5; reasons.Add("Bedrag is lager dan het openstaande bedrag (deelbetaling?)"); }
            if (cp.Length > 0 && (name.Contains(cp) || cp.Contains(name))) { score += 20; reasons.Add("Naam tegenpartij komt overeen met de leverancier"); }
            if (score == 0) continue;
            list.Add((score, new
            {
                kind = "bill", billId = (Guid)b.id, number = reference, supplierName = (string)b.supplier_name, outstanding = Money.Str(outst), score,
                confidence = score >= 70 ? "hoog" : score >= 30 ? "middel" : "laag", reasons, proposedAmount = Money.Str(Math.Min(outst, unallocated)),
            }));
        }
        return list.OrderByDescending(x => x.Score).Take(5).Select(x => x.Row).ToList();
    }

    /// <summary>
    /// Allocate an outgoing bank item to one or more bills, atomically. Same lock order as receipts:
    /// bank item first, then bills by id. The sum stays within the unallocated bank amount and each part within the bill's outstanding.
    /// </summary>
    public static async Task<Recorded> Pay(Ctx ctx, PayBillsInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (input.Payments is null || input.Payments.Count is 0 or > 50) throw AppError.Invalid("Geef 1 tot 50 betalingen.");
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        List<(Guid BillId, decimal Amount)> parts;
        try { parts = input.Payments.Select(p => (p.BillId, Money.Parse(p.Amount))).ToList(); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (parts.Any(p => p.Amount <= 0)) throw AppError.Invalid("Elk bedrag moet groter dan 0 zijn.");
        if (parts.Select(p => p.BillId).Distinct().Count() != parts.Count) throw AppError.Invalid("Elke inkoopfactuur mag één keer voorkomen.");

        return await Idempotency.Run(ctx, idemKey, "bill.pay", input, async (c, tx) =>
        {
            var item = await c.QuerySingleOrDefaultAsync("select * from bank_item where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = input.BankItemId }, tx)
                ?? throw AppError.NotFound("Banktransactie niet gevonden");
            if ((string)item.review_status != "posted") throw AppError.Conflict("ITEM_NOT_POSTED", "Deze transactie wacht op beoordeling als mogelijk dubbele regel.");
            decimal amount = item.amount;
            if (amount >= 0) throw AppError.Conflict("NOT_A_PAYMENT", "Alleen uitgaande betalingen kunnen aan inkoopfacturen worden toegewezen.");
            var available = -amount - (decimal)item.allocated_total;
            var total = parts.Sum(p => p.Amount);
            if (total > available)
                throw AppError.Conflict("ALLOCATION_EXCEEDS", $"Je wijst {Money.Str(total)} toe, maar er is nog {Money.Str(available)} beschikbaar.", new { available = Money.Str(available) });

            var ids = parts.Select(p => p.BillId).OrderBy(g => g).ToArray();
            var bills = (await c.QueryAsync("select id, supplier_reference, supplier_id from purchase_bill where workspace_id=@ws and id = any(@ids) order by id for update",
                new { ws = ctx.WorkspaceId, ids }, tx)).ToDictionary(r => (Guid)r.id);
            if (bills.Count != ids.Length) throw AppError.NotFound("Inkoopfactuur niet gevonden");
            var outstanding = (await c.QueryAsync($"{OutstandingSql} and b.id = any(@ids)", new { ws = ctx.WorkspaceId, ids }, tx))
                .ToDictionary(r => (Guid)r.id, r => (decimal)r.outstanding);
            foreach (var (billId, amt) in parts)
                if (amt > outstanding[billId])
                    throw AppError.Conflict("EXCEEDS_OUTSTANDING", $"Inkoopfactuur {(string)bills[billId].supplier_reference} heeft nog {Money.Str(outstanding[billId])} open; het restant blijft op kruisposten staan.",
                        new { billId, outstanding = Money.Str(outstanding[billId]) });

            var key = Guid.NewGuid();
            var clearing = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing");
            var payables = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "payables");
            var lines = parts.Select(p => new PostingLine(payables, p.Amount, 0, (Guid)bills[p.BillId].supplier_id, $"Betaling {(string)bills[p.BillId].supplier_reference}")).ToList();
            lines.Add(new PostingLine(clearing, 0, total, null, (string)item.description));
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(input.Date ?? Rows.Date(item.booking_date),
                $"Betaling inkoopfactuur: {string.Join(", ", parts.Select(p => (string)bills[p.BillId].supplier_reference))}", "bill_payment", key, $"bill_payment:{key}", lines));
            var created = new List<Guid>();
            foreach (var (billId, amt) in parts)
            {
                var pid = await c.QuerySingleAsync<Guid>(
                    "insert into bill_payment (workspace_id, bank_item_id, bill_id, amount, journal_entry_id, created_by) values (@ws,@item,@bill,@amt,@entry,@actor) returning id",
                    new { ws = ctx.WorkspaceId, item = input.BankItemId, bill = billId, amt, entry = posted.EntryId, actor = ctx.UserId }, tx);
                created.Add(pid);
                await ctx.Audit(c, tx, "bill_payment.created", "bill_payment", pid, new { bankItemId = input.BankItemId, billId, amount = Money.Str(amt) });
            }
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total + @total where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = input.BankItemId, total }, tx);
            return (201, (object)new { paymentIds = created, journalEntryId = posted.EntryId, allocated = Money.Str(total), remaining = Money.Str(available - total) });
        });
    }

    /// <summary>Reverse one bill payment with its own dated, reasoned entry. The bank row stays reconciled to its statement.</summary>
    public static async Task<Recorded> Reverse(Ctx ctx, Guid paymentId, ReverseInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if ((input.Reason ?? "").Trim().Length < 3) throw AppError.Invalid("Geef een reden voor het terugdraaien.");
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        return await Idempotency.Run(ctx, idemKey, "bill_payment.reverse", new { paymentId, input.Reason, input.Date }, async (c, tx) =>
        {
            var itemId = await c.QuerySingleOrDefaultAsync<Guid?>("select bank_item_id from bill_payment where workspace_id=@ws and id=@paymentId", new { ws = ctx.WorkspaceId, paymentId }, tx)
                ?? throw AppError.NotFound("Betaling niet gevonden");
            await c.ExecuteAsync("select 1 from bank_item where workspace_id=@ws and id=@itemId for update", new { ws = ctx.WorkspaceId, itemId }, tx);
            var p = await c.QuerySingleAsync("select * from bill_payment where workspace_id=@ws and id=@paymentId for update", new { ws = ctx.WorkspaceId, paymentId }, tx);
            if (p.reversal_entry_id is not null) throw AppError.Conflict("ALREADY_REVERSED", "Deze betaling is al teruggedraaid.");
            var bill = await c.QuerySingleAsync("select supplier_reference, supplier_id from purchase_bill where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = (Guid)p.bill_id }, tx);
            decimal amount = p.amount;
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(input.Date ?? Sales.Today(), $"Betaling teruggedraaid ({(string)bill.supplier_reference}): {input.Reason}",
                "bill_payment_reversal", paymentId, $"bill_payment_reversal:{paymentId}",
                [
                    new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing"), amount, 0, null, input.Reason!),
                    new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "payables"), 0, amount, (Guid)bill.supplier_id, $"Terugdraaiing {(string)bill.supplier_reference}"),
                ], (Guid)p.journal_entry_id));
            await c.ExecuteAsync("update bill_payment set reversal_entry_id=@entry, reversed_at=now(), reversed_by=@actor, reversal_reason=@reason where workspace_id=@ws and id=@paymentId",
                new { ws = ctx.WorkspaceId, paymentId, entry = posted.EntryId, actor = ctx.UserId, reason = input.Reason }, tx);
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total - @amount where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId, amount }, tx);
            await ctx.Audit(c, tx, "bill_payment.reversed", "bill_payment", paymentId, new { amount = Money.Str(amount), reason = input.Reason, reversalEntryId = posted.EntryId });
            return (200, (object)new { paymentId, reversalEntryId = posted.EntryId });
        });
    }
}
