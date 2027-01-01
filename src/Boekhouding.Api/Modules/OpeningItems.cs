using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record OpeningCustomerItemInput(Guid CustomerId, string? Number, string? InvoiceDate, string? DueDate, string? Amount, string? OpeningDate);
public sealed record OpeningSupplierItemInput(Guid SupplierId, string? Reference, string? BillDate, string? DueDate, string? Amount, string? OpeningDate);

/// <summary>
/// Unpaid invoices carried over from a previous system. Each becomes a normal open item that can be paid, allocated and aged,
/// posted against 0990 Tussenrekening beginbalans. No VAT is posted: it was declared in the old system.
/// The regular opening balance then clears 0990.
/// </summary>
public static class OpeningItems
{
    static (string Number, string Date, string Due, decimal Amount) Validate(string? number, string? date, string? due, string? amount)
    {
        var n = (number ?? "").Trim();
        if (n.Length is 0 or > 50) throw AppError.Invalid("Het factuurnummer uit je vorige administratie is verplicht (max. 50 tekens).");
        if (!Sales.IsDate(date) || !Sales.IsDate(due)) throw AppError.Invalid("Datums als jjjj-mm-dd.");
        if (string.CompareOrdinal(due, date) < 0) throw AppError.Invalid("De vervaldatum ligt vóór de factuurdatum.");
        decimal a;
        try { a = Money.Parse(amount); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (a <= 0) throw AppError.Invalid("Het openstaande bedrag moet groter dan 0 zijn.");
        return (n, date!, due!, a);
    }

    /// <summary>The posting date: the given date, or the first day of the earliest fiscal period. Open items must predate it.</summary>
    static async Task<string> OpeningDate(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, string? given, string documentDate)
    {
        if (given is not null && !Sales.IsDate(given)) throw AppError.Invalid("Ongeldige openingsdatum");
        var date = given ?? (string)Rows.Date((await c.ExecuteScalarAsync<object>("select min(start_date) from fiscal_period where workspace_id=@ws", new { ws = ctx.WorkspaceId }, tx))!);
        if (string.CompareOrdinal(documentDate, date) >= 0)
            throw AppError.Invalid($"Een openstaande post uit je vorige administratie moet vóór de openingsdatum {date} liggen. Nieuwe facturen boek je gewoon.");
        return date;
    }

    /// <summary>The number series that keeps opening-item numbers unique, locked so concurrent entries and imports queue up.</summary>
    internal static async Task<Guid> OpeningSeries(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx) =>
        await c.QuerySingleOrDefaultAsync<Guid?>("select id from number_series where workspace_id=@ws and kind='opening' for update", new { ws = ctx.WorkspaceId }, tx)
        ?? await c.QuerySingleAsync<Guid>("insert into number_series (workspace_id, kind, prefix) values (@ws,'opening','') returning id", new { ws = ctx.WorkspaceId }, tx);

    /// <summary>Debit 1300 Debiteuren (with the customer), credit 0990; plus the sales_invoice row that makes it a normal open item.</summary>
    internal static async Task<(Guid Id, Guid EntryId)> BookCustomerItem(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid customerId, string customerName, Guid series,
        string number, string date, string due, decimal amount, string openingDate)
    {
        var id = Guid.NewGuid();
        var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(openingDate, $"Openstaande post {number} – {customerName}", "opening_item", id, $"opening_item:{id}",
        [
            new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "receivables"), amount, 0, customerId, $"Beginbalans {number}"),
            new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "opening_suspense"), 0, amount, null, $"Beginbalans {number}"),
        ]));
        var snapshot = JsonSerializer.Serialize(new { kind = "opening_item", number, invoiceDate = date, dueDate = due, customer = new { name = customerName }, totals = new { gross = Money.Str(amount) } }, Api.JsonOptions);
        await c.ExecuteAsync(
            """
            insert into sales_invoice (workspace_id, id, kind, status, customer_id, series_id, number, invoice_date, supply_date, due_date,
                                       net_total, vat_total, gross_total, snapshot, journal_entry_id, issued_at, issued_by)
            values (@ws,@id,'opening_item','issued',@cust,@series,@number,@date::date,@date::date,@due::date,@amount,0,@amount,@snapshot::jsonb,@entry,now(),@actor)
            """, new { ws = ctx.WorkspaceId, id, cust = customerId, series, number, date, due, amount, snapshot, entry = posted.EntryId, actor = ctx.UserId }, tx);
        return (id, posted.EntryId);
    }

    /// <summary>Debit 0990, credit 1600 Crediteuren (with the supplier); plus the purchase_bill row that makes it a normal open item.</summary>
    internal static async Task<(Guid Id, Guid EntryId)> BookSupplierItem(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid supplierId, string supplierName,
        string reference, string date, string due, decimal amount, string openingDate)
    {
        var id = Guid.NewGuid();
        var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(openingDate, $"Openstaande post {reference} – {supplierName}", "opening_item", id, $"opening_item:{id}",
        [
            new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "opening_suspense"), amount, 0, null, $"Beginbalans {reference}"),
            new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "payables"), 0, amount, supplierId, $"Beginbalans {reference}"),
        ]));
        await c.ExecuteAsync(
            """
            insert into purchase_bill (workspace_id, id, kind, supplier_id, supplier_reference, bill_date, due_date, description, expense_account_id, vat_code, net, vat, gross, journal_entry_id, created_by)
            values (@ws,@id,'opening_item',@sup,@ref,@date::date,@due::date,'Openstaande post vorige administratie',null,'NONE',@amount,0,@amount,@entry,@actor)
            """, new { ws = ctx.WorkspaceId, id, sup = supplierId, @ref = reference, date, due, amount, entry = posted.EntryId, actor = ctx.UserId }, tx);
        return (id, posted.EntryId);
    }

    public static async Task<Recorded> CreateCustomerItem(Ctx ctx, OpeningCustomerItemInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var (number, date, due, amount) = Validate(input.Number, input.InvoiceDate, input.DueDate, input.Amount);
        return await Idempotency.Run(ctx, idemKey, "opening_item.customer", input, async (c, tx) =>
        {
            var cust = await c.QuerySingleOrDefaultAsync("select id, name from party where workspace_id=@ws and id=@id and kind='customer' and erased_at is null", new { ws = ctx.WorkspaceId, id = input.CustomerId }, tx)
                ?? throw AppError.NotFound("Klant niet gevonden");
            var openingDate = await OpeningDate(c, tx, ctx, input.OpeningDate, date);
            await CashBasis.RequireOpeningItemsAllowed(c, tx, ctx.WorkspaceId, openingDate);
            var series = await OpeningSeries(c, tx, ctx);
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from sales_invoice where workspace_id=@ws and series_id=@series and number=@number)", new { ws = ctx.WorkspaceId, series, number }, tx))
                throw AppError.Conflict("DUPLICATE_OPENING_ITEM", $"Openstaande post {number} is al ingevoerd.");
            var (id, entryId) = await BookCustomerItem(c, tx, ctx, (Guid)cust.id, (string)cust.name, series, number, date, due, amount, openingDate);
            await ctx.Audit(c, tx, "opening_item.customer_created", "sales_invoice", id, new { number, amount = Money.Str(amount), openingDate });
            return (201, (object)new { id, number, journalEntryId = entryId, openingDate });
        });
    }

    public static async Task<Recorded> CreateSupplierItem(Ctx ctx, OpeningSupplierItemInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var (reference, date, due, amount) = Validate(input.Reference, input.BillDate, input.DueDate, input.Amount);
        return await Idempotency.Run(ctx, idemKey, "opening_item.supplier", input, async (c, tx) =>
        {
            var sup = await c.QuerySingleOrDefaultAsync("select id, name from party where workspace_id=@ws and id=@id and kind='supplier' and erased_at is null", new { ws = ctx.WorkspaceId, id = input.SupplierId }, tx)
                ?? throw AppError.NotFound("Leverancier niet gevonden");
            var openingDate = await OpeningDate(c, tx, ctx, input.OpeningDate, date);
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from purchase_bill where workspace_id=@ws and supplier_id=@s and supplier_reference=@r and reversal_entry_id is null)", new { ws = ctx.WorkspaceId, s = sup.id, r = reference }, tx))
                throw AppError.Conflict("DUPLICATE_OPENING_ITEM", $"Factuur {reference} van deze leverancier is al ingevoerd.");
            var (id, entryId) = await BookSupplierItem(c, tx, ctx, (Guid)sup.id, (string)sup.name, reference, date, due, amount, openingDate);
            await ctx.Audit(c, tx, "opening_item.supplier_created", "purchase_bill", id, new { reference, amount = Money.Str(amount), openingDate });
            return (201, (object)new { id, reference, journalEntryId = entryId, openingDate });
        });
    }

    /// <summary>Open items plus the state of the suspense account, so the user can see whether the opening is complete.</summary>
    public static async Task<object> Overview(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var customers = Rows.Many(await c.QueryAsync(
            $"""
            select i.id, i.number, i.invoice_date, i.due_date, i.gross_total as amount, o.outstanding, p.name as party_name
              from sales_invoice i join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
              join ({Sales.OutstandingSql}) o on o.id=i.id where i.kind='opening_item' order by i.invoice_date, i.number
            """, new { ws = ctx.WorkspaceId }));
        var suppliers = Rows.Many(await c.QueryAsync(
            $"""
            select b.id, b.supplier_reference as number, b.bill_date as invoice_date, b.due_date, b.gross as amount, o.outstanding, p.name as party_name
              from purchase_bill b join party p on p.workspace_id=b.workspace_id and p.id=b.supplier_id
              join ({Payables.OutstandingSql}) o on o.id=b.id where b.kind='opening_item' order by b.bill_date, b.supplier_reference
            """, new { ws = ctx.WorkspaceId }));
        var suspense = await c.QuerySingleAsync<decimal>(
            "select coalesce(sum(l.debit-l.credit),0)::numeric(19,2) from journal_line l join account a on a.workspace_id=l.workspace_id and a.id=l.account_id where l.workspace_id=@ws and a.system_role='opening_suspense'",
            new { ws = ctx.WorkspaceId });
        return new { customers, suppliers, suspenseBalance = Money.Str(suspense), complete = suspense == 0 };
    }
}
