using System.Security.Cryptography;
using System.Text;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

/// <summary>
/// Formal reports read only the posted ledger. Each figure traces to journal entries; every report returns
/// the ledger cutoff (highest entry number) it is based on.
/// </summary>
public static class Reporting
{
    static void Dates(params string?[] d)
    {
        foreach (var x in d) if (!Sales.IsDate(x)) throw AppError.Invalid("Datum als jjjj-mm-dd");
    }

    internal static Task<long> Cutoff(NpgsqlConnection c, Ctx ctx, NpgsqlTransaction? tx = null) =>
        c.QuerySingleAsync<long>("select coalesce(max(entry_no),0) from journal_entry where workspace_id=@ws", new { ws = ctx.WorkspaceId }, tx);

    /// <summary>Natural sign: debit-normal for assets and expenses, credit-normal otherwise.</summary>
    static decimal Natural(string type, decimal debitMinusCredit) => type is "asset" or "expense" ? debitMinusCredit : -debitMinusCredit;

    // Each report has an overload on an open connection/transaction so the export can take one snapshot.
    public static async Task<Dictionary<string, object?>> TrialBalance(Ctx ctx, string from, string to, NpgsqlConnection? conn = null, NpgsqlTransaction? tx = null)
    {
        ctx.Require(Permission.Read); Dates(from, to);
        var own = conn is null; var c = conn ?? await ctx.Db.OpenAsync();
        try
        {
            var rows = Rows.Many(await c.QueryAsync(
                """
                select a.code, a.name, a.type, a.rgs_code,
                  coalesce(sum(l.debit - l.credit) filter (where e.posting_date < @from::date), 0)::numeric(19,2) as opening,
                  coalesce(sum(l.debit) filter (where e.posting_date between @from::date and @to::date), 0)::numeric(19,2) as debit,
                  coalesce(sum(l.credit) filter (where e.posting_date between @from::date and @to::date), 0)::numeric(19,2) as credit,
                  coalesce(sum(l.debit - l.credit) filter (where e.posting_date <= @to::date), 0)::numeric(19,2) as closing
                from account a
                left join journal_line l on l.workspace_id=a.workspace_id and l.account_id=a.id
                left join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
                where a.workspace_id=@ws
                group by a.code, a.name, a.type, a.rgs_code having count(l.id) > 0 order by a.code
                """, new { ws = ctx.WorkspaceId, from, to }, tx));
            var d = rows.Sum(r => (decimal)r["debit"]!); var cr = rows.Sum(r => (decimal)r["credit"]!);
            return new()
            {
                ["from"] = from, ["to"] = to, ["ledgerCutoff"] = await Cutoff(c, ctx, tx), ["rows"] = rows,
                ["totals"] = new { debit = Money.Str(d), credit = Money.Str(cr) },
                ["balanced"] = d == cr && rows.Sum(r => (decimal)r["closing"]!) == 0,
            };
        }
        finally { if (own) await c.DisposeAsync(); }
    }

    /// <summary>Profit and loss; with a kostenplaats code only the result lines of that kostenplaats.</summary>
    public static async Task<object> ProfitAndLoss(Ctx ctx, string from, string to, string? costCentre = null)
    {
        ctx.Require(Permission.Read); Dates(from, to);
        await using var c = await ctx.Db.OpenAsync();
        Guid? ccId = null;
        if (!string.IsNullOrWhiteSpace(costCentre))
        {
            var code = CostCentres.NormalizeCode(costCentre);
            ccId = await c.QuerySingleOrDefaultAsync<Guid?>("select id from cost_centre where workspace_id=@ws and code=@code", new { ws = ctx.WorkspaceId, code })
                ?? throw AppError.NotFound($"Kostenplaats {code} niet gevonden");
        }
        var rows = (await c.QueryAsync(
            """
            select a.code, a.name, a.type, sum(l.debit - l.credit) as dmc
              from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
              join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
             where l.workspace_id=@ws and a.type in ('revenue','expense') and e.posting_date between @from::date and @to::date and e.source_type <> 'year_end_close'
               and (@ccId::uuid is null or l.cost_centre_id = @ccId::uuid)
             group by a.code, a.name, a.type order by a.code
            """, new { ws = ctx.WorkspaceId, from, to, ccId }))
            .Select(r => new { code = (string)r.code, name = (string)r.name, type = (string)r.type, amount = Natural((string)r.type, (decimal)r.dmc) }).ToList();
        var revenue = rows.Where(r => r.type == "revenue").Sum(r => r.amount);
        var expenses = rows.Where(r => r.type == "expense").Sum(r => r.amount);
        return new
        {
            from, to, costCentre = ccId is null ? null : CostCentres.NormalizeCode(costCentre), ledgerCutoff = await Cutoff(c, ctx),
            rows = rows.Select(r => new { r.code, r.name, r.type, amount = Money.Str(r.amount) }),
            revenue = Money.Str(revenue), expenses = Money.Str(expenses), result = Money.Str(revenue - expenses),
        };
    }

