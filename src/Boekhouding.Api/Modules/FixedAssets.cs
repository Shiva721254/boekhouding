using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

/// <summary>Given with a purchase bill: the bill is a business asset, to be depreciated over these years.</summary>
public sealed record AssetInput(int Years, string? Residual, string? InUseFrom);
public sealed record DepreciateInput(int Year);
public sealed record DisposeInput(string? Date);

/// <summary>
/// Business assets: bought with a purchase bill on the asset account, depreciated once a year, and taken off the books when
/// they are sold or no longer used. The price of a sale is a normal invoice.
/// </summary>
public static class FixedAssets
{
    const string Source = "fixed_asset";

    const string AssetsSql =
        """
        select a.bill_id, a.cost, a.residual, a.years, a.in_use_from, b.description, b.bill_date, b.cost_centre_id, p.name as supplier_name,
               coalesce((select sum(e.amount) from fixed_asset_entry e where e.workspace_id=a.workspace_id and e.bill_id=a.bill_id and e.kind='depreciation' and e.reversal_entry_id is null), 0) as depreciated,
               (select max(e.year) from fixed_asset_entry e where e.workspace_id=a.workspace_id and e.bill_id=a.bill_id and e.reversal_entry_id is null) as last_year,
               (select j.posting_date from fixed_asset_entry e join journal_entry j on j.workspace_id=e.workspace_id and j.id=e.journal_entry_id
                 where e.workspace_id=a.workspace_id and e.bill_id=a.bill_id and e.kind='disposal' and e.reversal_entry_id is null) as disposed_on
          from fixed_asset a
          join purchase_bill b on b.workspace_id=a.workspace_id and b.id=a.bill_id
          join party p on p.workspace_id=b.workspace_id and p.id=b.supplier_id
         where a.workspace_id=@ws and b.reversal_entry_id is null
        """;

    sealed record Asset(Guid BillId, Depreciation Plan, decimal Depreciated, int? LastYear, string? DisposedOn, Guid? CostCentreId)
    {
        /// <summary>The first year up to and including this one whose depreciation is not booked yet.</summary>
        public int? FirstMissing(int year)
        {
            if (DisposedOn is not null) return null;
            for (var y = LastYear + 1 ?? Plan.InUseFrom.Year; y <= year; y++) if (Plan.ForYear(y) != 0) return y;
            return null;
        }
    }

