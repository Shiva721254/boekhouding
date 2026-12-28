using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

public sealed record BankBookingInput(Guid BankItemId, string? AccountCode, string? Amount, string? Description = null, string? CostCentre = null, string? Date = null);

/// <summary>
/// Books a bank line that belongs to no invoice or bill straight to a ledger account: bank fees, private withdrawals,
/// VAT paid to the Belastingdienst. Import posted the line against 1090; a booking moves it from 1090 to the account.
/// No VAT is posted here: a cost with VAT is a purchase bill, so its input VAT reaches the VAT overview.
/// </summary>
public static class BankBookings
{
    /// <summary>
    /// SQL condition on account "a". Control accounts (debtors, creditors, VAT, bank, equity) keep their own posting paths,
    /// and turnover (the 8000 series) needs an invoice with VAT facts. What remains: expenses, private equity, VAT
    /// settlement and the user's own other accounts, whose revenue type is only for income without VAT (<see cref="Accounts"/>).
    /// </summary>
    public const string AllowedAccountSql = "(a.is_active and (a.system_role is null or a.system_role = 'vat_settlement') and not (a.type = 'revenue' and a.code like '8%'))";

    public static async Task<Recorded> Book(Ctx ctx, BankBookingInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        var description = (input.Description ?? "").Trim();
        if (description.Length > 200) throw AppError.Invalid("De omschrijving is te lang (max. 200 tekens).");
        decimal amount;
        try { amount = Money.Parse(input.Amount); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (amount <= 0) throw AppError.Invalid("Het bedrag moet groter dan 0 zijn.");

        return await Idempotency.Run(ctx, idemKey, "bank.book", input, async (c, tx) =>
        {
            var item = await c.QuerySingleOrDefaultAsync("select * from bank_item where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id = input.BankItemId }, tx)
                ?? throw AppError.NotFound("Banktransactie niet gevonden");
            if ((string)item.review_status != "posted") throw AppError.Conflict("ITEM_NOT_POSTED", "Deze transactie wacht op beoordeling als mogelijk dubbele regel.");
            var incoming = (decimal)item.amount > 0;
            var available = Math.Abs((decimal)item.amount) - (decimal)item.allocated_total;
            if (amount > available)
                throw AppError.Conflict("ALLOCATION_EXCEEDS", $"Je boekt {Money.Str(amount)}, maar er is nog {Money.Str(available)} beschikbaar.", new { available = Money.Str(available) });

            var account = await c.QuerySingleOrDefaultAsync($"select a.id, a.code, a.name, a.type, {AllowedAccountSql} as allowed from account a where a.workspace_id=@ws and a.code=@code",
                new { ws = ctx.WorkspaceId, code = input.AccountCode ?? "" }, tx) ?? throw AppError.Invalid("Kies een grootboekrekening.");
            if (!(bool)account.allowed)
                throw AppError.Conflict("ACCOUNT_NOT_ALLOWED", $"Op {(string)account.code} {(string)account.name} kun je een bankregel niet direct boeken. Koppel de regel aan een factuur, of kies een kostenrekening, privé of btw-afdracht.");
            Guid? costCentre = null;
            if ((string)account.type is "expense" or "revenue")
                costCentre = await CostCentres.ResolveForNewLine(c, tx, ctx.WorkspaceId, input.CostCentre) ?? await CostCentres.Default(c, tx, ctx.WorkspaceId);
            else if (!string.IsNullOrWhiteSpace(input.CostCentre))
                throw AppError.Invalid("Een kostenplaats hoort alleen bij een kosten- of opbrengstenrekening.");

            var id = Guid.NewGuid();
            if (description == "") description = (string)item.description;
            string date = input.Date ?? (string)Rows.Date((object)item.booking_date);
            var clearing = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing");
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(date, $"Bankregel geboekt op {(string)account.code}: {description}", "bank_booking", id, $"bank_booking:{id}",
                Lines(clearing, (Guid)account.id, costCentre, amount, incoming, description)));
            await c.ExecuteAsync(
                """
                insert into bank_booking (workspace_id, id, bank_item_id, account_id, cost_centre_id, amount, description, journal_entry_id, created_by)
                values (@ws,@id,@item,@account,@costCentre,@amount,@description,@entry,@actor)
                """, new { ws = ctx.WorkspaceId, id, item = input.BankItemId, account = (Guid)account.id, costCentre, amount, description, entry = posted.EntryId, actor = ctx.UserId }, tx);
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total + @amount where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = input.BankItemId, amount }, tx);
            await ctx.Audit(c, tx, "bank_booking.created", "bank_booking", id, new { bankItemId = input.BankItemId, account = (string)account.code, amount = Money.Str(amount) });
            return (201, (object)new { bookingId = id, journalEntryId = posted.EntryId, remaining = Money.Str(available - amount) });
        });
    }

    /// <summary>Reverse one booking with its own dated, reasoned entry. The bank row itself stays as it was imported.</summary>
    public static async Task<Recorded> Reverse(Ctx ctx, Guid bookingId, ReverseInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if ((input.Reason ?? "").Trim().Length < 3) throw AppError.Invalid("Geef een reden voor het terugdraaien.");
        if (input.Date is not null && !Sales.IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        return await Idempotency.Run(ctx, idemKey, "bank_booking.reverse", new { bookingId, input.Reason, input.Date }, async (c, tx) =>
        {
            // Lock order as everywhere: the bank item first.
            var itemId = await c.QuerySingleOrDefaultAsync<Guid?>("select bank_item_id from bank_booking where workspace_id=@ws and id=@bookingId", new { ws = ctx.WorkspaceId, bookingId }, tx)
                ?? throw AppError.NotFound("Boeking niet gevonden");
            var itemAmount = await c.QuerySingleAsync<decimal>("select amount from bank_item where workspace_id=@ws and id=@itemId for update", new { ws = ctx.WorkspaceId, itemId }, tx);
            var b = await c.QuerySingleAsync(
                """
                select b.*, a.code from bank_booking b join account a on a.workspace_id=b.workspace_id and a.id=b.account_id
                 where b.workspace_id=@ws and b.id=@bookingId for update of b
                """, new { ws = ctx.WorkspaceId, bookingId }, tx);
            if (b.reversal_entry_id is not null) throw AppError.Conflict("ALREADY_REVERSED", "Deze boeking is al teruggedraaid.");
            decimal amount = b.amount;
            var clearing = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "bank_clearing");
            // The mirror of the booking: same accounts and kostenplaats, debit and credit swapped.
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(input.Date ?? Sales.Today(), $"Boeking op {(string)b.code} teruggedraaid: {input.Reason}",
                "bank_booking_reversal", bookingId, $"bank_booking_reversal:{bookingId}",
                Lines(clearing, (Guid)b.account_id, (Guid?)b.cost_centre_id, amount, itemAmount < 0, input.Reason!), (Guid)b.journal_entry_id));
            await c.ExecuteAsync("update bank_booking set reversal_entry_id=@entry, reversed_at=now(), reversed_by=@actor, reversal_reason=@reason where workspace_id=@ws and id=@bookingId",
                new { ws = ctx.WorkspaceId, bookingId, entry = posted.EntryId, actor = ctx.UserId, reason = input.Reason }, tx);
            await c.ExecuteAsync("update bank_item set allocated_total = allocated_total - @amount where workspace_id=@ws and id=@itemId", new { ws = ctx.WorkspaceId, itemId, amount }, tx);
            await ctx.Audit(c, tx, "bank_booking.reversed", "bank_booking", bookingId, new { amount = Money.Str(amount), reason = input.Reason, reversalEntryId = posted.EntryId });
            return (200, (object)new { bookingId, reversalEntryId = posted.EntryId });
        });
    }

    /// <summary>Clearing to account; <paramref name="debitClearing"/> is true for money received (or for undoing a payment).</summary>
    static List<PostingLine> Lines(Guid clearing, Guid account, Guid? costCentre, decimal amount, bool debitClearing, string description)
    {
        var onClearing = debitClearing ? new PostingLine(clearing, amount, 0, null, description) : new PostingLine(clearing, 0, amount, null, description);
        var onAccount = debitClearing ? new PostingLine(account, 0, amount, null, description, costCentre) : new PostingLine(account, amount, 0, null, description, costCentre);
        return debitClearing ? [onClearing, onAccount] : [onAccount, onClearing];
    }
}