    /// <summary>
    /// Result per kostenplaats. Lines posted before kostenplaatsen existed appear as one "zonder kostenplaats" row,
    /// so the rows always add up to the total profit and loss of the period.
    /// </summary>
    public static async Task<Dictionary<string, object?>> ProfitAndLossByCostCentre(Ctx ctx, string from, string to, NpgsqlConnection? conn = null, NpgsqlTransaction? tx = null)
    {
        ctx.Require(Permission.Read); Dates(from, to);
        var own = conn is null; var c = conn ?? await ctx.Db.OpenAsync();
        try
        {
            var rows = (await c.QueryAsync(
                """
                select cc.code, cc.name,
                       coalesce(sum(l.credit - l.debit) filter (where a.type = 'revenue'), 0) as revenue,
                       coalesce(sum(l.debit - l.credit) filter (where a.type = 'expense'), 0) as expenses
                  from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
                  join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
                  left join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=l.cost_centre_id
                 where l.workspace_id=@ws and a.type in ('revenue','expense') and e.posting_date between @from::date and @to::date and e.source_type <> 'year_end_close'
                 group by cc.code, cc.name order by cc.code nulls last
                """, new { ws = ctx.WorkspaceId, from, to }, tx))
                .Select(r => (code: (string?)r.code, name: (string?)r.name ?? "Zonder kostenplaats", revenue: (decimal)r.revenue, expenses: (decimal)r.expenses)).ToList();
            var revenue = rows.Sum(r => r.revenue);
            var expenses = rows.Sum(r => r.expenses);
            return new()
            {
                ["from"] = from, ["to"] = to, ["ledgerCutoff"] = await Cutoff(c, ctx, tx),
                ["rows"] = rows.Select(r => new Dictionary<string, object?>
                {
                    ["code"] = r.code, ["name"] = r.name, ["revenue"] = Money.Str(r.revenue), ["expenses"] = Money.Str(r.expenses), ["result"] = Money.Str(r.revenue - r.expenses),
                }).ToList(),
                ["revenue"] = Money.Str(revenue), ["expenses"] = Money.Str(expenses), ["result"] = Money.Str(revenue - expenses),
            };
        }
        finally { if (own) await c.DisposeAsync(); }
    }

