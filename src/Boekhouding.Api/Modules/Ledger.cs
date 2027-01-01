using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

/// <summary>CostCentreId: required by the database on revenue/expense lines; Post fills the workspace default when it is null.</summary>
public sealed record PostingLine(Guid AccountId, decimal Debit = 0, decimal Credit = 0, Guid? PartyId = null, string Description = "", Guid? CostCentreId = null);

public sealed record PostingCommand(string Date, string Description, string SourceType, Guid? SourceId, string EventKey, IReadOnlyList<PostingLine> Lines, Guid? ReversesEntryId = null);

public static class Ledger
{
    /// <summary>Dutch default chart (subset). RGS mapping is open decision D-COA-1.</summary>
    public static readonly (string Code, string Name, string Type, string? Role)[] DefaultChart =
    [
        ("0200", "Bedrijfsmiddelen (aanschafwaarde)", "asset", "fixed_assets"),
        ("0290", "Afschrijving bedrijfsmiddelen", "asset", "accumulated_depreciation"),
        ("0500", "Eigen vermogen", "equity", "equity"),
        ("0510", "Privéstortingen en -opnamen", "equity", null),
        ("0900", "Resultaat lopend boekjaar (afsluiting)", "equity", "retained_earnings"),
        ("0990", "Tussenrekening beginbalans", "equity", "opening_suspense"),
        ("1000", "Bank", "asset", "bank"),
        ("1090", "Kruisposten bank (te verwerken)", "asset", "bank_clearing"),
        ("1300", "Debiteuren", "asset", "receivables"),
        ("1600", "Crediteuren", "liability", "payables"),
        ("1810", "Af te dragen btw", "liability", "vat_output"),
        ("1815", "Btw op nog niet betaalde facturen (kasstelsel)", "liability", "vat_deferred"),
        ("1820", "Te vorderen btw (voorbelasting)", "asset", "vat_input"),
        ("1830", "Btw-afdracht (betaald of ontvangen)", "liability", "vat_settlement"),
        ("4100", "Huisvestingskosten", "expense", null),
        ("4500", "Kantoorkosten", "expense", null),
        ("4600", "Reis- en verblijfkosten", "expense", null),
        ("4700", "Software en abonnementen", "expense", null),
        ("4800", "Afschrijvingskosten", "expense", "depreciation"),
        ("4900", "Algemene kosten", "expense", null),
        ("4990", "Afrondingsverschillen btw", "expense", "vat_rounding"),
        ("8000", "Omzet dienstverlening", "revenue", "revenue_services"),
    ];

    public static async Task SeedChart(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws)
    {
        foreach (var a in DefaultChart)
            await c.ExecuteAsync("insert into account (workspace_id, code, name, type, system_role) values (@ws,@Code,@Name,@Type,@Role)",
                new { ws, a.Code, a.Name, a.Type, a.Role }, tx);
        var alg = await c.QuerySingleAsync<Guid>("insert into cost_centre (workspace_id, code, name) values (@ws,'ALG','Algemeen') returning id", new { ws }, tx);
        await c.ExecuteAsync("update workspace set default_cost_centre_id=@alg where id=@ws", new { ws, alg }, tx);
    }

    public static async Task CreateFiscalYear(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, int year)
    {
        for (var m = 1; m <= 12; m++)
        {
            var start = new DateOnly(year, m, 1);
            var end = start.AddMonths(1).AddDays(-1);
            await c.ExecuteAsync("insert into fiscal_period (workspace_id, start_date, end_date) values (@ws, @s::date, @e::date)",
                new { ws, s = start.ToString("yyyy-MM-dd"), e = end.ToString("yyyy-MM-dd") }, tx);
        }
    }

    public static async Task<Guid> AccountByRole(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string role) =>
        await c.QuerySingleOrDefaultAsync<Guid?>("select id from account where workspace_id=@ws and system_role=@role", new { ws, role }, tx)
        ?? throw new AppError(500, "MISSING_ACCOUNT", $"Systeemrekening ontbreekt: {role}");

    public static async Task<(Guid Id, string Type, string? SystemRole)> AccountByCode(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string code)
    {
        var r = await c.QuerySingleOrDefaultAsync(
            "select id, type, system_role from account where workspace_id=@ws and code=@code and is_active", new { ws, code }, tx)
            ?? throw AppError.Invalid($"Onbekende grootboekrekening: {code}");
        return ((Guid)r.id, (string)r.type, (string?)r.system_role);
    }

