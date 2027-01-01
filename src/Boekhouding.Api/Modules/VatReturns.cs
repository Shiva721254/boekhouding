using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record VatReturnInput(string? From, string? To, string? FiledOn);
public sealed record VatReturnUndoInput(string? Reason);

/// <summary>
/// Marks a VAT return as filed (migration 030). Filing itself happens at the Belastingdienst. Here the filed amounts are
/// kept, 1810 and 1820 are cleared against 1830 on the filing date, and the database refuses new VAT in that period.
/// The months stay open for entries without VAT, such as year-end bookings.
/// </summary>
public static class VatReturns
{
    public const string SourceType = "vat_return";
    sealed record Check(string Code, string Message);
    sealed record State(VatReturnCalc Calc, List<Check> Blockers, List<Check> Warnings);

    static string Nl(DateOnly d) => d.ToString("dd-MM-yyyy");
    static string Label(DateOnly from, DateOnly to) => $"{Nl(from)} t/m {Nl(to)}";

    /// <summary>A return covers one calendar month, quarter or year.</summary>
    static (DateOnly From, DateOnly To) Range(string? from, string? to)
    {
        if (!Sales.IsDate(from) || !Sales.IsDate(to)) throw AppError.Invalid("Datum als jjjj-mm-dd");
        var (f, t) = (DateOnly.ParseExact(from!, "yyyy-MM-dd"), DateOnly.ParseExact(to!, "yyyy-MM-dd"));
        var fits = f.Day == 1 && new[] { 1, 3, 12 }.Any(months => (f.Month - 1) % months == 0 && f.AddMonths(months).AddDays(-1) == t);
        return fits ? (f, t) : throw AppError.Invalid("Een btw-aangifte gaat over een hele maand, een kwartaal of een kalenderjaar.");
    }

