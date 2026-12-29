using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record CashBasisStartInput(string? StartsOn);
public sealed record CashBasisEndInput(string? InvoiceFrom);

/// <summary>What happened to the money on an invoice: the entry, the date of the receipt, and the date for a correction.</summary>
internal sealed record CashEvent(Guid EntryId, string Date, string? CorrectionDate = null);

/// <summary>
/// VAT on the cash basis (kasstelsel): the VAT on an invoice waits on its own account and becomes due when the customer pays.
/// Input VAT and reverse-charged sales follow the invoice, as on the invoice basis.
/// </summary>
public static class CashBasis
{
    const string SourceType = "vat_receipt";

    static string Nl(string iso) => string.Join('-', iso.Split('-').Reverse());

    internal static Task<bool> Applies(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string date) => c.ExecuteScalarAsync<bool>(
        "select exists(select 1 from cash_basis_period where workspace_id=@ws and starts_on <= @date::date and (invoice_from is null or invoice_from > @date::date))", new { ws, date }, tx);

    /// <summary>Does VAT on this invoice wait for the payment? A credit note follows its invoice.</summary>
    internal static async Task<bool> WaitsForPayment(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, InvoiceCalc k, string invoiceDate, Guid? credits) => credits is null
        ? k.Groups.Any(g => g.RateBp > 0) && await Applies(c, tx, ws, invoiceDate)
        : await c.QuerySingleAsync<bool>("select vat_on_receipt from sales_invoice where workspace_id=@ws and id=@credits", new { ws, credits }, tx);

    // ------------------------------------------------------------ settings

    public static async Task<object> Get(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return new
        {
            active = await Applies(c, null, ctx.WorkspaceId, Sales.Today()),
            periods = Rows.Many(await c.QueryAsync("select id, starts_on, invoice_from from cash_basis_period where workspace_id=@ws order by starts_on", new { ws = ctx.WorkspaceId })),
        };
    }

