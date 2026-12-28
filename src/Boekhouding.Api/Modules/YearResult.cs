using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

/// <summary>
/// After a year is closed, a sole trader's result (0900) and private withdrawals and deposits (0510) belong to the owner's
/// equity (0500). They move there on the first day of the next year, so the balance sheet of 31 December still shows them
/// apart. Not for a BV: its shareholders decide what happens with the profit.
/// </summary>
public static class YearResult
{
    public const string SourceType = "year_end_equity";
    internal const string Private = "0510";

    sealed record Balances(Guid Result, decimal ResultCredit, Guid Private, decimal PrivateCredit, Guid Equity)
    {
        public decimal ToEquity => ResultCredit + PrivateCredit;
        public bool Nothing => ResultCredit == 0 && PrivateCredit == 0;
    }

    static async Task<Balances> Load(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, int year)
    {
        var rows = (await c.QueryAsync<(Guid Id, string Code, string? Role, decimal Credit)>(
            """
            select a.id, a.code, a.system_role, coalesce((select sum(l.credit-l.debit) from journal_line l
                     join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
                    where l.workspace_id=a.workspace_id and l.account_id=a.id and e.posting_date <= make_date(@year,12,31)), 0)
              from account a where a.workspace_id=@ws and (a.system_role in ('retained_earnings','equity') or a.code=@Private)
            """, new { ws, year, Private }, tx)).ToList();
        var result = rows.Single(r => r.Role == "retained_earnings");
        var own = rows.Single(r => r.Code == Private);
        return new(result.Id, result.Credit, own.Id, own.Credit, rows.Single(r => r.Role == "equity").Id);
    }

    /// <summary>What moving would do, for a closed year.</summary>
    internal static async Task<object?> Preview(NpgsqlConnection c, Guid ws, int year, dynamic? close)
    {
        if (close is null) return null;
        var b = await Load(c, null, ws, year);
        return new { moved = close.equity_entry_id is not null, result = Money.Str(b.ResultCredit), privateBalance = Money.Str(b.PrivateCredit), toEquity = Money.Str(b.ToEquity), possible = !b.Nothing };
    }

    public static async Task<Recorded> Move(Ctx ctx, int year, string? idemKey)
    {
        ctx.Require(Permission.ManagePeriods);
        ctx.Require(Permission.Post);
        return await Idempotency.Run(ctx, idemKey, "year_end.equity", new { year }, async (c, tx) =>
        {
            var close = await YearEnd.ActiveClose(c, tx, ctx.WorkspaceId, year, forUpdate: true)
                ?? throw AppError.Conflict("NOT_CLOSED", $"Sluit boekjaar {year} eerst af.");
            if (close.equity_entry_id is not null) throw AppError.Conflict("ALREADY_MOVED", $"Het resultaat van {year} staat al op 0500 Eigen vermogen.");
            // The balances run on over the years, so a later transfer already took this year's result along.
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from fiscal_year_close where workspace_id=@ws and year>@year and reopened_at is null and equity_entry_id is not null)", new { ws = ctx.WorkspaceId, year }, tx))
                throw AppError.Conflict("ALREADY_MOVED", $"Het resultaat van {year} is al meegenomen bij een later jaar.");
            var b = await Load(c, tx, ctx.WorkspaceId, year);
            if (b.Nothing) throw AppError.Conflict("NOTHING_TO_MOVE", "Er staat niets op 0900 en 0510 om over te boeken.");
            var text = $"Resultaat en privé {year} naar eigen vermogen";
            var lines = new[] { Take(b.Result, b.ResultCredit, text), Take(b.Private, b.PrivateCredit, text), Take(b.Equity, -b.ToEquity, text) }.OfType<PostingLine>().ToList();
            var date = $"{year + 1}-01-01";
            var entry = await Post(c, tx, ctx, new PostingCommand(date, text, SourceType, (Guid)close.id, $"year_end_equity:{(Guid)close.id}", lines), year);
            await c.ExecuteAsync("update fiscal_year_close set equity_entry_id=@entry where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = (Guid)close.id, entry }, tx);
            await ctx.Audit(c, tx, "year.result_to_equity", "fiscal_year_close", (Guid)close.id, new { year, toEquity = Money.Str(b.ToEquity), journalEntryId = entry });
            return (201, (object)new { year, date, toEquity = Money.Str(b.ToEquity), journalEntryId = entry });
        });
    }

    /// <summary>Reopening a year takes its transfer back too, because the result can change.</summary>
    internal static async Task TakeBack(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, int year, dynamic close, string reason)
    {
        if (close.equity_entry_id is not Guid entry) return;
        var lines = (await c.QueryAsync("select account_id, debit, credit from journal_line where workspace_id=@ws and entry_id=@entry order by line_no", new { ws = ctx.WorkspaceId, entry }, tx))
            .Select(l => new PostingLine((Guid)l.account_id, (decimal)l.credit, (decimal)l.debit, null, $"Heropening {year}: {reason}")).ToList();
        await Post(c, tx, ctx, new PostingCommand($"{year + 1}-01-01", $"Heropening {year}: resultaat terug naar 0900", SourceType, (Guid)close.id, $"year_end_equity_reopen:{(Guid)close.id}", lines, entry), year);
    }

    static async Task<Guid> Post(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, PostingCommand command, int year)
    {
        try { return (await Ledger.Post(c, tx, ctx, command)).EntryId; }
        catch (AppError e) when (e.Code == "PERIOD_CLOSED")
        {
            throw AppError.Conflict("PERIOD_CLOSED", $"Deze boeking hoort op 1 januari {year + 1}, maar die periode is afgesloten. Zet haar eerst op open.");
        }
    }

    /// <summary>The line that brings an account with this credit balance to zero; none when it is already zero.</summary>
    static PostingLine? Take(Guid account, decimal credit, string text) => credit switch
    {
        > 0 => new(account, credit, 0, null, text),
        < 0 => new(account, 0, -credit, null, text),
        _ => null,
    };
}
