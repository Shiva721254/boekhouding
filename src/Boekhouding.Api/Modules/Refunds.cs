using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

public sealed record RefundInput(Guid BankItemId, Guid InvoiceId, string? Amount, string? Date);

/// <summary>
/// Paying back a customer's credit balance (a credit note on an invoice that was already paid).
/// Refund posts 1300 Debiteuren D / 1090 Kruisposten C; a reversal posts the opposite.
/// </summary>
public static class Refunds
{
    public static async Task<Recorded> Refund(Ctx ctx, RefundInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        decimal amount;
        try { amount = Money.Parse(input.Amount); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (amount <= 0) throw AppError.Invalid("Het bedrag moet groter dan 0 zijn.");

        return await Idempotency.Run(ctx, idemKey, "invoice.refund", input, async (c, tx) =>
        {
            // Lock order as everywhere: bank item first, then the invoice.
            var item = await c.QuerySingleOrDefaultAsync("select * from bank_item where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = input.BankItemId }, tx)
                ?? throw AppError.NotFound("Banktransactie niet gevonden");
            if ((string)item.review_status != "posted") throw AppError.Conflict("ITEM_NOT_POSTED", "Deze transactie wacht op beoordeling als mogelijk dubbele regel.");
            if ((decimal)item.amount >= 0) throw AppError.Conflict("NOT_A_PAYMENT", "Alleen een uitgaande betaling kan een terugbetaling zijn.");
            var available = -(decimal)item.amount - (decimal)item.allocated_total;
            if (amount > available)
                throw AppError.Conflict("ALLOCATION_EXCEEDS", $"Je wijst {Money.Str(amount)} toe, maar er is nog {Money.Str(available)} beschikbaar.", new { available = Money.Str(available) });
            var inv = await c.QuerySingleOrDefaultAsync("select id, number, customer_id, kind, status from sales_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = input.InvoiceId }, tx)
                ?? throw AppError.NotFound("Factuur niet gevonden");
            if ((string)inv.kind != "invoice" || (string)inv.status != "issued") throw AppError.Conflict("NOTHING_TO_REFUND", "Op deze factuur hoeft niets te worden terugbetaald.");
            var outstanding = await c.QuerySingleAsync<decimal>($"select outstanding from ({Sales.OutstandingSql}) o where o.id=@id", new { ws = ctx.WorkspaceId, id = input.InvoiceId }, tx);
            if (outstanding >= 0) throw AppError.Conflict("NOTHING_TO_REFUND", "Op deze factuur hoeft niets te worden terugbetaald.");
            if (amount > -outstanding)
                throw AppError.Conflict("EXCEEDS_REFUNDABLE", $"Op factuur {(string)inv.number} hoeft nog {Money.Str(-outstanding)} te worden terugbetaald.", new { refundable = Money.Str(-outstanding) });

            var key = Guid.NewGuid();
            string date = input.Date ?? (string)Rows.Date((object)item.booking_date);
            List<PostingLine> lines =
            [
                new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "receivables"), amount, 0, (Guid)inv.customer_id, $"Terugbetaling {(string)inv.number}"),
                new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing"), 0, amount, null, (string)item.description),
            ];
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(date, $"Terugbetaling factuur {(string)inv.number}", "refund", key, $"refund:{key}", lines));
            var rid = await c.QuerySingleAsync<Guid>(
                "insert into refund (workspace_id, bank_item_id, invoice_id, amount, journal_entry_id, created_by) values (@ws,@item,@inv,@amount,@entry,@actor) returning id",
                new { ws = ctx.WorkspaceId, item = input.BankItemId, inv = input.InvoiceId, amount, entry = posted.EntryId, actor = ctx.UserId }, tx);
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total + @amount where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = input.BankItemId, amount }, tx);
            await CashBasis.Settle(c, tx, ctx, input.InvoiceId, new(posted.EntryId, (string)Rows.Date((object)item.booking_date), input.Date));
            await ctx.Audit(c, tx, "refund.created", "refund", rid, new { bankItemId = input.BankItemId, invoiceId = input.InvoiceId, amount = Money.Str(amount) });
            return (201, (object)new { refundId = rid, journalEntryId = posted.EntryId, remaining = Money.Str(available - amount) });
        });
    }

    public static async Task<Recorded> Reverse(Ctx ctx, Guid refundId, ReverseInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if ((input.Reason ?? "").Trim().Length < 3) throw AppError.Invalid("Geef een reden voor het terugdraaien.");
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        return await Idempotency.Run(ctx, idemKey, "refund.reverse", new { refundId, input.Reason, input.Date }, async (c, tx) =>
        {
            var itemId = await c.QuerySingleOrDefaultAsync<Guid?>("select bank_item_id from refund where workspace_id=@ws and id=@refundId", new { ws = ctx.WorkspaceId, refundId }, tx)
                ?? throw AppError.NotFound("Terugbetaling niet gevonden");
            var paidBack = (string)Rows.Date((await c.ExecuteScalarAsync<object>("select booking_date from bank_item where workspace_id=@ws and id=@itemId for update", new { ws = ctx.WorkspaceId, itemId }, tx))!);
            var r = await c.QuerySingleAsync("select * from refund where workspace_id=@ws and id=@refundId for update", new { ws = ctx.WorkspaceId, refundId }, tx);
            if (r.reversal_entry_id is not null) throw AppError.Conflict("ALREADY_REVERSED", "Deze terugbetaling is al teruggedraaid.");
            var inv = await c.QuerySingleAsync("select number, customer_id from sales_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = (Guid)r.invoice_id }, tx);
            decimal amount = r.amount;
            var date = input.Date ?? Sales.Today();
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(date, $"Terugbetaling teruggedraaid ({(string)inv.number}): {input.Reason}",
                "refund_reversal", refundId, $"refund_reversal:{refundId}",
                [
                    new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing"), amount, 0, null, input.Reason!),
                    new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "receivables"), 0, amount, (Guid)inv.customer_id, $"Terugdraaiing terugbetaling {(string)inv.number}"),
                ], (Guid)r.journal_entry_id));
            await c.ExecuteAsync("update refund set reversal_entry_id=@entry, reversed_at=now(), reversed_by=@actor, reversal_reason=@reason where workspace_id=@ws and id=@refundId",
                new { ws = ctx.WorkspaceId, refundId, entry = posted.EntryId, actor = ctx.UserId, reason = input.Reason }, tx);
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total - @amount where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId, amount }, tx);
            await CashBasis.Settle(c, tx, ctx, (Guid)r.invoice_id, new(posted.EntryId, paidBack, date));
            await ctx.Audit(c, tx, "refund.reversed", "refund", refundId, new { amount = Money.Str(amount), reason = input.Reason, reversalEntryId = posted.EntryId });
            return (200, (object)new { refundId, reversalEntryId = posted.EntryId });
        });
    }
}
