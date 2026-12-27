using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record YearCloseInput(int Year);
public sealed record YearReopenInput(string? Reason);

/// <summary>
/// Year-end close: every revenue and expense account is set to zero against 0900 Resultaat lopend boekjaar (afsluiting),
/// dated the last day of the year, and the year's periods are locked. Balance sheet accounts carry forward on their own,
/// because balances are cumulative. Reopening (owner only, with a reason) reverses the entry and opens the periods.
/// </summary>
public static class YearEnd
{
    public const string SourceType = "year_end_close";
    sealed record Line(Guid AccountId, string Code, decimal Debit, decimal Credit, Guid? CostCentreId = null, string? CostCentre = null);
    sealed record Check(string Code, string Message, int? Count = null);
    sealed record State(DateOnly From, DateOnly To, List<Line> Lines, decimal Result, List<Check> Blockers, List<Check> Warnings, dynamic? ActiveClose);

    static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");
    static string Nl(DateOnly d) => d.ToString("dd-MM-yyyy");

    static async Task<decimal> BalanceByRole(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string role, DateOnly to) =>
        await c.QuerySingleAsync<decimal>(
            """
            select coalesce(sum(l.debit-l.credit),0) from journal_line l
              join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
              join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
             where l.workspace_id=@ws and a.system_role=@role and e.posting_date <= @to::date
            """, new { ws, role, to = Iso(to) }, tx);

    internal static async Task<dynamic?> ActiveClose(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, int year, bool forUpdate = false) =>
        await c.QuerySingleOrDefaultAsync($"select * from fiscal_year_close where workspace_id=@ws and year=@year and reopened_at is null{(forUpdate ? " for update" : "")}", new { ws, year }, tx);

    static async Task<State> Evaluate(NpgsqlConnection c, NpgsqlTransaction? tx, Ctx ctx, int year)
    {
        var ws = ctx.WorkspaceId;
        var span = await c.QuerySingleAsync("select min(start_date) as f, max(end_date) as t, count(*)::int as n from fiscal_period where workspace_id=@ws and extract(year from start_date)=@year",
            new { ws, year }, tx);
        if ((int)span.n == 0) throw AppError.NotFound($"Boekjaar {year} bestaat niet");
        var from = DateOnly.ParseExact(Rows.Date(span.f), "yyyy-MM-dd");
        var to = DateOnly.ParseExact(Rows.Date(span.t), "yyyy-MM-dd");

        var balances = (await c.QueryAsync(
            """
            select a.id, a.code, cc.id as cc_id, cc.code as cc_code, sum(l.debit-l.credit) as dmc from journal_line l
              join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
              join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
              join workspace w on w.id=l.workspace_id
              join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=coalesce(l.cost_centre_id, w.default_cost_centre_id)
             where l.workspace_id=@ws and a.type in ('revenue','expense') and e.posting_date between @from::date and @to::date
             group by a.id, a.code, cc.id, cc.code having sum(l.debit-l.credit) <> 0 order by a.code, cc.code
            """, new { ws, from = Iso(from), to = Iso(to) }, tx)).ToList();
        // Every result line carries a kostenplaats (016), so the close zeroes each account per kostenplaats.
        // Lines from before 016 have none; their balance is closed on the workspace default.
        var lines = balances.Select(b => (decimal)b.dmc > 0
            ? new Line((Guid)b.id, (string)b.code, 0, (decimal)b.dmc, (Guid)b.cc_id, (string)b.cc_code)
            : new Line((Guid)b.id, (string)b.code, -(decimal)b.dmc, 0, (Guid)b.cc_id, (string)b.cc_code)).ToList();
        var result = -balances.Sum(b => (decimal)b.dmc);
        if (result != 0)
        {
            var (retained, code) = await c.QuerySingleAsync<(Guid, string)>("select id, code from account where workspace_id=@ws and system_role='retained_earnings'", new { ws }, tx);
            lines.Add(result > 0 ? new Line(retained, code, 0, result) : new Line(retained, code, -result, 0));
        }
        lines = lines.OrderBy(l => l.Code, StringComparer.Ordinal).ThenBy(l => l.CostCentre, StringComparer.Ordinal).ToList();

        var active = await ActiveClose(c, tx, ws, year);
        var blockers = new List<Check>();
        if (active is not null) blockers.Add(new("ALREADY_CLOSED", $"Boekjaar {year} is al afgesloten."));
        if (InvoiceDeadline.DutchToday() <= to) blockers.Add(new("YEAR_NOT_ENDED", $"Boekjaar {year} loopt nog tot en met {Nl(to)}. Afsluiten kan pas daarna."));
        var prev = year - 1;
        var prevHasEntries = await c.ExecuteScalarAsync<bool>(
            "select exists(select 1 from journal_entry where workspace_id=@ws and posting_date between make_date(@prev,1,1) and make_date(@prev,12,31))", new { ws, prev }, tx);
        if (prevHasEntries && await ActiveClose(c, tx, ws, prev) is null)
            blockers.Add(new("PREVIOUS_YEAR_OPEN", $"Sluit eerst boekjaar {prev} af."));
        var clearing = await BalanceByRole(c, tx, ws, "bank_clearing", to);
        if (clearing != 0)
            blockers.Add(new("BANK_ITEMS_OPEN", $"Er staan nog niet-gekoppelde banktransacties open (kruisposten {Money.Str(clearing)} per {Nl(to)}). Koppel of verwerk ze eerst via Bank."));
        var suspense = await BalanceByRole(c, tx, ws, "opening_suspense", to);
        if (suspense != 0)
            blockers.Add(new("OPENING_SUSPENSE_OPEN", $"De tussenrekening beginbalans (0990) staat nog op {Money.Str(suspense)}. Maak de beginbalans eerst sluitend."));
        var lastStatus = await c.QuerySingleAsync<string>("select status from fiscal_period where workspace_id=@ws and @to::date between start_date and end_date", new { ws, to = Iso(to) }, tx);
        if (active is null && lastStatus != "open")
            blockers.Add(new("LAST_PERIOD_LOCKED", $"De laatste periode ({Nl(to)}) is {lastStatus}. Zet hem op open, zodat de afsluitboeking gemaakt kan worden."));

        var undepreciated = active is null ? await FixedAssets.CountMissing(c, tx, ws, year) : 0;
        if (undepreciated > 0)
            blockers.Add(new("DEPRECIATION_MISSING", $"Van {(undepreciated == 1 ? "1 bedrijfsmiddel" : $"{undepreciated} bedrijfsmiddelen")} is de afschrijving over {year} nog niet geboekt. Doe dat eerst bij Bedrijfsmiddelen.", undepreciated));

        var warnings = new List<Check>();
        var drafts = await c.QuerySingleAsync<int>("select count(*)::int from sales_invoice where workspace_id=@ws and status='draft' and invoice_date between @from::date and @to::date",
            new { ws, from = Iso(from), to = Iso(to) }, tx);
        if (drafts > 0) warnings.Add(new("DRAFT_INVOICES", $"Er {(drafts == 1 ? "staat 1 conceptfactuur" : $"staan {drafts} conceptfacturen")} met een datum in {year}. Na afsluiten kun je die niet meer in {year} uitreiken.", drafts));
        return new State(from, to, lines, result, blockers, warnings, active);
    }