    /// <summary>
    /// The single posting path, inside the caller's transaction. Validates balance in code; the database
    /// re-checks period status (trigger) and balance (deferred constraint trigger) at commit.
    /// A repeated event key returns the existing entry (safe retry).
    /// </summary>
    public static async Task<(Guid EntryId, bool Replayed)> Post(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, PostingCommand cmd)
    {
        var existing = await c.QuerySingleOrDefaultAsync<Guid?>("select id from journal_entry where workspace_id=@ws and event_key=@k",
            new { ws = ctx.WorkspaceId, k = cmd.EventKey }, tx);
        if (existing is { } e0) return (e0, true);

        var lines = cmd.Lines.Where(l => l.Debit != 0 || l.Credit != 0).ToList();
        if (lines.Any(l => l.Debit < 0 || l.Credit < 0)) throw AppError.Invalid("Debet- en creditbedragen moeten positief zijn.");
        if (lines.Any(l => l.Debit > 0 && l.Credit > 0)) throw AppError.Invalid("Een regel is debet óf credit.");
        if (lines.Any(l => Money.RoundCents(l.Debit) != l.Debit || Money.RoundCents(l.Credit) != l.Credit)) throw AppError.Invalid("Bedragen hebben maximaal 2 decimalen.");
        var d = lines.Sum(l => l.Debit);
        var cr = lines.Sum(l => l.Credit);
        if (lines.Count < 2 || d != cr || d == 0)
            throw AppError.Invalid($"Boeking is niet in balans (debet {Money.Str(d)}, credit {Money.Str(cr)}).");

        // Share-lock the period: a concurrent close waits until this posting commits.
        var p = await c.QuerySingleOrDefaultAsync(
            "select id, status from fiscal_period where workspace_id=@ws and @date::date between start_date and end_date for share",
            new { ws = ctx.WorkspaceId, date = cmd.Date }, tx);
        if (p is null) throw AppError.Conflict("NO_PERIOD", $"Er is geen boekperiode voor {cmd.Date}. Maak eerst het boekjaar aan bij Periodes en logboek, onder Jaarafsluiting.");
        Guid periodId = p.id;
        if ((string)p.status != "open")
            throw AppError.Conflict("PERIOD_CLOSED", "De periode van deze boekingsdatum is afgesloten. Heropen de periode of kies een andere datum.");

        // Result lines without a kostenplaats get the workspace default; balance-sheet lines never carry one.
        if (lines.Any(l => l.CostCentreId is null))
        {
            var resultAccounts = (await c.QueryAsync<Guid>("select id from account where workspace_id=@ws and id = any(@ids) and type in ('revenue','expense')",
                new { ws = ctx.WorkspaceId, ids = lines.Select(l => l.AccountId).Distinct().ToArray() }, tx)).ToHashSet();
            if (lines.Any(l => l.CostCentreId is null && resultAccounts.Contains(l.AccountId)))
            {
                var def = await CostCentres.Default(c, tx, ctx.WorkspaceId);
                lines = lines.Select(l => l.CostCentreId is null && resultAccounts.Contains(l.AccountId) ? l with { CostCentreId = def } : l).ToList();
            }
        }

        var entryId = await c.QuerySingleAsync<Guid>(
            """
            insert into journal_entry (workspace_id, posting_date, period_id, description, source_type, source_id, event_key, reverses_entry_id, actor_id)
            values (@ws, @date::date, @period, @desc, @st, @sid, @key, @rev, @actor) returning id
            """,
            new { ws = ctx.WorkspaceId, date = cmd.Date, period = periodId, desc = cmd.Description, st = cmd.SourceType, sid = cmd.SourceId, key = cmd.EventKey, rev = cmd.ReversesEntryId, actor = ctx.UserId }, tx);
        var n = 1;
        foreach (var l in lines)
            await c.ExecuteAsync(
                """
                insert into journal_line (workspace_id, entry_id, line_no, account_id, debit, credit, party_id, description, cost_centre_id)
                values (@ws, @entryId, @n, @acc, @debit, @credit, @party, @desc, @cc)
                """,
                new { ws = ctx.WorkspaceId, entryId, n = n++, acc = l.AccountId, debit = l.Debit, credit = l.Credit, party = l.PartyId, desc = l.Description, cc = l.CostCentreId }, tx);
        await ctx.Audit(c, tx, "journal.posted", "journal_entry", entryId, new { sourceType = cmd.SourceType, sourceId = cmd.SourceId, eventKey = cmd.EventKey, total = Money.Str(d) });
        return (entryId, false);
    }

    /// <summary>Run a command transaction and translate trigger errors into readable AppErrors.</summary>
    public static async Task<T> Command<T>(Ctx ctx, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work)
    {
        try { return await ctx.Db.Tx(work); }
        catch (Exception e) when (AppError.FromDb(e) is { } mapped) { throw mapped; }
    }

    // ------------------------------------------------------------ queries and period commands