    public static async Task<object> BalanceSheet(Ctx ctx, string asOf)
    {
        ctx.Require(Permission.Read); Dates(asOf);
        await using var c = await ctx.Db.OpenAsync();
        var rows = (await c.QueryAsync(
            """
            select a.code, a.name, a.type, sum(l.debit - l.credit) as dmc
              from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
              join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
             where l.workspace_id=@ws and e.posting_date <= @asOf::date
             group by a.code, a.name, a.type order by a.code
            """, new { ws = ctx.WorkspaceId, asOf })).Select(r => (Code: (string)r.code, Name: (string)r.name, Type: (string)r.type, Dmc: (decimal)r.dmc)).ToList();
        List<(string Code, string Name, decimal Amount)> Pick(string t) => rows.Where(r => r.Type == t).Select(r => (r.Code, r.Name, Natural(t, r.Dmc))).ToList();
        var assets = Pick("asset"); var liabilities = Pick("liability"); var equity = Pick("equity");
        var result = rows.Where(r => r.Type is "revenue" or "expense").Sum(r => -r.Dmc);
        var tA = assets.Sum(x => x.Amount); var tL = liabilities.Sum(x => x.Amount); var tE = equity.Sum(x => x.Amount) + result;
        object Out(List<(string Code, string Name, decimal Amount)> l) => l.Select(x => new { code = x.Code, name = x.Name, amount = Money.Str(x.Amount) });
        return new
        {
            asOf, ledgerCutoff = await Cutoff(c, ctx), assets = Out(assets), liabilities = Out(liabilities), equity = Out(equity), currentResult = Money.Str(result),
            totals = new { assets = Money.Str(tA), liabilities = Money.Str(tL), equityIncludingResult = Money.Str(tE) }, balanced = tA == tL + tE,
        };
    }

    static readonly string[] AgeBuckets = ["niet vervallen", "1-30 dagen", "31-60 dagen", "61-90 dagen", "> 90 dagen"];

    /// <summary>Sets the age bucket on every open row and returns the total per bucket.</summary>
    static Dictionary<string, string> Age(List<Dictionary<string, object?>> rows, string asOf)
    {
        var asOfDate = DateOnly.ParseExact(asOf, "yyyy-MM-dd");
        foreach (var r in rows)
        {
            var days = asOfDate.DayNumber - DateOnly.ParseExact((string)r["due_date"]!, "yyyy-MM-dd").DayNumber;
            r["bucket"] = AgeBuckets[days <= 0 ? 0 : days <= 30 ? 1 : days <= 60 ? 2 : days <= 90 ? 3 : 4];
        }
        return AgeBuckets.ToDictionary(b => b, b => Money.Str(rows.Where(r => (string)r["bucket"]! == b).Sum(r => (decimal)r["outstanding"]!)));
    }

    /// <summary>Receivables ageing as of a date, rebuilt from posting dates so history stays correct.</summary>
    public static async Task<Dictionary<string, object?>> ReceivablesAgeing(Ctx ctx, string asOf, NpgsqlConnection? conn = null, NpgsqlTransaction? tx = null)
    {
        ctx.Require(Permission.Read); Dates(asOf);
        var own = conn is null; var c = conn ?? await ctx.Db.OpenAsync();
        try
        {
            var rows = Rows.Many(await c.QueryAsync(
                """
                select i.id, i.number, i.invoice_date, i.due_date, i.gross_total, p.name as customer_name,
                  (i.gross_total
                   + coalesce((select sum(cn.gross_total) from sales_invoice cn where cn.workspace_id=i.workspace_id and cn.credits_invoice_id=i.id and cn.status='issued' and cn.invoice_date <= @asOf::date),0)
                   - coalesce((select sum(a.amount) from allocation a join journal_entry e on e.workspace_id=a.workspace_id and e.id=a.journal_entry_id
                                where a.workspace_id=i.workspace_id and a.invoice_id=i.id and e.posting_date <= @asOf::date),0)
                   + coalesce((select sum(a.amount) from allocation a join journal_entry e on e.workspace_id=a.workspace_id and e.id=a.reversal_entry_id
                                where a.workspace_id=i.workspace_id and a.invoice_id=i.id and e.posting_date <= @asOf::date),0))::numeric(19,2) as outstanding
                  from sales_invoice i join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
                 where i.workspace_id=@ws and i.status='issued' and i.kind in ('invoice','opening_item') and i.invoice_date <= @asOf::date
                 order by i.due_date
                """, new { ws = ctx.WorkspaceId, asOf }, tx)).Where(r => (decimal)r["outstanding"]! != 0).ToList();
            var buckets = Age(rows, asOf);
            var total = rows.Sum(r => (decimal)r["outstanding"]!);
            var control = await c.QuerySingleAsync<decimal>(
                """
                select coalesce(sum(l.debit-l.credit),0)::numeric(19,2) from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
                  join account a on a.workspace_id=l.workspace_id and a.id=l.account_id where l.workspace_id=@ws and a.system_role='receivables' and e.posting_date <= @asOf::date
                """, new { ws = ctx.WorkspaceId, asOf }, tx);
            return new()
            {
                ["asOf"] = asOf, ["ledgerCutoff"] = await Cutoff(c, ctx, tx), ["rows"] = rows, ["buckets"] = buckets, ["total"] = Money.Str(total),
                ["controlAccountBalance"] = control, ["reconciled"] = total == control,
            };
        }
        finally { if (own) await c.DisposeAsync(); }
    }