    static object Out(int year, State s, object? equity) => new
    {
        year, from = Iso(s.From), to = Iso(s.To), closed = s.ActiveClose is not null,
        closedAt = s.ActiveClose?.closed_at, result = Money.Str(s.ActiveClose is null ? s.Result : (decimal)s.ActiveClose.result),
        lines = s.Lines.Select(l => new { code = l.Code, costCentre = l.CostCentre, debit = Money.Str(l.Debit), credit = Money.Str(l.Credit) }),
        blockers = s.Blockers.Select(b => new { code = b.Code, message = b.Message }),
        warnings = s.Warnings.Select(w => new { code = w.Code, message = w.Message, count = w.Count }),
        canClose = s.Blockers.Count == 0, equity,
    };

    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select y.year, (select count(*) from fiscal_period p where p.workspace_id=@ws and extract(year from p.start_date)=y.year)::int as periods,
                   z.closed_at, z.result
              from (select distinct extract(year from start_date)::int as year from fiscal_period where workspace_id=@ws) y
              left join fiscal_year_close z on z.workspace_id=@ws and z.year=y.year and z.reopened_at is null order by y.year
            """, new { ws = ctx.WorkspaceId }));
    }

    public static async Task<object> Preview(Ctx ctx, int year)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var s = await Evaluate(c, null, ctx, year);
        return Out(year, s, await YearResult.Preview(c, ctx.WorkspaceId, year, s.ActiveClose));
    }

    public static async Task<Recorded> Close(Ctx ctx, int year, string? idemKey)
    {
        ctx.Require(Permission.ManagePeriods);
        ctx.Require(Permission.Post);
        return await Idempotency.Run(ctx, idemKey, "year_end.close", new { year }, async (c, tx) =>
        {
            // Lock the year's periods: postings take a share lock on their period, so none can slip in during the close.
            await c.ExecuteAsync("select 1 from fiscal_period where workspace_id=@ws and extract(year from start_date)=@year for update", new { ws = ctx.WorkspaceId, year }, tx);
            var s = await Evaluate(c, tx, ctx, year);
            if (s.Blockers.Count > 0)
            {
                var first = s.Blockers[0];
                throw AppError.Conflict(first.Code, first.Message, new { blockers = s.Blockers.Select(b => new { code = b.Code, message = b.Message }) });
            }
            var closeId = Guid.NewGuid();
            Guid? entryId = null;
            if (s.Lines.Count > 0)
                entryId = (await Ledger.Post(c, tx, ctx, new PostingCommand(Iso(s.To), $"Afsluiting boekjaar {year}", SourceType, closeId, $"year_end_close:{closeId}",
                    s.Lines.Select(l => new PostingLine(l.AccountId, l.Debit, l.Credit, null, $"Afsluiting {year}", l.CostCentreId)).ToList()))).EntryId;
            await c.ExecuteAsync("insert into fiscal_year_close (workspace_id, id, year, result, journal_entry_id, closed_by) values (@ws,@closeId,@year,@result,@entryId,@actor)",
                new { ws = ctx.WorkspaceId, closeId, year, result = s.Result, entryId, actor = ctx.UserId }, tx);
            await c.ExecuteAsync("update fiscal_period set status='locked' where workspace_id=@ws and extract(year from start_date)=@year", new { ws = ctx.WorkspaceId, year }, tx);
            var nextYearCreated = false;
            if (!await c.ExecuteScalarAsync<bool>("select exists(select 1 from fiscal_period where workspace_id=@ws and extract(year from start_date)=@next)", new { ws = ctx.WorkspaceId, next = year + 1 }, tx))
            {
                await Ledger.CreateFiscalYear(c, tx, ctx.WorkspaceId, year + 1);
                nextYearCreated = true;
            }
            await ctx.Audit(c, tx, "year.closed", "fiscal_year_close", closeId, new { year, result = Money.Str(s.Result), journalEntryId = entryId, nextYearCreated, warnings = s.Warnings.Select(w => w.Code) });
            return (201, (object)new { id = closeId, year, result = Money.Str(s.Result), journalEntryId = entryId, nextYearCreated, warnings = s.Warnings.Select(w => new { code = w.Code, message = w.Message }) });
        });
    }

    public static async Task<object> Reopen(Ctx ctx, int year, string? reason)
    {
        ctx.Require(Permission.ReopenPeriod);
        var why = (reason ?? "").Trim();
        if (why.Length < 5) throw AppError.Invalid("Geef een reden op voor het heropenen van het boekjaar (minstens 5 tekens).");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var close = await ActiveClose(c, tx, ctx.WorkspaceId, year, forUpdate: true) ?? throw AppError.Conflict("NOT_CLOSED", $"Boekjaar {year} is niet afgesloten.");
            if (await ActiveClose(c, tx, ctx.WorkspaceId, year + 1) is not null)
                throw AppError.Conflict("NEXT_YEAR_CLOSED", $"Boekjaar {year + 1} is al afgesloten. Heropen eerst dat jaar.");
            await YearResult.TakeBack(c, tx, ctx, year, close, why);
            await c.ExecuteAsync("update fiscal_period set status='open' where workspace_id=@ws and extract(year from start_date)=@year", new { ws = ctx.WorkspaceId, year }, tx);
            Guid? reversal = null;
            if (close.journal_entry_id is Guid entryId)
            {
                var date = await c.QuerySingleAsync<DateTime>("select posting_date from journal_entry where workspace_id=@ws and id=@entryId", new { ws = ctx.WorkspaceId, entryId }, tx);
                var lines = (await c.QueryAsync("select account_id, debit, credit, cost_centre_id from journal_line where workspace_id=@ws and entry_id=@entryId order by line_no", new { ws = ctx.WorkspaceId, entryId }, tx))
                    .Select(l => new PostingLine((Guid)l.account_id, (decimal)l.credit, (decimal)l.debit, null, $"Heropening {year}: {why}", (Guid?)l.cost_centre_id)).ToList();
                reversal = (await Ledger.Post(c, tx, ctx, new PostingCommand(date.ToString("yyyy-MM-dd"), $"Heropening boekjaar {year}: {why}", SourceType, (Guid)close.id,
                    $"year_end_reopen:{(Guid)close.id}", lines, entryId))).EntryId;
            }
            await c.ExecuteAsync("update fiscal_year_close set reopened_at=now(), reopened_by=@actor, reopen_reason=@why, reversal_entry_id=@reversal where workspace_id=@ws and id=@id",
                new { ws = ctx.WorkspaceId, id = (Guid)close.id, actor = ctx.UserId, why, reversal }, tx);
            await ctx.Audit(c, tx, "year.reopened", "fiscal_year_close", (Guid)close.id, new { year, reason = why, reversalEntryId = reversal });
            return (object)new { year, reversalEntryId = reversal };
        });
    }

    /// <summary>A period of a closed year can only be opened by reopening the year.</summary>
    public static async Task EnsureNotInClosedYear(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, Guid periodId)
    {
        var year = await c.QuerySingleAsync<int>("select extract(year from start_date)::int from fiscal_period where workspace_id=@ws and id=@periodId", new { ws, periodId }, tx);
        if (await ActiveClose(c, tx, ws, year) is not null)
            throw AppError.Conflict("YEAR_CLOSED", $"Boekjaar {year} is afgesloten. Heropen het boekjaar om deze periode te openen.");
    }
}
