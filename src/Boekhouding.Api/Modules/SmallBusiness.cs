using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record KorStartInput(string? StartsOn);
public sealed record KorEndInput(string? VatFrom);

/// <summary>
/// Taking part in the KOR (kleineondernemersregeling): when it starts and ends, the turnover against the limit, and which
/// VAT treatments fit a date. Joining and leaving is arranged with the Belastingdienst; this only records it.
/// </summary>
public static class SmallBusiness
{
    // Services taxed in another country do not count towards the limit (Belastingdienst, "Voorwaarden KOR").
    const string TurnoverSql =
        """
        select coalesce(sum(l.net),0) from sales_invoice i
          join sales_invoice_line l on l.workspace_id=i.workspace_id and l.invoice_id=i.id
         where i.workspace_id=@ws and i.status='issued' and i.kind in ('invoice','credit_note')
           and l.vat_code <> 'EU_B2B_SERVICES' and extract(year from i.supply_date)=@year
        """;

    static string Nl(string iso) => string.Join('-', iso.Split('-').Reverse());
    static DateOnly Day(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd");

    static Task<decimal> Turnover(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, int year) =>
        c.QuerySingleAsync<decimal>(TurnoverSql, new { ws, year }, tx);

    internal static Task<bool> Applies(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, string date) => c.ExecuteScalarAsync<bool>(
        "select exists(select 1 from kor_period where workspace_id=@ws and starts_on <= @date::date and (vat_from is null or vat_from > @date::date))", new { ws, date }, tx);

    public static async Task<object> Get(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var today = InvoiceDeadline.DutchToday();
        return new
        {
            active = await Applies(c, null, ctx.WorkspaceId, today.ToString("yyyy-MM-dd")),
            periods = Rows.Many(await c.QueryAsync("select id, starts_on, vat_from from kor_period where workspace_id=@ws order by starts_on", new { ws = ctx.WorkspaceId })),
            year = today.Year,
            turnover = Money.Str(await Turnover(c, null, ctx.WorkspaceId, today.Year)),
            limit = Money.Str(SmallBusinessScheme.TurnoverLimit),
        };
    }

    public static async Task<object> Start(Ctx ctx, KorStartInput input)
    {
        ctx.Require(Permission.ManageSettings);
        if (!Sales.IsDate(input.StartsOn)) throw AppError.Invalid("Vul de ingangsdatum in (jjjj-mm-dd).");
        var from = input.StartsOn!;
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            await RequireMayJoin(c, tx, ctx, Day(from));
            var id = await c.QuerySingleAsync<Guid>("insert into kor_period (workspace_id, starts_on, created_by) values (@ws,@from::date,@actor) returning id",
                new { ws = ctx.WorkspaceId, from, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, "kor.started", "kor_period", id, new { startsOn = from });
            return (object)new { id, startsOn = from, otherDocuments = await OtherDocuments(c, tx, ctx.WorkspaceId, from, inKor: true) };
        });
    }

