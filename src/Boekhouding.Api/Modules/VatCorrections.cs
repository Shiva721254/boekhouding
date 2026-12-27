using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record VatSupplementInput(string? FiledOn);

/// <summary>
/// Corrections of VAT in a return that is already filed (migration 031). A correction is booked in a later period and goes
/// along in that return. Above the limit it needs a suppletie: the user files it at the Belastingdienst and marks it here,
/// which clears those amounts against 1830 and keeps them out of the ordinary return.
/// </summary>
public static class VatCorrections
{
    public const string SourceType = "vat_supplement";
    /// <summary>Up to this net amount a correction may go in the next return (Belastingdienst, "Btw-aangifte corrigeren").</summary>
    public const decimal NextReturnLimit = 1000m;

    /// <summary>True for a tax_fact t that is covered by an active suppletie.</summary>
    internal const string InSupplementSql = """
        exists (select 1 from vat_supplement_fact l join vat_supplement s on s.workspace_id=l.workspace_id and s.id=l.supplement_id
                 where l.workspace_id=t.workspace_id and l.tax_fact_id=t.id and s.undone_at is null)
        """;
    const string InFiledReturnSql = """
        exists (select 1 from vat_return f where f.workspace_id=t.workspace_id and f.undone_at is null and t.tax_date between f.start_date and f.end_date)
        """;

    sealed record Fact(Guid Id, string Rubric, decimal Base, decimal Vat, string TaxDate);
    sealed record State(VatReturnCalc Corrected, List<Fact> Open, decimal OutputVat, decimal InputVat, decimal Payable)
    {
        public decimal Net => OutputVat - InputVat;
    }

    /// <summary>Is there an active filed return over this date?</summary>
    internal static Task<bool> IsFiled(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string date) => c.ExecuteScalarAsync<bool>(
        "select exists(select 1 from vat_return where workspace_id=@ws and undone_at is null and @date::date between start_date and end_date)", new { ws, date }, tx);

    /// <summary>
    /// The date on which VAT of <paramref name="original"/> is booked: that date itself, or a later one when its return is filed.
    /// </summary>
    internal static async Task<string> BookingDate(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string original, string? requested)
    {
        if (requested is not null && !Sales.IsDate(requested)) throw AppError.Invalid("Datum als jjjj-mm-dd");
        if (!await IsFiled(c, tx, ws, original))
            return requested is null || requested == original ? original
                : throw AppError.Invalid("Een aparte boekdatum is alleen nodig als de btw-aangifte over deze datum al is ingediend.");
        if (requested is null) throw AppError.Conflict("VAT_RETURN_FILED", "De btw-aangifte over deze datum is al ingediend. Kies een boekdatum na die aangifteperiode; de btw telt dan mee als correctie.");
        return string.CompareOrdinal(requested, original) > 0 ? requested : throw AppError.Invalid("De boekdatum van een correctie ligt na de oorspronkelijke datum.");
    }

    /// <summary>Does this period hold corrections that may not go in an ordinary return? Judged per corrected return and in total.</summary>
    internal static async Task<bool> OverLimit(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string from, string to)
    {
        var nets = (await c.QueryAsync<decimal>(
            $"""
            select sum(case when t.rubric like '5%' then -t.vat else t.vat end)
              from tax_fact t join vat_return r on r.workspace_id=t.workspace_id and r.undone_at is null and t.corrects_date between r.start_date and r.end_date
             where t.workspace_id=@ws and t.tax_date between @from::date and @to::date and not {InSupplementSql} group by r.id
            """, new { ws, from, to }, tx)).ToList();
        return nets.Append(nets.Sum()).Any(n => Math.Abs(n) > NextReturnLimit);
    }

    /// <summary>The corrected figures of a filed return, its corrections that are not in any return yet, and what a suppletie would settle.</summary>
    static async Task<State> Evaluate(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, Guid returnId)
    {
        var rows = (await c.QueryAsync(
            $"""
            select t.id, t.rubric, t.base, t.vat, t.tax_date, x.supplemented, t.tax_date between r.start_date and r.end_date as filed
              from vat_return r join tax_fact t on t.workspace_id=r.workspace_id and (t.tax_date between r.start_date and r.end_date or t.corrects_date between r.start_date and r.end_date)
              cross join lateral (select {InSupplementSql} as supplemented) x
             where r.workspace_id=@ws and r.id=@returnId
               and case when t.tax_date between r.start_date and r.end_date then not x.supplemented else x.supplemented or not {InFiledReturnSql} end
            """, new { ws, returnId }, tx)).ToList();
        static Fact ToFact(dynamic r) => new((Guid)r.id, (string)r.rubric, (decimal)r.@base, (decimal)r.vat, Rows.Date(r.tax_date));
        var corrected = VatReturn.Calculate(rows.Select(r => ((string)r.rubric, (decimal)r.@base, (decimal)r.vat)));
        var open = rows.Where(r => !(bool)r.filed && !(bool)r.supplemented).Select(r => (Fact)ToFact(r)).ToList();
        var settled = await c.QuerySingleAsync<decimal>(
            """
            select r.payable + coalesce((select sum(s.payable) from vat_supplement s where s.workspace_id=r.workspace_id and s.vat_return_id=r.id and s.undone_at is null),0)
              from vat_return r where r.workspace_id=@ws and r.id=@returnId
            """, new { ws, returnId }, tx);
        return new(corrected, open, open.Where(f => !VatReturn.IsInput(f.Rubric)).Sum(f => f.Vat), open.Where(f => VatReturn.IsInput(f.Rubric)).Sum(f => f.Vat), corrected.PayableWholeEuros - settled);
    }