    public static async Task<object> ListAccounts(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync($"select a.id, a.code, a.name, a.type, a.system_role, a.is_active, a.retention_years, a.rgs_code, {BankBookings.AllowedAccountSql} as bank_bookable from account a where a.workspace_id=@ws order by a.code", new { ws = ctx.WorkspaceId }));
    }

    public static async Task<object> ListPeriods(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync("select id, start_date, end_date, status from fiscal_period where workspace_id=@ws order by start_date", new { ws = ctx.WorkspaceId }));
    }

    public static async Task<object> SetPeriodStatus(Ctx ctx, Guid periodId, string status, string reason)
    {
        if (status is not ("open" or "reviewed" or "locked")) throw AppError.Invalid("Status moet open, reviewed of locked zijn.");
        ctx.Require(status == "open" ? Permission.ReopenPeriod : Permission.ManagePeriods);
        if (status == "open" && (reason ?? "").Trim().Length < 5) throw AppError.Invalid("Geef een reden op voor het heropenen (minstens 5 tekens).");
        return await Command(ctx, async (c, tx) =>
        {
            var from = await c.QuerySingleOrDefaultAsync<string>("select status from fiscal_period where workspace_id=@ws and id=@periodId for update",
                new { ws = ctx.WorkspaceId, periodId }, tx) ?? throw AppError.NotFound("Periode niet gevonden");
            if (status == "open") await YearEnd.EnsureNotInClosedYear(c, tx, ctx.WorkspaceId, periodId);
            await c.ExecuteAsync("update fiscal_period set status=@status where workspace_id=@ws and id=@periodId", new { ws = ctx.WorkspaceId, periodId, status }, tx);
            await ctx.Audit(c, tx, $"period.{status}", "fiscal_period", periodId, new { from, to = status, reason });
            return (object)new { id = periodId, status };
        });
    }

    public static async Task<object> CreateYear(Ctx ctx, int year)
    {
        ctx.Require(Permission.ManagePeriods);
        if (year is < 2000 or > 2100) throw AppError.Invalid("Ongeldig jaar");
        return await Command(ctx, async (c, tx) =>
        {
            try { await CreateFiscalYear(c, tx, ctx.WorkspaceId, year); }
            catch (PostgresException e) when (e.SqlState == "23P01") { throw AppError.Conflict("PERIOD_EXISTS", $"Boekjaar {year} bestaat al."); }
            await ctx.Audit(c, tx, "period.year_created", "workspace", ctx.WorkspaceId, new { year });
            return (object)new { year };
        });
    }

    public sealed record OpeningLine(string AccountCode, string? Debit, string? Credit);
    public sealed record OpeningInput(string Date, List<OpeningLine> Lines);

    /// <summary>Opening balances as one balanced entry. Debtors/creditors open per item (OpeningItems) against 0990.</summary>
    public static async Task<object> PostOpeningBalance(Ctx ctx, OpeningInput input, string idemKey)
    {
        ctx.Require(Permission.Post);
        return await Command(ctx, async (c, tx) =>
        {
            var lines = new List<PostingLine>();
            foreach (var l in input.Lines)
            {
                var a = await AccountByCode(c, tx, ctx.WorkspaceId, l.AccountCode);
                if (a.Type is "revenue" or "expense") throw AppError.Invalid("Beginbalans bevat alleen balansrekeningen.");
                if (a.SystemRole is "receivables" or "payables" or "bank_clearing")
                    throw AppError.Invalid("Debiteuren en crediteuren open je per openstaande post (Beginbalans → Openstaande posten); kruisposten hebben geen beginbalans.");
                if (a.SystemRole is "vat_deferred") throw AppError.Invalid("Deze rekening vult de app zelf, met de btw op facturen die nog niet zijn betaald.");
                lines.Add(new PostingLine(a.Id, Money.Parse(l.Debit ?? "0"), Money.Parse(l.Credit ?? "0"), null, "Beginbalans"));
            }
            var r = await Post(c, tx, ctx, new PostingCommand(input.Date, "Beginbalans", "opening_balance", null, $"opening:{idemKey}", lines));
            return (object)new { entryId = r.EntryId };
        });
    }

    public static async Task<object> GetEntry(Ctx ctx, Guid entryId)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var e = await c.QuerySingleOrDefaultAsync("select * from journal_entry where workspace_id=@ws and id=@entryId", new { ws = ctx.WorkspaceId, entryId })
            ?? throw AppError.NotFound("Boeking niet gevonden");
        var lines = await c.QueryAsync(
            """
            select l.line_no, a.code, a.name, l.debit, l.credit, l.description, cc.code as cost_centre from journal_line l
            join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
            left join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=l.cost_centre_id
            where l.workspace_id=@ws and l.entry_id=@entryId order by l.line_no
            """, new { ws = ctx.WorkspaceId, entryId });
        var d = Rows.One(e);
        d["lines"] = Rows.Many(lines);
        return d;
    }
}
