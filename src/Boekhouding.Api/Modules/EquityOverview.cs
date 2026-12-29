using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

/// <summary>
/// The equity comparison of the income tax return of a sole trader: equity at the end + withdrawals - equity at the start -
/// deposits = result (Belastingdienst, "Privéstortingen en privéonttrekkingen"). Read from the posted ledger; it books nothing.
/// </summary>
public static class EquityOverview
{
    // Equity includes the result, so equity, revenue and expense accounts together. The opening balance belongs to the start.
    const string TotalsSql = """
        select coalesce(sum(l.credit-l.debit) filter (where e.posting_date < @from::date or e.source_type in ('opening_balance','opening_item')), 0) as start,
               coalesce(sum(l.credit-l.debit), 0) as end,
               coalesce(sum(l.credit-l.debit) filter (where a.type <> 'equity' and e.posting_date >= @from::date and e.source_type <> 'year_end_close'), 0) as result
          from journal_line l
          join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
          join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
         where l.workspace_id=@ws and a.type in ('equity','revenue','expense') and e.posting_date <= @to::date
        """;

    // A booking and its reversal count as one movement, so a mistake that was taken back is neither.
    const string PrivateSql = """
        select coalesce(sum(amount) filter (where amount > 0), 0) as deposits, coalesce(-sum(amount) filter (where amount < 0), 0) as withdrawals
          from (select sum(l.credit-l.debit) as amount
                  from journal_line l
                  join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
                  join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
                 where l.workspace_id=@ws and a.code=@Private and e.posting_date between @from::date and @to::date
                   and e.source_type not in ('opening_balance', @Transfer)
                 group by coalesce(e.reverses_entry_id, e.id)) movement
        """;

    public static async Task<object> Get(Ctx ctx, string from, string to)
    {
        ctx.Require(Permission.Read);
        if (!Sales.IsDate(from) || !Sales.IsDate(to)) throw AppError.Invalid("Datum als jjjj-mm-dd");
        await using var c = await ctx.Db.OpenAsync();
        var p = new { ws = ctx.WorkspaceId, from, to, YearResult.Private, Transfer = YearResult.SourceType };
        var t = await c.QuerySingleAsync<(decimal Start, decimal End, decimal Result)>(TotalsSql, p);
        var own = await c.QuerySingleAsync<(decimal Deposits, decimal Withdrawals)>(PrivateSql, p);
        return new
        {
            from, to, ledgerCutoff = await Reporting.Cutoff(c, ctx), start = Money.Str(t.Start), end = Money.Str(t.End), withdrawals = Money.Str(own.Withdrawals), deposits = Money.Str(own.Deposits),
            result = Money.Str(t.Result), reconciled = t.End + own.Withdrawals - t.Start - own.Deposits == t.Result,
        };
    }
}