    static DateOnly Day(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd");

    static Asset Map(dynamic r) => new((Guid)r.bill_id, new Depreciation((decimal)r.cost, (decimal)r.residual, (int)r.years, Day((string)Rows.Date(r.in_use_from))),
        (decimal)r.depreciated, (int?)r.last_year, r.disposed_on is null ? null : (string)Rows.Date(r.disposed_on), (Guid?)r.cost_centre_id);

    static async Task<List<Asset>> Load(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws) =>
        (await c.QueryAsync(AssetsSql + " order by a.in_use_from, a.bill_id", new { ws }, tx)).Select(r => (Asset)Map(r)).ToList();

    /// <summary>Checks the plan that comes with a bill, before anything is booked.</summary>
    internal static Depreciation Plan(AssetInput input, decimal cost, DateOnly billDate)
    {
        decimal residual;
        try { residual = string.IsNullOrWhiteSpace(input.Residual) ? 0 : Money.Parse(input.Residual); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (!Sales.IsDate(input.InUseFrom)) throw AppError.Invalid("Vul in vanaf wanneer je het bedrijfsmiddel gebruikt (jjjj-mm-dd).");
        if (input.Years is < 1 or > 50) throw AppError.Invalid("Vul in hoeveel hele jaren je het bedrijfsmiddel gebruikt (1 tot 50).");
        if (residual < 0 || residual >= cost) throw AppError.Invalid("De restwaarde moet lager zijn dan de aanschafprijs.");
        var plan = new Depreciation(cost, residual, input.Years, Day(input.InUseFrom!));
        if (plan.InUseFrom.Year < billDate.Year) throw AppError.Invalid($"De ingebruikname moet in {billDate.Year} of later vallen, het jaar van de factuur.");
        if (plan.TooFast) throw AppError.Invalid($"Je mag per jaar hoogstens 20% van de aanschafprijs afschrijven ({Money.Euro(Money.RoundCents(cost * 0.20m))}). Kies meer jaren.");
        return plan;
    }

    internal static Task Register(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid billId, Depreciation plan) => c.ExecuteAsync(
        "insert into fixed_asset (workspace_id, bill_id, cost, residual, years, in_use_from, created_by) values (@ws,@billId,@Cost,@Residual,@Years,@from::date,@actor)",
        new { ws = ctx.WorkspaceId, billId, plan.Cost, plan.Residual, plan.Years, from = plan.InUseFrom.ToString("yyyy-MM-dd"), actor = ctx.UserId }, tx);

    /// <summary>A bill can only be taken back once nothing is booked on its asset any more.</summary>
    internal static async Task RequireUntouched(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, Guid billId)
    {
        if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from fixed_asset_entry where workspace_id=@ws and bill_id=@billId and reversal_entry_id is null)", new { ws, billId }, tx))
            throw AppError.Conflict("ASSET_HAS_ENTRIES", "Op dit bedrijfsmiddel is al afgeschreven. Draai dat eerst terug bij Bedrijfsmiddelen.");
    }

    /// <summary>How many assets still miss depreciation up to and including this year.</summary>
    internal static async Task<int> CountMissing(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, int year) =>
        (await Load(c, tx, ws)).Count(a => a.FirstMissing(year) is not null);

    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var rows = (await c.QueryAsync(AssetsSql + " order by a.in_use_from desc, a.bill_id", new { ws = ctx.WorkspaceId })).ToList();
        var thisYear = InvoiceDeadline.DutchToday().Year;
        return rows.Select(r =>
        {
            Asset a = Map(r);
            var next = a.FirstMissing(thisYear);
            return new
            {
                billId = a.BillId, description = (string)r.description, supplier = (string)r.supplier_name, inUseFrom = a.Plan.InUseFrom.ToString("yyyy-MM-dd"),
                cost = Money.Str(a.Plan.Cost), residual = Money.Str(a.Plan.Residual), years = a.Plan.Years, depreciated = Money.Str(a.Depreciated),
                bookValue = Money.Str(a.DisposedOn is null ? a.Plan.Cost - a.Depreciated : 0), disposedOn = a.DisposedOn, lastYear = a.LastYear,
                nextYear = next, nextAmount = next is int y ? Money.Str(a.Plan.ForYear(y)) : null,
            };
        }).ToList();
    }

    /// <summary>
    /// An indication of the KIA over one year; it books nothing. The bill date stands for the date of the investment. The app
    /// does not know which assets the law leaves out (a car, for example), so the user names those in <paramref name="exclude"/>.
    /// </summary>
    public static async Task<object> Allowance(Ctx ctx, int year, string? exclude)
    {
        ctx.Require(Permission.Read);
        var left = (exclude ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Guid.TryParse(x, out var id) ? id : throw AppError.Invalid("Onbekend bedrijfsmiddel.")).ToHashSet();
        await using var c = await ctx.Db.OpenAsync();
        var bought = (await c.QueryAsync(AssetsSql + " and extract(year from b.bill_date) = @year order by b.bill_date, a.bill_id", new { ws = ctx.WorkspaceId, year }))
            .Select(r => (Id: (Guid)r.bill_id, Description: (string)r.description, Cost: (decimal)r.cost, InUse: Day((string)Rows.Date(r.in_use_from)))).ToList();
        var invested = bought.Where(a => a.Cost >= InvestmentAllowance.MinimumPerAsset && !left.Contains(a.Id)).Sum(a => a.Cost);
        var known = InvestmentAllowance.Known(year);
        return new
        {
            year, known, above = known ? Money.Str(InvestmentAllowance.Limits(year).Above) : null, upTo = known ? Money.Str(InvestmentAllowance.Limits(year).UpTo) : null, invested = Money.Str(invested),
            kia = known ? Money.Str(InvestmentAllowance.For(year, invested)) : null,
            assets = bought.Select(a => new { billId = a.Id, description = a.Description, cost = Money.Str(a.Cost), tooSmall = a.Cost < InvestmentAllowance.MinimumPerAsset, usedLater = a.InUse.Year > year }),
        };
    }