    public static async Task<object> Start(Ctx ctx, CashBasisStartInput input)
    {
        ctx.Require(Permission.ManageSettings);
        var from = FirstOfQuarter(input.StartsOn);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var last = await Latest(c, tx, ctx);
            if (last is { InvoiceFrom: null }) throw AppError.Conflict("CASH_BASIS_ACTIVE", "Je gebruikt het kasstelsel al.");
            if (last is not null && string.CompareOrdinal(from, last.InvoiceFrom) < 0) throw AppError.Invalid($"Kies een datum vanaf {Nl(last.InvoiceFrom!)}.");
            await RequireNoInvoicesFrom(c, tx, ctx, from);
            var id = await c.QuerySingleAsync<Guid>("insert into cash_basis_period (workspace_id, starts_on, created_by) values (@ws,@from::date,@actor) returning id",
                new { ws = ctx.WorkspaceId, from, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, "cash_basis.started", "cash_basis_period", id, new { startsOn = from });
            return (object)new { id, startsOn = from };
        });
    }

    public static async Task<object> End(Ctx ctx, Guid id, CashBasisEndInput input)
    {
        ctx.Require(Permission.ManageSettings);
        var from = FirstOfQuarter(input.InvoiceFrom);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var running = await RequireRunning(c, tx, ctx, id);
            if (string.CompareOrdinal(from, running.StartsOn) <= 0) throw AppError.Invalid($"Deze datum moet na de ingangsdatum liggen ({Nl(running.StartsOn)}).");
            await RequireNoInvoicesFrom(c, tx, ctx, from);
            await c.ExecuteAsync("update cash_basis_period set invoice_from=@from::date where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id, from }, tx);
            await ctx.Audit(c, tx, "cash_basis.ended", "cash_basis_period", id, new { invoiceFrom = from });
            return (object)new { id, invoiceFrom = from };
        });
    }

    /// <summary>Removes a period that was entered by mistake; refused once an invoice was issued in it.</summary>
    public static async Task<object> Remove(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.ManageSettings);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var running = await RequireRunning(c, tx, ctx, id);
            await RequireNoInvoicesFrom(c, tx, ctx, running.StartsOn);
            await c.ExecuteAsync("delete from cash_basis_period where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id }, tx);
            await ctx.Audit(c, tx, "cash_basis.removed", "cash_basis_period", id, new { startsOn = running.StartsOn });
            return (object)new { id, removed = true };
        });
    }

    sealed record Period(Guid Id, string StartsOn, string? InvoiceFrom);

    static async Task<Period?> Latest(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx) =>
        await c.QuerySingleOrDefaultAsync("select id, starts_on, invoice_from from cash_basis_period where workspace_id=@ws order by starts_on desc limit 1", new { ws = ctx.WorkspaceId }, tx) is { } r
            ? new Period((Guid)r.id, (string)Rows.Date(r.starts_on), r.invoice_from is null ? null : (string)Rows.Date(r.invoice_from)) : null;

    static async Task<Period> RequireRunning(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id) =>
        await Latest(c, tx, ctx) is { InvoiceFrom: null } p && p.Id == id ? p : throw AppError.NotFound("Deze periode met het kasstelsel loopt niet (meer).");

    // Issuing an invoice takes a share lock on the same row, so the basis cannot change while one is issued.
    static Task Lock(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx) =>
        c.ExecuteAsync("select 1 from workspace where id=@ws for update", new { ws = ctx.WorkspaceId }, tx);

    /// <summary>A return covers a month, a quarter or a year, so a change on the first day of a quarter never splits a month or quarter.</summary>
    static string FirstOfQuarter(string? date) =>
        Sales.IsDate(date) && DateOnly.ParseExact(date!, "yyyy-MM-dd") is { Day: 1 } d && d.Month % 3 == 1 ? date!
            : throw AppError.Invalid("Kies de eerste dag van een kwartaal: 1 januari, 1 april, 1 juli of 1 oktober.");

    static async Task RequireNoInvoicesFrom(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, string from)
    {
        var exists = await c.ExecuteScalarAsync<bool>(
            """
            select exists(select 1 from sales_invoice i join journal_entry e on e.workspace_id=i.workspace_id and e.id=i.journal_entry_id
              where i.workspace_id=@ws and i.status='issued' and i.kind in ('invoice','opening_item') and e.posting_date >= @from::date)
            """, new { ws = ctx.WorkspaceId, from }, tx);
        if (exists) throw AppError.Conflict("INVOICES_EXIST", $"Vanaf {Nl(from)} staan er al facturen of openstaande posten in de boeken. Kies een latere datum.");
    }

    /// <summary>The app cannot know whether the old books already declared the VAT on an open invoice.</summary>
    internal const string OpeningItemRefused = "Je gebruikt het kasstelsel. Over een openstaande verkoopfactuur uit je vorige administratie moet je misschien nog btw betalen zodra de klant betaalt. Dat kan de app nog niet; vraag je boekhouder hoe je deze factuur overneemt.";

    internal static async Task RequireOpeningItemsAllowed(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string openingDate)
    {
        if (await Applies(c, tx, ws, openingDate)) throw AppError.Conflict("CASH_BASIS_OPENING_ITEM", OpeningItemRefused);
    }

    // ------------------------------------------------------------ VAT that becomes due

    sealed record Change(string VatCode, decimal Base, decimal Vat);

    /// <summary>
    /// Compares the VAT that should be due, given what the customer paid, with what was declared so far, and books the
    /// difference. Called after every payment, refund, reversal and credit note, with the invoice row locked.
    /// </summary>
    internal static async Task Settle(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid invoiceId, CashEvent e)
    {
        var inv = await c.QuerySingleAsync("select number, vat_on_receipt from sales_invoice where workspace_id=@ws and id=@invoiceId", new { ws = ctx.WorkspaceId, invoiceId }, tx);
        if (!(bool)inv.vat_on_receipt) return;
        var changes = await Changes(c, tx, ctx.WorkspaceId, invoiceId);
        if (changes.Count == 0) return;
        var (date, corrects) = await VatDate(c, tx, ctx.WorkspaceId, e);
        var due = changes.Sum(x => x.Vat);
        var entry = due == 0 ? e.EntryId : await Book(c, tx, ctx, invoiceId, (string)inv.number, due, date, e.EntryId);
        foreach (var x in changes)
            await c.ExecuteAsync(
                """
                insert into tax_fact (workspace_id, source_type, source_id, journal_entry_id, tax_date, vat_code, rubric, base, vat, rule_version, corrects_date)
                values (@ws,@SourceType,@invoiceId,@entry,@date::date,@VatCode,@rubric,@Base,@Vat,@rule,@corrects::date)
                """, new { ws = ctx.WorkspaceId, SourceType, invoiceId, entry, date, x.VatCode, rubric = Vat.Treatments[x.VatCode].SalesRubric, x.Base, x.Vat, rule = Vat.RuleVersion, corrects }, tx);
    }

    static async Task<List<Change>> Changes(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, Guid invoiceId)
    {
        var t = await c.QuerySingleAsync<(decimal Gross, decimal Credited, decimal Received)>(
            """
            select i.gross_total,
                   -coalesce((select sum(n.gross_total) from sales_invoice n where n.workspace_id=@ws and n.credits_invoice_id=i.id and n.status='issued'),0),
                   coalesce((select sum(a.amount) from allocation a where a.workspace_id=@ws and a.invoice_id=i.id and a.reversal_entry_id is null),0)
                   - coalesce((select sum(r.amount) from refund r where r.workspace_id=@ws and r.invoice_id=i.id and r.reversal_entry_id is null),0)
              from sales_invoice i where i.workspace_id=@ws and i.id=@invoiceId
            """, new { ws, invoiceId }, tx);
        var share = new CashBasisShare(t.Gross - t.Credited, t.Credited, t.Received);
        var groups = await c.QueryAsync<(string Code, decimal Base, decimal Vat, decimal CreditedBase, decimal CreditedVat)>(
            $"""
            select vat_code, sum(base), sum(vat), -coalesce(sum(base) filter (where credit),0), -coalesce(sum(vat) filter (where credit),0)
              from ({Sales.IssuedGroupsSql}) g group by vat_code order by vat_code
            """, new { ws, id = invoiceId }, tx);
        var declared = (await c.QueryAsync<(string Code, decimal Base, decimal Vat)>(
            "select vat_code, sum(base), sum(vat) from tax_fact where workspace_id=@ws and source_type=@SourceType and source_id=@invoiceId group by vat_code", new { ws, SourceType, invoiceId }, tx))
            .ToDictionary(d => d.Code);
        return groups.Where(g => Vat.Treatments[g.Code].RateBp > 0).Select(g =>
        {
            var before = declared.GetValueOrDefault(g.Code);
            return new Change(g.Code, share.Of(g.Base, g.CreditedBase) - before.Base, share.Of(g.Vat, g.CreditedVat) - before.Vat);
        }).Where(x => x.Base != 0 || x.Vat != 0).ToList();
    }

    /// <summary>The day the money came in. When the return over that day is already filed, it is a correction on a later day.</summary>
    static async Task<(string Date, string? Corrects)> VatDate(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, CashEvent e)
    {
        if (!await VatCorrections.IsFiled(c, tx, ws, e.Date)) return (e.Date, null);
        var later = e.CorrectionDate is { } d && string.CompareOrdinal(d, e.Date) > 0 ? d : Sales.Today();
        return (later, e.Date);
    }

    static async Task<Guid> Book(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid invoiceId, string number, decimal due, string date, Guid trigger)
    {
        var text = due > 0 ? $"Btw verschuldigd door betaling van factuur {number}" : $"Btw niet meer verschuldigd op factuur {number}";
        return (await Ledger.Post(c, tx, ctx, new PostingCommand(date, text, SourceType, invoiceId, $"{SourceType}:{trigger}:{invoiceId}",
        [
            new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "vat_deferred"), Math.Max(due, 0), Math.Max(-due, 0), null, text),
            new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "vat_output"), Math.Max(-due, 0), Math.Max(due, 0), null, text),
        ]))).EntryId;
    }

    /// <summary>VAT on invoices that were not paid yet at the end of this day.</summary>
    internal static Task<decimal> Waiting(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string asOf) => c.QuerySingleAsync<decimal>(
        """
        select coalesce(sum(l.credit-l.debit),0)::numeric(19,2) from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
          join account a on a.workspace_id=l.workspace_id and a.id=l.account_id where l.workspace_id=@ws and a.system_role='vat_deferred' and e.posting_date <= @asOf::date
        """, new { ws, asOf }, tx);

    /// <summary>Receipts in this period that are not matched yet: their VAT is still missing from the return.</summary>
    internal static Task<int> UnmatchedReceipts(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string from, string to) => c.QuerySingleAsync<int>(
        """
        select count(*)::int from bank_item where workspace_id=@ws and amount > 0 and booking_date between @from::date and @to::date
           and (review_status = 'possible_duplicate' or (review_status = 'posted' and allocated_total < amount))
        """, new { ws, from, to }, tx);
}
