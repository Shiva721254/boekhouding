using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

/// <summary>
/// Proposes which open invoice, bill or refund a bank line belongs to. Read-only: a proposal is booked only when
/// the user confirms it through the existing allocation, bill payment or refund endpoints.
/// The scoring rules live in <see cref="BankMatching"/>.
/// </summary>
public static class BankSuggestions
{
    sealed record Pool(List<MatchCandidate> Invoices, List<MatchCandidate> Bills, List<MatchCandidate> Refunds, Dictionary<string, HashSet<Guid>> KnownIbans);

    static async Task<Pool> Load(NpgsqlConnection c, Ctx ctx)
    {
        var ws = new { ws = ctx.WorkspaceId };
        var invoices = (await c.QueryAsync(
            $"""
            select i.id, i.number, i.customer_id as party_id, p.name as party_name, o.outstanding, i.invoice_date
              from sales_invoice i join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
              join ({Sales.OutstandingSql}) o on o.id=i.id
             where i.status='issued' and i.kind in ('invoice','opening_item') and o.outstanding > 0
            """, ws)).Select<dynamic, MatchCandidate>(r => new MatchCandidate("invoice", (Guid)r.id, (string)r.number, new[] { (string)r.number }, (Guid)r.party_id, (string)r.party_name,
                (decimal)r.outstanding, Day(r.invoice_date))).ToList();
        var bills = (await c.QueryAsync(
            $"""
            select b.id, b.supplier_reference, b.supplier_id as party_id, p.name as party_name, o.outstanding, b.bill_date
              from purchase_bill b join party p on p.workspace_id=b.workspace_id and p.id=b.supplier_id
              join ({Payables.OutstandingSql}) o on o.id=b.id where o.outstanding > 0
            """, ws)).Select<dynamic, MatchCandidate>(r => new MatchCandidate("bill", (Guid)r.id, (string)r.supplier_reference, new[] { (string)r.supplier_reference }, (Guid)r.party_id, (string)r.party_name,
                (decimal)r.outstanding, Day(r.bill_date))).ToList();
        var refunds = (await c.QueryAsync(
            $"""
            select i.id, i.number, i.customer_id as party_id, p.name as party_name, o.outstanding, i.invoice_date,
                   (select string_agg(cn.number, ' ') from sales_invoice cn where cn.workspace_id=i.workspace_id and cn.credits_invoice_id=i.id and cn.status='issued') as credit_numbers
              from sales_invoice i join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
              join ({Sales.OutstandingSql}) o on o.id=i.id where i.kind='invoice' and o.outstanding < 0
            """, ws)).Select<dynamic, MatchCandidate>(r => new MatchCandidate("refund", (Guid)r.id, (string)r.number,
                new[] { (string)r.number }.Concat(((string?)r.credit_numbers ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray(), (Guid)r.party_id, (string)r.party_name,
                -(decimal)r.outstanding, Day(r.invoice_date))).ToList();
        // IBANs seen on confirmed (not reversed) matches: the bank's own record of who pays whom.
        var history = await c.QueryAsync(
            """
            select bi.counterparty_iban as iban, i.customer_id as party_id
              from allocation a join bank_item bi on bi.workspace_id=a.workspace_id and bi.id=a.bank_item_id
              join sales_invoice i on i.workspace_id=a.workspace_id and i.id=a.invoice_id
             where a.workspace_id=@ws and a.reversal_entry_id is null and bi.counterparty_iban <> ''
            union
            select bi.counterparty_iban, b.supplier_id
              from bill_payment bp join bank_item bi on bi.workspace_id=bp.workspace_id and bi.id=bp.bank_item_id
              join purchase_bill b on b.workspace_id=bp.workspace_id and b.id=bp.bill_id
             where bp.workspace_id=@ws and bp.reversal_entry_id is null and bi.counterparty_iban <> ''
            union
            select bi.counterparty_iban, i.customer_id
              from refund r join bank_item bi on bi.workspace_id=r.workspace_id and bi.id=r.bank_item_id
              join sales_invoice i on i.workspace_id=r.workspace_id and i.id=r.invoice_id
             where r.workspace_id=@ws and r.reversal_entry_id is null and bi.counterparty_iban <> ''
            """, ws);
        var known = new Dictionary<string, HashSet<Guid>>();
        foreach (var h in history)
        {
            var iban = BankMatching.NormalizeIban((string)h.iban);
            if (!known.TryGetValue(iban, out var set)) known[iban] = set = [];
            set.Add((Guid)h.party_id);
        }
        return new Pool(invoices, bills, refunds, known);
    }

    static DateOnly Day(object value) => DateOnly.ParseExact(Rows.Date(value), "yyyy-MM-dd");

    static List<MatchSuggestion> For(dynamic item, Pool pool, int take)
    {
        decimal amount = item.amount;
        var unallocated = Math.Abs(amount) - (decimal)item.allocated_total;
        var line = new MatchLine(unallocated, $"{(string)item.description} {(string)item.bank_reference}", (string)item.counterparty_name, (string)item.counterparty_iban);
        var candidates = amount > 0 ? pool.Invoices : pool.Bills.Concat(pool.Refunds);
        return BankMatching.Suggest(line, candidates, pool.KnownIbans, take);
    }

    /// <summary>The JSON shape the UI and tests read. Single proposals keep the fields they always had; <c>parts</c> lists every item.</summary>
    static object Json(MatchSuggestion s)
    {
        var first = s.Parts[0].Candidate;
        var number = string.Join(", ", s.Parts.Select(p => p.Candidate.Number));
        var outstanding = Money.Str(s.Parts.Sum(p => p.Candidate.Open));
        var parts = s.Parts.Select(p => new { id = p.Candidate.Id, number = p.Candidate.Number, outstanding = Money.Str(p.Candidate.Open), amount = Money.Str(p.Amount) }).ToList();
        return s.Kind switch
        {
            "bill" => new { kind = "bill", key = s.Key, billId = first.Id, number, supplierName = first.PartyName, outstanding, score = s.Score, confidence = s.Confidence, reasons = s.Reasons, proposedAmount = Money.Str(s.Total), parts } as object,
            _ => new { kind = s.Kind, key = s.Key, invoiceId = first.Id, number, customerName = first.PartyName, outstanding, score = s.Score, confidence = s.Confidence, reasons = s.Reasons, proposedAmount = Money.Str(s.Total), parts },
        };
    }

    /// <summary>Up to five proposals for one bank line, best first.</summary>
    public static async Task<object> ForItem(Ctx ctx, Guid itemId)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var item = await c.QuerySingleOrDefaultAsync("select * from bank_item where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId })
            ?? throw AppError.NotFound("Banktransactie niet gevonden");
        if ((string)item.review_status != "posted") return Array.Empty<object>();
        var pool = await Load(c, ctx);
        return ((List<MatchSuggestion>)For(item, pool, 5)).Select(Json).ToList();
    }

    /// <summary>
    /// The best proposal for every bank line that still has something to explain (after an import: review them all at once).
    /// Each open item is proposed for at most one line, strongest first, so confirming them all never over-allocates an invoice.
    /// </summary>
    public static async Task<object> ForAccount(Ctx ctx, Guid? bankAccountId)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var items = (await c.QueryAsync(
            """
            select * from bank_item where workspace_id=@ws and (@ba::uuid is null or bank_account_id=@ba)
               and review_status='posted' and allocated_total < abs(amount)
             order by booking_date, row_no
            """, new { ws = ctx.WorkspaceId, ba = bankAccountId })).ToList();
        var pool = await Load(c, ctx);
        var proposals = items.Select(i => (Item: i, Options: (List<MatchSuggestion>)For(i, pool, 5))).ToList();
        // Greedy by score: the strongest line claims its items first; a weaker line falls back to its next option.
        var claimed = new HashSet<Guid>();
        var chosen = new Dictionary<Guid, (MatchSuggestion? Best, int Others, bool ClaimedElsewhere)>();
        foreach (var p in proposals.OrderByDescending(p => p.Options.Count > 0 ? p.Options[0].Score : -1))
        {
            var best = p.Options.FirstOrDefault(o => o.Parts.All(x => !claimed.Contains(x.Candidate.Id)));
            if (best is not null) foreach (var x in best.Parts) claimed.Add(x.Candidate.Id);
            chosen[(Guid)p.Item.id] = (best, p.Options.Count - (best is null ? 0 : 1), best is null && p.Options.Count > 0);
        }
        return proposals.Select(p =>
        {
            var (best, others, claimedElsewhere) = chosen[(Guid)p.Item.id];
            decimal amount = p.Item.amount;
            return new
            {
                bankItemId = (Guid)p.Item.id, bookingDate = Rows.Date(p.Item.booking_date), amount = Money.Str(amount), counterpartyName = (string)p.Item.counterparty_name,
                description = (string)p.Item.description, unallocated = Money.Str(Math.Abs(amount) - (decimal)p.Item.allocated_total),
                suggestion = best is null ? null : Json(best), otherOptions = others, claimedElsewhere,
            };
        }).ToList();
    }
}