    /// <summary>Also corrects the date of a period that already ended, as long as no later period exists.</summary>
    public static async Task<object> End(Ctx ctx, Guid id, KorEndInput input)
    {
        ctx.Require(Permission.ManageSettings);
        if (!Sales.IsDate(input.VatFrom)) throw AppError.Invalid("Vul de eerste dag in waarop je weer btw rekent (jjjj-mm-dd).");
        var vatFrom = input.VatFrom!;
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var startsOn = await RequireLatest(c, tx, ctx, id);
            if (string.CompareOrdinal(vatFrom, startsOn) <= 0) throw AppError.Invalid($"Deze datum moet na de ingangsdatum liggen ({Nl(startsOn)}).");
            await c.ExecuteAsync("update kor_period set vat_from=@vatFrom::date where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id, vatFrom }, tx);
            await ctx.Audit(c, tx, "kor.ended", "kor_period", id, new { vatFrom });
            return (object)new { id, vatFrom, otherDocuments = await OtherDocuments(c, tx, ctx.WorkspaceId, vatFrom, inKor: false) };
        });
    }

    /// <summary>Removes a period that was entered by mistake; refused once it has been used.</summary>
    public static async Task<object> Remove(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.ManageSettings);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await Lock(c, tx, ctx);
            var startsOn = await RequireLatest(c, tx, ctx, id);
            if (await OtherDocuments(c, tx, ctx.WorkspaceId, startsOn, inKor: false) > 0)
                throw AppError.Conflict("KOR_IN_USE", "Er zijn al facturen of bonnen onder de KOR geboekt. Vul een einddatum in, in plaats van de periode te verwijderen.");
            await c.ExecuteAsync("delete from kor_period where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id }, tx);
            await ctx.Audit(c, tx, "kor.removed", "kor_period", id, new { startsOn });
            return (object)new { id, removed = true };
        });
    }

    /// <summary>
    /// A sale belongs to the KOR when it is delivered while taking part. The invoice that takes the turnover of the calendar
    /// year over the limit already has VAT on its full amount, so it cannot be issued under the KOR.
    /// </summary>
    internal static async Task RequireSaleFits(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, InvoiceCalc k, string supplyDate)
    {
        var usesKor = k.Groups.Any(g => g.VatCode == SmallBusinessScheme.Code);
        if (!await Applies(c, tx, ws, supplyDate))
        {
            if (usesKor) throw NotTakingPart(supplyDate);
            return;
        }
        if (k.Groups.Any(g => g.VatCode != SmallBusinessScheme.Code))
            throw AppError.Conflict("KOR_APPLIES", $"Op {Nl(supplyDate)} doe je mee aan de KOR. Kies bij elke regel \"{Vat.Treatments[SmallBusinessScheme.Code].Label}\". Een dienst aan een ondernemer in een ander EU-land kan onder de KOR hier nog niet.");
        var year = Day(supplyDate).Year;
        var turnover = await Turnover(c, tx, ws, year) + k.Net;
        if (turnover > SmallBusinessScheme.TurnoverLimit)
            throw AppError.Conflict("KOR_LIMIT", $"Met deze factuur wordt je omzet over {year} {Money.Euro(turnover)}. Dat is meer dan {Money.Euro(SmallBusinessScheme.TurnoverLimit)}. Vanaf deze factuur reken je weer btw, over het hele bedrag. Meld je direct af bij de Belastingdienst, vul de einddatum in bij Periodes en logboek en kies het btw-tarief op deze factuur.");
    }

    /// <summary>Whether a purchase falls under the KOR. The VAT on it is then part of the cost.</summary>
    internal static async Task<bool> RequirePurchaseFits(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, VatTreatment t, string date)
    {
        var applies = await Applies(c, tx, ws, date);
        if (!applies && t.Code == SmallBusinessScheme.Code) throw NotTakingPart(date);
        if (applies && t.Code != SmallBusinessScheme.Code && t.DueRubric is null)
            throw AppError.Conflict("KOR_APPLIES", $"Op {Nl(date)} doe je mee aan de KOR. Je trekt de btw niet af. Kies \"{Vat.Treatments[SmallBusinessScheme.Code].Label}\" en vul het bedrag inclusief btw in.");
        return applies;
    }

    static AppError NotTakingPart(string date) =>
        AppError.Conflict("KOR_NOT_ACTIVE", $"Op {Nl(date)} doe je niet mee aan de KOR. Kies een andere btw-behandeling, of vul de ingangsdatum in bij Periodes en logboek.");

    // One change at a time per workspace, so two periods cannot overlap.
    static Task Lock(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx) =>
        c.ExecuteAsync("select 1 from workspace where id=@ws for update", new { ws = ctx.WorkspaceId }, tx);

    static async Task<string> RequireLatest(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id)
    {
        var latest = await c.QuerySingleOrDefaultAsync("select id, starts_on from kor_period where workspace_id=@ws order by starts_on desc limit 1", new { ws = ctx.WorkspaceId }, tx);
        if (latest is null || (Guid)latest.id != id) throw AppError.NotFound("Alleen de laatste KOR-periode kan worden gewijzigd.");
        return Rows.Date(latest.starts_on);
    }

    static async Task RequireMayJoin(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, DateOnly from)
    {
        var last = await c.QuerySingleOrDefaultAsync("select vat_from from kor_period where workspace_id=@ws order by starts_on desc limit 1", new { ws = ctx.WorkspaceId }, tx);
        if (last is not null)
        {
            if (last.vat_from is null) throw AppError.Conflict("KOR_ALREADY_ACTIVE", "Je doet al mee aan de KOR.");
            var earliest = SmallBusinessScheme.EarliestReturn(Day((string)Rows.Date(last.vat_from)));
            if (from < earliest) throw AppError.Conflict("KOR_TOO_SOON", $"Na afmelding kun je de rest van dat jaar en het hele volgende jaar niet meedoen. Opnieuw meedoen kan vanaf {earliest:dd-MM-yyyy}.");
        }
        foreach (var year in new[] { from.Year - 1, from.Year })
        {
            var turnover = await Turnover(c, tx, ctx.WorkspaceId, year);
            if (turnover > SmallBusinessScheme.TurnoverLimit)
                throw AppError.Conflict("KOR_LIMIT", $"Je omzet over {year} is {Money.Euro(turnover)}. Meedoen kan alleen als de omzet in het jaar van aanmelding en in het jaar daarvoor hoogstens {Money.Euro(SmallBusinessScheme.TurnoverLimit)} is.");
        }
    }

    /// <summary>Invoices and bills from this date on that were booked with the other rule; the user must check those.</summary>
    static Task<int> OtherDocuments(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string from, bool inKor) => c.QuerySingleAsync<int>(
        $"""
        select (select count(*) from sales_invoice i where i.workspace_id=@ws and i.status='issued' and i.kind='invoice' and i.supply_date >= @from::date
                   and exists (select 1 from sales_invoice_line l where l.workspace_id=@ws and l.invoice_id=i.id and l.vat_code {(inKor ? "<>" : "=")} 'KOR')
                   and not exists (select 1 from sales_invoice n where n.workspace_id=@ws and n.credits_invoice_id=i.id and n.status='issued'))::int
             + (select count(*) from purchase_bill b where b.workspace_id=@ws and b.kind='bill' and b.reversal_entry_id is null and b.bill_date >= @from::date
                   and b.vat_code {(inKor ? "<>" : "=")} 'KOR')::int
        """, new { ws, from }, tx);
}