    // A bill counts from its posting date until its reversal (on the same date), a payment until its reversal is posted: the same dates as account 1600.
    const string PayablesAsOfSql = """
        select b.id, b.supplier_reference, b.supplier_id, b.bill_date, b.due_date, b.gross, p.name as supplier_name,
          (case when rev.posting_date <= @asOf::date then 0 else b.gross end
           - coalesce((select sum(x.amount) from bill_payment x join journal_entry e on e.workspace_id=x.workspace_id and e.id=x.journal_entry_id
                        where x.workspace_id=b.workspace_id and x.bill_id=b.id and e.posting_date <= @asOf::date),0)
           + coalesce((select sum(x.amount) from bill_payment x join journal_entry e on e.workspace_id=x.workspace_id and e.id=x.reversal_entry_id
                        where x.workspace_id=b.workspace_id and x.bill_id=b.id and e.posting_date <= @asOf::date),0))::numeric(19,2) as outstanding
          from purchase_bill b join party p on p.workspace_id=b.workspace_id and p.id=b.supplier_id
          join journal_entry j on j.workspace_id=b.workspace_id and j.id=b.journal_entry_id
          left join journal_entry rev on rev.workspace_id=b.workspace_id and rev.id=b.reversal_entry_id
         where b.workspace_id=@ws and j.posting_date <= @asOf::date
         order by b.due_date, b.supplier_reference
        """;

    /// <summary>What is owed to suppliers as of a date: per bill with its age, and per supplier.</summary>
    public static async Task<Dictionary<string, object?>> PayablesAgeing(Ctx ctx, string asOf, NpgsqlConnection? conn = null, NpgsqlTransaction? tx = null)
    {
        ctx.Require(Permission.Read); Dates(asOf);
        var own = conn is null; var c = conn ?? await ctx.Db.OpenAsync();
        try
        {
            var rows = Rows.Many(await c.QueryAsync(PayablesAsOfSql, new { ws = ctx.WorkspaceId, asOf }, tx)).Where(r => (decimal)r["outstanding"]! != 0).ToList();
            var buckets = Age(rows, asOf);
            var suppliers = rows.GroupBy(r => (Guid)r["supplier_id"]!)
                .Select(g => new { supplier_name = (string)g.First()["supplier_name"]!, outstanding = g.Sum(r => (decimal)r["outstanding"]!) })
                .OrderByDescending(s => s.outstanding).ThenBy(s => s.supplier_name, StringComparer.Ordinal).ToList();
            var total = rows.Sum(r => (decimal)r["outstanding"]!);
            var control = await c.QuerySingleAsync<decimal>(
                """
                select coalesce(sum(l.credit-l.debit),0)::numeric(19,2) from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
                  join account a on a.workspace_id=l.workspace_id and a.id=l.account_id where l.workspace_id=@ws and a.system_role='payables' and e.posting_date <= @asOf::date
                """, new { ws = ctx.WorkspaceId, asOf }, tx);
            return new()
            {
                ["asOf"] = asOf, ["ledgerCutoff"] = await Cutoff(c, ctx, tx), ["rows"] = rows, ["suppliers"] = suppliers, ["buckets"] = buckets, ["total"] = Money.Str(total),
                ["controlAccountBalance"] = control, ["reconciled"] = total == control,
            };
        }
        finally { if (own) await c.DisposeAsync(); }
    }

