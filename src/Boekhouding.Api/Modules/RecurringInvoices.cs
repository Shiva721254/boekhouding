using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record RecurringInput(Guid InvoiceId, int IntervalMonths, string? StartDate, string? EndDate);

/// <summary>
/// Recurring invoices: on each date a draft is made like an issued invoice. The user checks and issues every draft;
/// nothing is numbered, booked or sent automatically.
/// </summary>
public static class RecurringInvoices
{
    /// <summary>Counted from the first date, so 31 January is followed by the end of February and then by 31 March again.</summary>
    public static DateOnly DateOf(DateOnly start, int intervalMonths, int no) => start.AddMonths(intervalMonths * no);

    static DateOnly D(object v) => DateOnly.ParseExact(Rows.Date(v), "yyyy-MM-dd");
    static string S(DateOnly d) => d.ToString("yyyy-MM-dd");

    /// <summary>The schedules that still run or are paused. A stopped one stays in the audit log.</summary>
    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select r.id, r.source_invoice_id, i.number, p.name as customer_name, i.gross_total, r.interval_months, r.start_date, r.end_date, r.next_date, r.drafts_made, r.status, r.last_error
              from recurring_invoice r
              join sales_invoice i on i.workspace_id=r.workspace_id and i.id=r.source_invoice_id
              join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
             where r.workspace_id=@ws and r.status <> 'stopped' order by r.next_date, p.name
            """, new { ws = ctx.WorkspaceId }));
    }

    public static async Task<Recorded> Create(Ctx ctx, RecurringInput input, string? idemKey, DateOnly? now = null)
    {
        ctx.Require(Permission.Post);
        var today = now ?? InvoiceDeadline.DutchToday();
        if (input.IntervalMonths is not (1 or 3 or 12)) throw AppError.Invalid("Kies elke maand, elk kwartaal of elk jaar.");
        if (!Sales.IsDate(input.StartDate) || (input.EndDate is not null && !Sales.IsDate(input.EndDate))) throw AppError.Invalid("Datums als jjjj-mm-dd.");
        var start = D(input.StartDate!);
        if (start < today) throw AppError.Invalid("De eerste datum mag niet in het verleden liggen.");
        if (input.EndDate is not null && D(input.EndDate) < start) throw AppError.Invalid("De einddatum ligt voor de eerste datum.");
        return await Idempotency.Run(ctx, idemKey, "recurring_invoice.create", input, async (c, tx) =>
        {
            // Lock the invoice, so two requests at once cannot both pass the check for an existing schedule.
            var src = await c.QuerySingleOrDefaultAsync("select kind, status, erased_at from sales_invoice where workspace_id=@ws and id=@id for update",
                new { ws = ctx.WorkspaceId, id = input.InvoiceId }, tx) ?? throw AppError.NotFound("Factuur niet gevonden");
            if ((string)src.kind != "invoice" || (string)src.status != "issued" || src.erased_at is not null)
                throw AppError.Conflict("NOT_REPEATABLE", "Alleen een uitgereikte factuur kan worden herhaald.");
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from recurring_invoice where workspace_id=@ws and source_invoice_id=@id and status <> 'stopped')",
                    new { ws = ctx.WorkspaceId, id = input.InvoiceId }, tx))
                throw AppError.Conflict("ALREADY_RECURRING", "Deze factuur wordt al herhaald.");
            var id = await c.QuerySingleAsync<Guid>(
                """
                insert into recurring_invoice (workspace_id, source_invoice_id, interval_months, start_date, end_date, next_date, created_by)
                values (@ws, @src, @months, @start::date, @end::date, @start::date, @actor) returning id
                """,
                new { ws = ctx.WorkspaceId, src = input.InvoiceId, months = input.IntervalMonths, start = input.StartDate, end = input.EndDate, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, "recurring_invoice.created", "recurring_invoice", id, new { input.InvoiceId, input.IntervalMonths, input.StartDate, input.EndDate });
            // A first date of today does not wait for the job.
            var made = await MakeDue(c, tx, ctx, id, today);
            return (201, (object)new { id, draftIds = made });
        });
    }

    /// <summary>Pause, resume or stop. Dates that passed during a pause are skipped, not made up afterwards.</summary>
    public static async Task<object> SetStatus(Ctx ctx, Guid id, string status, DateOnly? now = null)
    {
        ctx.Require(Permission.Post);
        var today = now ?? InvoiceDeadline.DutchToday();
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var r = await Lock(c, tx, ctx, id) ?? throw AppError.NotFound("Terugkerende factuur niet gevonden");
            string from = r.status;
            if (from == "stopped") throw AppError.Conflict("RECURRING_STOPPED", "Deze terugkerende factuur is al gestopt.");
            if (from == status) return (object)new { id, status };
            int no = r.next_no;
            if (status == "active")
                while (DateOf(D(r.start_date), (int)r.interval_months, no) < today) no++;
            var to = await Save(c, tx, ctx, r, no, 0, status);
            await ctx.Audit(c, tx, $"recurring_invoice.{to}", "recurring_invoice", id, new { from });
            return (object)new { id, status = to };
        });
    }

    static async Task<dynamic?> Lock(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id) =>
        await c.QuerySingleOrDefaultAsync("select * from recurring_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx);

    /// <summary>Stores the next date. After the end date there is none, so the schedule stops.</summary>
    static async Task<string> Save(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, dynamic r, int nextNo, int made, string status)
    {
        DateOnly next = DateOf(D(r.start_date), (int)r.interval_months, nextNo);
        if (r.end_date is not null && next > D(r.end_date)) status = "stopped";
        await c.ExecuteAsync("update recurring_invoice set next_no=@nextNo, next_date=@next::date, drafts_made=drafts_made+@made, status=@status, last_error=null where workspace_id=@ws and id=@id",
            new { ws = ctx.WorkspaceId, id = (Guid)r.id, nextNo, next = S(next), made, status }, tx);
        return status;
    }

    /// <summary>
    /// Makes a draft for every date up to today. The drafts and the new next date are saved together under a row lock,
    /// so a repeated or parallel run never makes the same draft twice. After an outage the missed dates are still made.
    /// </summary>
    static async Task<List<Guid>> MakeDue(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id, DateOnly today)
    {
        var made = new List<Guid>();
        var r = await Lock(c, tx, ctx, id);
        if (r is null || (string)r.status != "active") return made;
        var src = await c.QuerySingleAsync(
            """
            select i.id, i.number, i.customer_id, i.series_id, i.erased_at, p.payment_terms_days from sales_invoice i
              join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id where i.workspace_id=@ws and i.id=@id
            """, new { ws = ctx.WorkspaceId, id = (Guid)r.source_invoice_id }, tx);
        if (src.erased_at is not null) throw AppError.Conflict("INVOICE_ERASED", "De inhoud van de voorbeeldfactuur is na de bewaartermijn verwijderd.");
        var lines = (await c.QueryAsync(
            """
            select l.description, l.quantity, l.unit_price, l.vat_code, l.cost_centre_id, cc.is_active as cost_centre_active
              from sales_invoice_line l left join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=l.cost_centre_id
             where l.workspace_id=@ws and l.invoice_id=@id order by l.line_no
            """, new { ws = ctx.WorkspaceId, id = (Guid)src.id }, tx)).ToList();
        int no = r.next_no;
        DateOnly start = D(r.start_date);
        DateOnly? end = r.end_date is null ? null : D(r.end_date);
        for (var date = DateOf(start, (int)r.interval_months, no); date <= today && (end is null || date <= end); date = DateOf(start, (int)r.interval_months, ++no))
        {
            var day = S(date);
            var (draftId, _, k) = await Sales.InsertDraft(c, tx, ctx, (Guid)src.customer_id, (Guid)src.series_id, (day, day, Sales.DueDate(day, (int)src.payment_terms_days)), lines);
            await ctx.Audit(c, tx, "invoice.draft_recurring", "sales_invoice", draftId, new { recurringId = id, sourceNumber = (string)src.number, gross = Money.Str(k.Gross) });
            made.Add(draftId);
        }
        if (made.Count > 0) await Save(c, tx, ctx, r, no, made.Count, "active");
        return made;
    }

    /// <summary>The job: one transaction per schedule. A schedule that fails keeps its date and shows the reason; the next run tries again.</summary>
    public static async Task<JobResult> Run(Db db, DateOnly today, CancellationToken ct)
    {
        int made = 0, failed = 0;
        foreach (var ws in await db.WorkspaceIdsAsync())
        {
            var wdb = db.ForWorkspace(ws);
            List<(Guid Id, Guid User)> due;
            await using (var c = await wdb.OpenAsync())
                due = (await c.QueryAsync<(Guid, Guid)>("select id, created_by from recurring_invoice where workspace_id=@ws and status='active' and next_date <= @today::date order by next_date", new { ws, today = S(today) })).ToList();
            foreach (var (id, user) in due)
            {
                if (ct.IsCancellationRequested) break;
                // As the user who made the schedule (audit trail), under row-level security.
                var ctx = new Ctx(wdb, user, ws, "owner", "job:recurring_invoice");
                try { made += (await wdb.Tx((c, tx) => MakeDue(c, tx, ctx, id, today))).Count; }
                catch (Exception e)
                {
                    failed++;
                    // Only our own messages are shown to the user; a technical error goes to the job log by type.
                    var text = e is AppError ? e.Message : "Er ging iets mis bij het maken van het concept.";
                    await using var c = await wdb.OpenAsync();
                    await c.ExecuteAsync("update recurring_invoice set last_error=@text where workspace_id=@ws and id=@id", new { ws, id, text });
                }
            }
        }
        return new(Jobs.RecurringInvoice, made, failed, $"{made} drafts made, {failed} schedules failed");
    }
}