    /// <summary>Books the depreciation of one year for every asset, dated 31 December. Earlier years come first.</summary>
    public static async Task<Recorded> Depreciate(Ctx ctx, DepreciateInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var year = input.Year;
        if (year > InvoiceDeadline.DutchToday().Year) throw AppError.Invalid("Afschrijven kan pas in het jaar zelf.");
        return await Idempotency.Run(ctx, idemKey, "fixed_asset.depreciate", new { year }, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var due = (await Load(c, tx, ctx.WorkspaceId)).Where(a => a.FirstMissing(year) is not null).ToList();
            var earlier = due.Select(a => a.FirstMissing(year)!.Value).DefaultIfEmpty(year).Min();
            if (earlier < year) throw AppError.Conflict("EARLIER_YEAR_MISSING", $"Boek eerst de afschrijving van {earlier}.");
            if (due.Count == 0) throw AppError.Conflict("NOTHING_TO_DEPRECIATE", $"Er is over {year} niets meer af te schrijven.");
            var accumulated = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "accumulated_depreciation");
            var expense = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "depreciation");
            var text = $"Afschrijving {year}";
            foreach (var a in due)
            {
                var amount = a.Plan.ForYear(year);
                await Book(c, tx, ctx, a.BillId, "depreciation", $"{year}-12-31", amount, text,
                    [new(expense, amount, 0, null, text, a.CostCentreId), new(accumulated, 0, amount, null, text)]);
            }
            return (201, (object)new { year, assets = due.Count, total = Money.Str(due.Sum(a => a.Plan.ForYear(year))) });
        });
    }

    /// <summary>
    /// Sold or no longer used: cost and depreciation leave the books and the book value becomes a cost. That includes the
    /// depreciation of the months in this year, so nothing is booked separately for them.
    /// </summary>
    public static async Task<Recorded> Dispose(Ctx ctx, Guid billId, DisposeInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (!Sales.IsDate(input.Date)) throw AppError.Invalid("Vul de datum in (jjjj-mm-dd).");
        var date = Day(input.Date!);
        if (date > InvoiceDeadline.DutchToday()) throw AppError.Invalid("De datum ligt in de toekomst.");
        return await Idempotency.Run(ctx, idemKey, "fixed_asset.dispose", new { billId, input.Date }, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var a = (await Load(c, tx, ctx.WorkspaceId)).SingleOrDefault(x => x.BillId == billId) ?? throw AppError.NotFound("Bedrijfsmiddel niet gevonden");
            if (a.DisposedOn is not null) throw AppError.Conflict("ALREADY_DISPOSED", "Dit bedrijfsmiddel staat al niet meer in de boeken.");
            if (date < a.Plan.InUseFrom) throw AppError.Invalid("De datum ligt voor de ingebruikname.");
            if (a.FirstMissing(date.Year - 1) is int missing) throw AppError.Conflict("EARLIER_YEAR_MISSING", $"Boek eerst de afschrijving van {missing}.");
            if (a.LastYear >= date.Year) throw AppError.Conflict("YEAR_DEPRECIATED", $"Over {a.LastYear} is al afgeschreven. Draai die afschrijving eerst terug.");
            var bookValue = a.Plan.Cost - a.Depreciated;
            const string text = "Bedrijfsmiddel verkocht of buiten gebruik";
            await Book(c, tx, ctx, billId, "disposal", input.Date!, bookValue, text,
            [
                new(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "accumulated_depreciation"), a.Depreciated, 0, null, text),
                new(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "depreciation"), bookValue, 0, null, text, a.CostCentreId),
                new(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "fixed_assets"), 0, a.Plan.Cost, null, text),
            ]);
            return (201, (object)new { billId, date = input.Date, bookValue = Money.Str(bookValue) });
        });
    }

    /// <summary>Takes back the last entry of an asset (a year of depreciation, or the disposal) on its own date.</summary>
    public static async Task<Recorded> ReverseLast(Ctx ctx, Guid billId, ReverseInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var reason = (input.Reason ?? "").Trim();
        if (reason.Length is < 3 or > 500) throw AppError.Invalid("Geef een reden voor het terugdraaien (3 tot 500 tekens).");
        return await Idempotency.Run(ctx, idemKey, "fixed_asset.reverse", new { billId, reason }, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var last = await c.QuerySingleOrDefaultAsync(
                """
                select e.id, e.kind, e.year, e.journal_entry_id, j.posting_date from fixed_asset_entry e
                  join journal_entry j on j.workspace_id=e.workspace_id and j.id=e.journal_entry_id
                 where e.workspace_id=@ws and e.bill_id=@billId and e.reversal_entry_id is null order by e.year desc limit 1
                """, new { ws = ctx.WorkspaceId, billId }, tx) ?? throw AppError.Conflict("NOTHING_TO_REVERSE", "Er is niets om terug te draaien.");
            Guid id = last.id, entry = last.journal_entry_id;
            var mirror = (await c.QueryAsync("select account_id, debit, credit, description, cost_centre_id from journal_line where workspace_id=@ws and entry_id=@entry order by line_no", new { ws = ctx.WorkspaceId, entry }, tx))
                .Select(l => new PostingLine((Guid)l.account_id, (decimal)l.credit, (decimal)l.debit, null, (string)l.description, (Guid?)l.cost_centre_id)).ToList();
            var reversal = (await Ledger.Post(c, tx, ctx, new PostingCommand((string)Rows.Date(last.posting_date), $"Teruggedraaid: {reason}", Source, billId, $"fixed_asset_reversal:{id}", mirror, entry))).EntryId;
            await c.ExecuteAsync("update fixed_asset_entry set reversal_entry_id=@reversal where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id, reversal }, tx);
            await ctx.Audit(c, tx, "asset.entry_reversed", Source, billId, new { kind = (string)last.kind, year = (int)last.year, reason, reversalEntryId = reversal });
            return (200, (object)new { billId, kind = (string)last.kind, year = (int)last.year });
        });
    }

    static async Task Book(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid billId, string kind, string date, decimal amount, string text, List<PostingLine> lines)
    {
        var id = Guid.NewGuid();
        var entry = (await Ledger.Post(c, tx, ctx, new PostingCommand(date, text, Source, billId, $"fixed_asset:{id}", lines))).EntryId;
        await c.ExecuteAsync(
            "insert into fixed_asset_entry (workspace_id, id, bill_id, kind, year, amount, journal_entry_id, created_by) values (@ws,@id,@billId,@kind,@year,@amount,@entry,@actor)",
            new { ws = ctx.WorkspaceId, id, billId, kind, year = Day(date).Year, amount, entry, actor = ctx.UserId }, tx);
        await ctx.Audit(c, tx, $"asset.{kind}", Source, billId, new { date, amount = Money.Str(amount), journalEntryId = entry });
    }

    // One change at a time per workspace, so a year is not booked twice.
    static Task Lock(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx) =>
        c.ExecuteAsync("select 1 from workspace where id=@ws for update", new { ws = ctx.WorkspaceId }, tx);
}