    public sealed record VatPeriod(List<Dictionary<string, object?>> Facts, VatReturnCalc Calc, decimal LedgerOutput, decimal LedgerInput)
    {
        public bool Reconciled => LedgerOutput == Calc.OutputVat && LedgerInput == Calc.InputVat;
    }

    /// <summary>
    /// VAT facts of a period next to the movement on 1810/1820. Clearing a filed return and an opening balance also touch
    /// those accounts, but are not VAT of the period itself. Corrections in a suppletie are left out on both sides.
    /// </summary>
    internal static async Task<VatPeriod> VatState(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string from, string to)
    {
        var facts = Rows.Many(await c.QueryAsync(
            $"""
            select rubric, vat_code, sum(base)::numeric(19,2) as base, sum(vat)::numeric(19,2) as vat, count(*)::int as facts from tax_fact t
             where workspace_id=@ws and tax_date between @from::date and @to::date and not {VatCorrections.InSupplementSql} group by rubric, vat_code order by rubric, vat_code
            """, new { ws, from, to }, tx));
        var led = (await c.QueryAsync(
            $"""
            select a.system_role, coalesce(sum(l.credit - l.debit),0) as cmd
              from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
              join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
             where l.workspace_id=@ws and a.system_role in ('vat_output','vat_input') and e.posting_date between @from::date and @to::date
               and e.source_type not in ('vat_return','vat_supplement','opening_balance')
               and not exists (select 1 from tax_fact t where t.workspace_id=e.workspace_id and t.journal_entry_id=e.id and {VatCorrections.InSupplementSql})
             group by a.system_role
            """, new { ws, from, to }, tx)).ToDictionary(r => (string)r.system_role, r => (decimal)r.cmd);
        var calc = VatReturn.Calculate(facts.Select(f => ((string)f["rubric"]!, (decimal)f["base"]!, (decimal)f["vat"]!)));
        return new(facts, calc, led.GetValueOrDefault("vat_output"), -led.GetValueOrDefault("vat_input"));
    }

    /// <summary>
    /// Services to businesses in other EU countries per VAT number, for the ICP statement. The total equals box 3b, because
    /// both come from the same facts. The number is the one on the invoice; a credit note follows the invoice it credits.
    /// </summary>
    static async Task<List<Dictionary<string, object?>>> Icp(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string from, string to) => Rows.Many(await c.QueryAsync(
        $"""
        select x.vat_number, max(x.country) as country, max(x.name) as customer_name, sum(x.base)::numeric(19,2) as services
          from (select t.base, s->>'vat' as vat_number, s->>'country' as country, s->>'name' as name
                  from tax_fact t join sales_invoice i on i.workspace_id=t.workspace_id and i.id=t.source_id
                  left join sales_invoice o on o.workspace_id=i.workspace_id and o.id=i.credits_invoice_id
                  cross join lateral (select coalesce(o.snapshot, i.snapshot)->'customer' as s) snap
                 where t.workspace_id=@ws and t.source_type='sales_invoice' and t.rubric='3b' and t.tax_date between @from::date and @to::date and not {VatCorrections.InSupplementSql}) x
         group by x.vat_number order by x.vat_number
        """, new { ws, from, to }, tx));