    static async Task<State> Evaluate(NpgsqlConnection c, NpgsqlTransaction? tx, Ctx ctx, DateOnly from, DateOnly to)
    {
        var args = new { ws = ctx.WorkspaceId, from = $"{from:yyyy-MM-dd}", to = $"{to:yyyy-MM-dd}" };
        var vat = await Reporting.VatState(c, tx, ctx.WorkspaceId, args.from, args.to);
        var blockers = new List<Check>();
        if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from vat_return where workspace_id=@ws and undone_at is null and start_date <= @to::date and end_date >= @from::date)", args, tx))
            blockers.Add(new("VAT_RETURN_FILED", "De aangifte over (een deel van) deze periode is al als ingediend gemarkeerd."));
        if (InvoiceDeadline.DutchToday() <= to) blockers.Add(new("PERIOD_NOT_ENDED", $"Deze periode loopt nog tot en met {Nl(to)}. Aangifte doen kan pas daarna."));
        if (!vat.Reconciled) blockers.Add(new("VAT_NOT_RECONCILED", "Het btw-overzicht sluit niet aan op het grootboek. Zoek eerst het verschil op 1810 en 1820 uit."));
        if (await VatCorrections.OverLimit(c, tx, ctx.WorkspaceId, args.from, args.to))
            blockers.Add(new("SUPPLEMENT_REQUIRED", "In deze periode staan correcties op eerdere aangiften van samen meer dan € 1.000. Die mogen niet mee in deze aangifte. Dien eerst een suppletie in en markeer die hieronder."));
        var warnings = new List<Check>();
        if (await c.ExecuteScalarAsync<bool>(
            """
            select exists(select 1 from tax_fact t where t.workspace_id=@ws and t.tax_date < @from::date and not exists
              (select 1 from vat_return r where r.workspace_id=t.workspace_id and r.undone_at is null and t.tax_date between r.start_date and r.end_date))
            """, args, tx))
            warnings.Add(new("EARLIER_NOT_FILED", "Er is btw geboekt in een eerdere periode waarvan de aangifte nog niet als ingediend is gemarkeerd."));
        if (await CashBasis.Applies(c, tx, ctx.WorkspaceId, args.to) && await CashBasis.UnmatchedReceipts(c, tx, ctx.WorkspaceId, args.from, args.to) is > 0 and var unmatched)
            warnings.Add(new("RECEIPTS_NOT_MATCHED", $"Er staan in deze periode nog {unmatched} ontvangsten open bij Bank. Met het kasstelsel telt de btw pas mee als je een ontvangst aan een factuur koppelt. Verwerk ze eerst."));
        if (await EuConsumers.ForPeriod(c, tx, ctx.WorkspaceId, from, to) is { } limit) warnings.Add(new(limit.Code, limit.Message));
        return new(vat.Calc, blockers, warnings);
    }

    /// <summary>Empties 1810 and 1820, puts the whole-euro amount on 1830 and the rounding advantage on its own account.</summary>
    internal static async Task<List<PostingLine>> Settlement(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, decimal outputVat, decimal inputVat, decimal payable, string form = "aangifte")
    {
        async Task<PostingLine> Line(string role, decimal debit, string description)
        {
            var account = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, role);
            return new(account, Math.Max(debit, 0), Math.Max(-debit, 0), null, description);
        }
        return
        [
            await Line("vat_output", outputVat, "Verschuldigde btw"),
            await Line("vat_input", -inputVat, "Voorbelasting"),
            await Line("vat_settlement", -payable, $"Btw volgens {form}"),
            await Line("vat_rounding", -(outputVat - inputVat - payable), "Afronding op hele euro's"),
        ];
    }

    /// <summary>Posts the exact opposite of a clearing entry.</summary>
    internal static async Task<Guid> Mirror(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid entry, string date, string description, string sourceType, Guid sourceId, string key)
    {
        var lines = (await c.QueryAsync("select account_id, debit, credit, description, cost_centre_id from journal_line where workspace_id=@ws and entry_id=@entry order by line_no", new { ws = ctx.WorkspaceId, entry }, tx))
            .Select(l => new PostingLine((Guid)l.account_id, (decimal)l.credit, (decimal)l.debit, null, (string)l.description, (Guid?)l.cost_centre_id)).ToList();
        return (await Ledger.Post(c, tx, ctx, new PostingCommand(date, description, sourceType, sourceId, key, lines, entry))).EntryId;
    }

    internal static object Boxes(VatReturnCalc r) => r.Boxes.Select(b => new
    {
        rubric = b.Rubric, @base = Money.Str(b.Base), vat = Money.Str(b.Vat),
        baseWholeEuros = b.BaseWholeEuros?.ToString("0"), vatWholeEuros = b.VatWholeEuros.ToString("0"),
    }).ToList();

    static object Out(Check x) => new { code = x.Code, message = x.Message };

    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select r.id, r.start_date, r.end_date, r.filed_on, r.payable::text as payable, r.journal_entry_id, r.undone_at, r.undo_reason, u.display_name as filed_by
              from vat_return r join app_user u on u.id=r.filed_by where r.workspace_id=@ws order by r.start_date desc, r.created_at desc
            """, new { ws = ctx.WorkspaceId }));
    }

    public static async Task<object> Preview(Ctx ctx, string? from, string? to)
    {
        ctx.Require(Permission.Read);
        var (f, t) = Range(from, to);
        await using var c = await ctx.Db.OpenAsync();
        var s = await Evaluate(c, null, ctx, f, t);
        return new { from, to, payable = s.Calc.PayableWholeEuros.ToString("0"), blockers = s.Blockers.Select(Out), warnings = s.Warnings.Select(Out), canFile = s.Blockers.Count == 0 };
    }

    public static async Task<Recorded> File(Ctx ctx, VatReturnInput input, string? idemKey)
    {
        ctx.Require(Permission.ManagePeriods);
        ctx.Require(Permission.Post);
        var (from, to) = Range(input.From, input.To);
        if (!Sales.IsDate(input.FiledOn)) throw AppError.Invalid("Vul de datum in waarop je de aangifte hebt ingediend.");
        var filedOn = DateOnly.ParseExact(input.FiledOn!, "yyyy-MM-dd");
        return await Idempotency.Run(ctx, idemKey, "vat_return.file", input, async (c, tx) =>
        {
            // Postings take a share lock on their period, so no VAT can slip in while the amounts are fixed.
            await c.ExecuteAsync("select 1 from fiscal_period where workspace_id=@ws and start_date between @from::date and @to::date order by start_date for update",
                new { ws = ctx.WorkspaceId, from = input.From, to = input.To }, tx);
            var s = await Evaluate(c, tx, ctx, from, to);
            if (s.Blockers.Count > 0) throw AppError.Conflict(s.Blockers[0].Code, s.Blockers[0].Message, new { blockers = s.Blockers.Select(Out) });
            if (filedOn <= to || filedOn > InvoiceDeadline.DutchToday()) throw AppError.Invalid($"De datum van indienen ligt na {Nl(to)} en niet in de toekomst.");
            var id = Guid.NewGuid();
            var lines = await Settlement(c, tx, ctx, s.Calc.OutputVat, s.Calc.InputVat, s.Calc.PayableWholeEuros);
            Guid? entry = lines.All(l => l.Debit == 0 && l.Credit == 0) ? null
                : (await Ledger.Post(c, tx, ctx, new PostingCommand(input.FiledOn!, $"Btw-aangifte {Label(from, to)}", SourceType, id, $"vat_return:{id}", lines))).EntryId;
            await c.ExecuteAsync(
                """
                insert into vat_return (workspace_id, id, start_date, end_date, filed_on, boxes, output_vat, input_vat, payable, journal_entry_id, filed_by)
                values (@ws,@id,@from::date,@to::date,@filedOn::date,@boxes::jsonb,@output,@input,@payable,@entry,@actor)
                """, new { ws = ctx.WorkspaceId, id, from = input.From, to = input.To, filedOn = input.FiledOn, boxes = JsonSerializer.Serialize(Boxes(s.Calc), Api.JsonOptions),
                    output = s.Calc.OutputVat, input = s.Calc.InputVat, payable = s.Calc.PayableWholeEuros, entry, actor = ctx.UserId }, tx);
            var payable = s.Calc.PayableWholeEuros.ToString("0");
            await ctx.Audit(c, tx, "vat_return.filed", "vat_return", id, new { from = input.From, to = input.To, filedOn = input.FiledOn, payable });
            return (201, (object)new { id, payable, journalEntryId = entry });
        });
    }

    /// <summary>For a return that was marked by mistake. A real change after filing is a correction, not an undo.</summary>
    public static async Task<Recorded> Undo(Ctx ctx, Guid id, VatReturnUndoInput input, string? idemKey)
    {
        ctx.Require(Permission.ReopenPeriod);
        ctx.Require(Permission.Post);
        var reason = (input.Reason ?? "").Trim();
        if (reason.Length is < 5 or > 500) throw AppError.Invalid("Geef een reden (5 tot 500 tekens).");
        return await Idempotency.Run(ctx, idemKey, "vat_return.undo", new { id, reason }, async (c, tx) =>
        {
            var r = await c.QuerySingleOrDefaultAsync("select * from vat_return where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
                ?? throw AppError.NotFound("Btw-aangifte niet gevonden");
            if (r.undone_at is not null) throw AppError.Conflict("ALREADY_UNDONE", "Deze markering is al ongedaan gemaakt.");
            string from = Rows.Date(r.start_date), to = Rows.Date(r.end_date), filedOn = Rows.Date(r.filed_on);
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from vat_return where workspace_id=@ws and undone_at is null and start_date > @to::date)", new { ws = ctx.WorkspaceId, to }, tx))
                throw AppError.Conflict("LATER_RETURN_FILED", "Er is al een latere aangifte als ingediend gemarkeerd. Maak eerst die ongedaan.");
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from tax_fact where workspace_id=@ws and corrects_date between @from::date and @to::date)", new { ws = ctx.WorkspaceId, from, to }, tx))
                throw AppError.Conflict("CORRECTIONS_BOOKED", "Er zijn al correcties op deze aangifte geboekt. De markering kan daarom niet meer ongedaan worden gemaakt.");
            Guid? reversal = r.journal_entry_id is Guid entry
                ? await Mirror(c, tx, ctx, entry, filedOn, $"Btw-aangifte {from} t/m {to} ongedaan gemaakt: {reason}", SourceType, id, $"vat_return_undo:{id}") : null;
            await c.ExecuteAsync("update vat_return set undone_at=now(), undone_by=@actor, undo_reason=@reason, reversal_entry_id=@reversal where workspace_id=@ws and id=@id",
                new { ws = ctx.WorkspaceId, id, actor = ctx.UserId, reason, reversal }, tx);
            await ctx.Audit(c, tx, "vat_return.undone", "vat_return", id, new { from, to, reason, reversalEntryId = reversal });
            return (200, (object)new { id, reversalEntryId = reversal });
        });
    }
}