    /// <summary>Filed returns with corrections that still have to be reported, and the supplements marked so far.</summary>
    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var returns = await c.QueryAsync("select id, start_date, end_date from vat_return where workspace_id=@ws and undone_at is null order by start_date", new { ws = ctx.WorkspaceId });
        var open = new List<(dynamic Return, State State)>();
        foreach (var r in returns)
        {
            var s = await Evaluate(c, null, ctx.WorkspaceId, (Guid)r.id);
            if (s.Open.Count > 0) open.Add((r, s));
        }
        // Together above the limit is above it for each: the strictest reading of the published rule.
        var total = Math.Abs(open.Sum(o => o.State.Net)) > NextReturnLimit;
        var supplements = Rows.Many(await c.QueryAsync(
            """
            select s.id, s.vat_return_id, r.start_date, r.end_date, s.filed_on, s.payable::text as payable, s.journal_entry_id, s.undone_at, s.undo_reason
              from vat_supplement s join vat_return r on r.workspace_id=s.workspace_id and r.id=s.vat_return_id where s.workspace_id=@ws order by s.created_at desc
            """, new { ws = ctx.WorkspaceId }));
        return new
        {
            open = open.Select(o => new
            {
                vatReturnId = (Guid)o.Return.id, start_date = (string)Rows.Date(o.Return.start_date), end_date = (string)Rows.Date(o.Return.end_date), count = o.State.Open.Count, net = Money.Str(o.State.Net),
                supplementRequired = total || Math.Abs(o.State.Net) > NextReturnLimit, correctedBoxes = VatReturns.Boxes(o.State.Corrected),
                correctedPayable = o.State.Corrected.PayableWholeEuros.ToString("0"), supplementPayable = o.State.Payable.ToString("0"),
            }),
            supplements,
        };
    }

    public static async Task<Recorded> FileSupplement(Ctx ctx, Guid returnId, VatSupplementInput input, string? idemKey)
    {
        ctx.Require(Permission.ManagePeriods);
        ctx.Require(Permission.Post);
        if (!Sales.IsDate(input.FiledOn)) throw AppError.Invalid("Vul de datum in waarop je de suppletie hebt ingediend.");
        var filedOn = input.FiledOn!;
        return await Idempotency.Run(ctx, idemKey, "vat_supplement.file", new { returnId, input }, async (c, tx) =>
        {
            var args = new { ws = ctx.WorkspaceId, returnId };
            var r = await c.QuerySingleOrDefaultAsync("select start_date, end_date, filed_on from vat_return where workspace_id=@ws and id=@returnId and undone_at is null for update", args, tx)
                ?? throw AppError.NotFound("Btw-aangifte niet gevonden");
            // The same locks as filing a return takes, so a correction cannot end up in both.
            await c.ExecuteAsync(
                """
                select 1 from fiscal_period p where p.workspace_id=@ws and exists (select 1 from tax_fact t join vat_return r on r.workspace_id=t.workspace_id and r.id=@returnId
                  where t.workspace_id=p.workspace_id and t.corrects_date between r.start_date and r.end_date and t.tax_date between p.start_date and p.end_date) order by p.start_date for update
                """, args, tx);
            var s = await Evaluate(c, tx, ctx.WorkspaceId, returnId);
            if (s.Open.Count == 0) throw AppError.Conflict("NO_OPEN_CORRECTIONS", "Er zijn geen correcties op deze aangifte die nog moeten worden doorgegeven.");
            var earliest = s.Open.Select(f => f.TaxDate).Append((string)Rows.Date(r.filed_on)).Max(StringComparer.Ordinal)!;
            if (string.CompareOrdinal(filedOn, earliest) < 0 || string.CompareOrdinal(filedOn, Sales.Today()) > 0)
                throw AppError.Invalid($"De datum van indienen ligt op of na {DateOnly.ParseExact(earliest, "yyyy-MM-dd"):dd-MM-yyyy}, de datum van de aangifte of de laatste correctie, en niet in de toekomst.");
            string from = Rows.Date(r.start_date), to = Rows.Date(r.end_date);
            var id = Guid.NewGuid();
            var lines = await VatReturns.Settlement(c, tx, ctx, s.OutputVat, s.InputVat, s.Payable, "suppletie");
            Guid? entry = lines.All(l => l.Debit == 0 && l.Credit == 0) ? null
                : (await Ledger.Post(c, tx, ctx, new PostingCommand(filedOn, $"Suppletie btw {from} t/m {to}", SourceType, id, $"vat_supplement:{id}", lines))).EntryId;
            await c.ExecuteAsync(
                """
                insert into vat_supplement (workspace_id, id, vat_return_id, filed_on, boxes, output_vat, input_vat, payable, journal_entry_id, filed_by)
                values (@ws,@id,@returnId,@filedOn::date,@boxes::jsonb,@output,@input,@payable,@entry,@actor)
                """, new { ws = ctx.WorkspaceId, id, returnId, filedOn, boxes = JsonSerializer.Serialize(VatReturns.Boxes(s.Corrected), Api.JsonOptions),
                    output = s.OutputVat, input = s.InputVat, payable = s.Payable, entry, actor = ctx.UserId }, tx);
            await c.ExecuteAsync("insert into vat_supplement_fact (workspace_id, supplement_id, tax_fact_id) select @ws, @id, unnest(@facts)",
                new { ws = ctx.WorkspaceId, id, facts = s.Open.Select(f => f.Id).ToArray() }, tx);
            var payable = s.Payable.ToString("0");
            await ctx.Audit(c, tx, "vat_supplement.filed", "vat_supplement", id, new { from, to, filedOn, payable });
            return (201, (object)new { id, payable, journalEntryId = entry });
        });
    }

    /// <summary>For a suppletie that was marked by mistake: its corrections are open again.</summary>
    public static async Task<Recorded> UndoSupplement(Ctx ctx, Guid id, VatReturnUndoInput input, string? idemKey)
    {
        ctx.Require(Permission.ReopenPeriod);
        ctx.Require(Permission.Post);
        var reason = (input.Reason ?? "").Trim();
        if (reason.Length is < 5 or > 500) throw AppError.Invalid("Geef een reden (5 tot 500 tekens).");
        return await Idempotency.Run(ctx, idemKey, "vat_supplement.undo", new { id, reason }, async (c, tx) =>
        {
            var args = new { ws = ctx.WorkspaceId, id };
            await c.ExecuteAsync("select 1 from vat_return where workspace_id=@ws and id=(select vat_return_id from vat_supplement where workspace_id=@ws and id=@id) for update", args, tx);
            await c.ExecuteAsync(
                """
                select 1 from fiscal_period p where p.workspace_id=@ws and exists (select 1 from vat_supplement_fact l join tax_fact t on t.workspace_id=l.workspace_id and t.id=l.tax_fact_id
                  where l.workspace_id=@ws and l.supplement_id=@id and t.tax_date between p.start_date and p.end_date) order by p.start_date for update
                """, args, tx);
            var s = await c.QuerySingleOrDefaultAsync("select * from vat_supplement where workspace_id=@ws and id=@id for update", args, tx) ?? throw AppError.NotFound("Suppletie niet gevonden");
            if (s.undone_at is not null) throw AppError.Conflict("ALREADY_UNDONE", "Deze markering is al ongedaan gemaakt.");
            // Otherwise the corrections would fall into a return that was filed without them.
            var blocked = await c.ExecuteScalarAsync<bool>(
                $"""
                select exists(select 1 from vat_supplement_fact x join tax_fact t on t.workspace_id=x.workspace_id and t.id=x.tax_fact_id where x.workspace_id=@ws and x.supplement_id=@id and {InFiledReturnSql})
                    or exists(select 1 from vat_supplement n join vat_supplement o on o.workspace_id=n.workspace_id and o.vat_return_id=n.vat_return_id and n.created_at > o.created_at
                               where o.workspace_id=@ws and o.id=@id and n.undone_at is null)
                """, args, tx);
            if (blocked) throw AppError.Conflict("LATER_RETURN_FILED", "Er is al een latere aangifte of suppletie als ingediend gemarkeerd. Maak eerst die ongedaan.");
            Guid? reversal = s.journal_entry_id is Guid entry
                ? await VatReturns.Mirror(c, tx, ctx, entry, (string)Rows.Date(s.filed_on), $"Suppletie btw ongedaan gemaakt: {reason}", SourceType, id, $"vat_supplement_undo:{id}") : null;
            await c.ExecuteAsync("update vat_supplement set undone_at=now(), undone_by=@actor, undo_reason=@reason, reversal_entry_id=@reversal where workspace_id=@ws and id=@id",
                new { ws = ctx.WorkspaceId, id, actor = ctx.UserId, reason, reversal }, tx);
            await ctx.Audit(c, tx, "vat_supplement.undone", "vat_supplement", id, new { reason, reversalEntryId = reversal });
            return (200, (object)new { id, reversalEntryId = reversal });
        });
    }
}