    /// <summary>VAT per return rubric, reconciled to the VAT control accounts over the same dates.</summary>
    public static async Task<Dictionary<string, object?>> VatOverview(Ctx ctx, string from, string to, NpgsqlConnection? conn = null, NpgsqlTransaction? tx = null)
    {
        ctx.Require(Permission.Read); Dates(from, to);
        var own = conn is null; var c = conn ?? await ctx.Db.OpenAsync();
        try
        {
            var v = await VatState(c, tx, ctx.WorkspaceId, from, to);
            var r = v.Calc;
            return new()
            {
                ["from"] = from, ["to"] = to, ["ledgerCutoff"] = await Cutoff(c, ctx, tx), ["basis"] = await CashBasis.Applies(c, tx, ctx.WorkspaceId, to) ? "kasstelsel" : "factuurstelsel", ["waitingVat"] = Money.Str(await CashBasis.Waiting(c, tx, ctx.WorkspaceId, to)), ["rubrics"] = v.Facts,
                ["boxes"] = VatReturns.Boxes(r), ["icp"] = await Icp(c, tx, ctx.WorkspaceId, from, to),
                ["outputVat"] = Money.Str(r.OutputVat), ["inputVat"] = Money.Str(r.InputVat), ["netPayable"] = Money.Str(r.NetPayable),
                ["payableWholeEuros"] = r.PayableWholeEuros.ToString("0"), ["roundingAdvantage"] = Money.Str(r.RoundingAdvantage),
                ["ledger"] = new { outputVat = Money.Str(v.LedgerOutput), inputVat = Money.Str(v.LedgerInput) },
                ["reconciled"] = v.Reconciled,
                ["note"] = "Concept voor controle. Indienen gebeurt buiten deze applicatie (Mijn Belastingdienst Zakelijk of via je boekhouder). Btw die je met een suppletie hebt gecorrigeerd, staat niet in dit overzicht.",
            };
        }
        finally { if (own) await c.DisposeAsync(); }
    }

    public static async Task<Dictionary<string, object?>> GeneralLedger(Ctx ctx, string from, string to, string? accountCode, NpgsqlConnection? conn = null, NpgsqlTransaction? tx = null)
    {
        ctx.Require(Permission.Read); Dates(from, to);
        var own = conn is null; var c = conn ?? await ctx.Db.OpenAsync();
        try
        {
            var lines = Rows.Many(await c.QueryAsync(
                """
                select e.entry_no, e.id as entry_id, e.posting_date, e.description as entry_description, e.source_type, e.source_id, e.reverses_entry_id,
                       a.code, a.name, a.rgs_code, l.line_no, l.debit, l.credit, l.description,
                       cc.code as cost_centre, cc.name as cost_centre_name
                  from journal_line l join journal_entry e on e.workspace_id=l.workspace_id and e.id=l.entry_id
                  join account a on a.workspace_id=l.workspace_id and a.id=l.account_id
                  left join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=l.cost_centre_id
                 where l.workspace_id=@ws and e.posting_date between @from::date and @to::date and (@acc::text is null or a.code=@acc)
                 order by e.posting_date, e.entry_no, l.line_no
                """, new { ws = ctx.WorkspaceId, from, to, acc = accountCode }, tx));
            return new() { ["from"] = from, ["to"] = to, ["ledgerCutoff"] = await Cutoff(c, ctx, tx), ["lines"] = lines };
        }
        finally { if (own) await c.DisposeAsync(); }
    }

    public static async Task<object> AuditLog(Ctx ctx, int limit)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select a.id, a.created_at, a.action, a.target_type, a.target_id, a.data::text as data, a.correlation_id, u.display_name as actor
              from audit_event a left join app_user u on u.id=a.actor_id where a.workspace_id=@ws order by a.id desc limit @limit
            """, new { ws = ctx.WorkspaceId, limit = Math.Clamp(limit, 1, 1000) }));
    }

    // ------------------------------------------------------------ accountant export

    /// <summary>CSV cell. Text a spreadsheet could execute as a formula gets a leading quote; numbers are left alone.</summary>
    public static string CsvCell(object? v, bool numeric = false)
    {
        var s = v switch { null => "", decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture), _ => v.ToString() ?? "" };
        if (!numeric && s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;
        return s.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    static string ToCsv(string[] header, IEnumerable<object?[]> rows, params int[] numericCols)
    {
        var sb = new StringBuilder(string.Join(';', header)).Append("\r\n");
        foreach (var r in rows) sb.Append(string.Join(';', r.Select((v, i) => CsvCell(v, numericCols.Contains(i))))).Append("\r\n");
        return sb.ToString();
    }

    public const string ExportSchemaVersion = "accountant-export-v4";

    public static async Task<object> AccountantExport(Ctx ctx, string? from, string? to)
    {
        ctx.Require(Permission.Export); Dates(from, to);
        // One repeatable-read, read-only snapshot so every file describes the same ledger state.
        await using var c = await ctx.Db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await c.ExecuteAsync("set transaction read only", transaction: tx);
        var gl = await GeneralLedger(ctx, from!, to!, null, c, tx);
        var tb = await TrialBalance(ctx, from!, to!, c, tx);
        var ar = await ReceivablesAgeing(ctx, to!, c, tx);
        var ap = await PayablesAgeing(ctx, to!, c, tx);
        var vat = await VatOverview(ctx, from!, to!, c, tx);
        var kp = await ProfitAndLossByCostCentre(ctx, from!, to!, c, tx);
        await tx.CommitAsync();
        static IEnumerable<Dictionary<string, object?>> L(object? o) => (List<Dictionary<string, object?>>)o!;
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            // v4: rgs appended to grootboek and proefbalans. v3: openstaande_inkoop.csv added. v2: kostenplaats columns appended at the end, so v1 readers that go by position keep working.
            ["grootboek.csv"] = ToCsv(["boekingsnr", "datum", "omschrijving", "bron", "rekening", "rekeningnaam", "debet", "credit", "regelomschrijving", "kostenplaats", "kostenplaatsnaam", "rgs"],
                L(gl["lines"]).Select(l => new[] { l["entry_no"], l["posting_date"], l["entry_description"], l["source_type"], l["code"], l["name"], l["debit"], l["credit"], l["description"], l["cost_centre"], l["cost_centre_name"], l["rgs_code"] }), 0, 6, 7),
            ["kostenplaatsen.csv"] = ToCsv(["kostenplaats", "naam", "opbrengsten", "kosten", "resultaat"],
                L(kp["rows"]).Select(r => new[] { r["code"], r["name"], r["revenue"], r["expenses"], r["result"] }), 2, 3, 4),
            ["proefbalans.csv"] = ToCsv(["rekening", "naam", "type", "begin", "debet", "credit", "eind", "rgs"],
                L(tb["rows"]).Select(r => new[] { r["code"], r["name"], r["type"], r["opening"], r["debit"], r["credit"], r["closing"], r["rgs_code"] }), 3, 4, 5, 6),
            ["openstaande_posten.csv"] = ToCsv(["factuur", "klant", "factuurdatum", "vervaldatum", "bedrag", "openstaand", "ouderdom"],
                L(ar["rows"]).Select(r => new[] { r["number"], r["customer_name"], r["invoice_date"], r["due_date"], r["gross_total"], r["outstanding"], r["bucket"] }), 4, 5),
            ["openstaande_inkoop.csv"] = ToCsv(["factuur", "leverancier", "factuurdatum", "vervaldatum", "bedrag", "openstaand", "ouderdom"],
                L(ap["rows"]).Select(r => new[] { r["supplier_reference"], r["supplier_name"], r["bill_date"], r["due_date"], r["gross"], r["outstanding"], r["bucket"] }), 4, 5),
            ["btw.csv"] = ToCsv(["rubriek", "btw_code", "grondslag", "btw", "aantal"],
                L(vat["rubrics"]).Select(r => new[] { r["rubric"], r["vat_code"], r["base"], r["vat"], r["facts"] }), 2, 3, 4),
        };
        var manifest = new
        {
            schemaVersion = ExportSchemaVersion, currency = "EUR", decimalSeparator = ".", delimiter = ";", encoding = "UTF-8",
            period = new { from, to }, ledgerCutoff = gl["ledgerCutoff"], generatedAt = DateTime.UtcNow,
            checks = new { trialBalanceBalanced = tb["balanced"], receivablesReconciled = ar["reconciled"], payablesReconciled = ap["reconciled"], vatReconciled = vat["reconciled"] },
            files = files.Select(f => new { name = f.Key, bytes = Encoding.UTF8.GetByteCount(f.Value), sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(f.Value))) }),
        };
        await Ledger.Command(ctx, async (cc, t) => { await ctx.Audit(cc, t, "export.created", "workspace", ctx.WorkspaceId, new { from, to, ledgerCutoff = gl["ledgerCutoff"] }); return 0; });
        return new { manifest, files };
    }
}
