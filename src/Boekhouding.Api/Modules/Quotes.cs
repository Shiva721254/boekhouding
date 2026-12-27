using System.Globalization;
using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record QuoteInput(Guid CustomerId, string? QuoteDate, string? ValidUntil, List<DraftLineInput>? Lines);

/// <summary>
/// Quotes (offertes, migration 024). A quote books nothing: no journal entry, no VAT fact, no invoice number. A draft can
/// be changed; a final quote has its own number and a snapshot, so what the customer received stays the same.
/// </summary>
public static class Quotes
{
    public const int DefaultValidDays = 30;

    static DateOnly Date(string? s) => Sales.IsDate(s) ? DateOnly.ParseExact(s!, "yyyy-MM-dd", CultureInfo.InvariantCulture) : throw AppError.Invalid("Datums als jjjj-mm-dd.");

    static (DateOnly Date, DateOnly Until) Dates(QuoteInput i)
    {
        var date = Date(i.QuoteDate);
        var until = string.IsNullOrWhiteSpace(i.ValidUntil) ? date.AddDays(DefaultValidDays) : Date(i.ValidUntil);
        return until >= date ? (date, until) : throw AppError.Invalid("De offerte moet geldig zijn tot en met de offertedatum of later.");
    }

    static async Task<InvoiceCalc> Calculate(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, List<LineInput> lines) =>
        Sales.Calc(lines, Vat.ParseMethod(await c.QuerySingleAsync<string>("select vat_rounding from workspace where id=@ws", new { ws = ctx.WorkspaceId }, tx)));

    static async Task RequireCustomer(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id)
    {
        var cust = await c.QuerySingleOrDefaultAsync("select erased_at from party where workspace_id=@ws and id=@id and kind='customer'", new { ws = ctx.WorkspaceId, id }, tx)
            ?? throw AppError.NotFound("Klant niet gevonden");
        if (cust.erased_at is not null) throw AppError.Conflict("PARTY_ERASED", "De gegevens van deze klant zijn na de bewaartermijn verwijderd.");
    }

    static async Task WriteLines(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid quoteId, InvoiceCalc k, List<DraftLineInput> input)
    {
        await c.ExecuteAsync("delete from quote_line where workspace_id=@ws and quote_id=@quoteId", new { ws = ctx.WorkspaceId, quoteId }, tx);
        var costCentres = await Sales.ResolveCostCentres(c, tx, ctx, input);
        await c.ExecuteAsync(
            """
            insert into quote_line (workspace_id, quote_id, line_no, description, quantity, unit_price, vat_code, net, vat, cost_centre_id)
            values (@ws,@quoteId,@no,@Description,@Quantity,@UnitPrice,@VatCode,@Net,@Vat,@cc)
            """,
            k.Lines.Select((l, i) => new { ws = ctx.WorkspaceId, quoteId, no = i + 1, l.Description, l.Quantity, l.UnitPrice, l.VatCode, l.Net, l.Vat, cc = costCentres[i] }), tx);
    }

    public static async Task<object> Create(Ctx ctx, QuoteInput input)
    {
        ctx.Require(Permission.Post);
        var (date, until) = Dates(input);
        var lines = Sales.ParseLines(input.Lines, "offerte");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await RequireCustomer(c, tx, ctx, input.CustomerId);
            var k = await Calculate(c, tx, ctx, lines);
            var id = await c.QuerySingleAsync<Guid>(
                """
                insert into quote (workspace_id, customer_id, quote_date, valid_until, net_total, vat_total, gross_total)
                values (@ws,@cust,@date,@until,@net,@vat,@gross) returning id
                """, new { ws = ctx.WorkspaceId, cust = input.CustomerId, date, until, net = k.Net, vat = k.Vat, gross = k.Gross }, tx);
            await WriteLines(c, tx, ctx, id, k, input.Lines!);
            await ctx.Audit(c, tx, "quote.draft_created", "quote", id, new { gross = Money.Str(k.Gross) });
            return (object)new { id, version = 1, totals = new { net = k.Net, vat = k.Vat, gross = k.Gross } };
        });
    }

    /// <summary>Locks the quote and checks that it is still the draft the user saw.</summary>
    static async Task<dynamic> LockDraft(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id, int expectedVersion)
    {
        var q = await c.QuerySingleOrDefaultAsync("select * from quote where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
            ?? throw AppError.NotFound("Offerte niet gevonden");
        if ((string)q.status != "draft") throw AppError.Conflict("IMMUTABLE", "Een definitieve offerte kan niet meer worden gewijzigd of verwijderd. Maak een nieuwe offerte.");
        if ((int)q.version != expectedVersion) throw AppError.Conflict("STALE_VERSION", "De offerte is intussen gewijzigd. Vernieuw de pagina.", new { currentVersion = (int)q.version });
        return q;
    }

    public static async Task<object> Update(Ctx ctx, Guid id, int expectedVersion, QuoteInput input)
    {
        ctx.Require(Permission.Post);
        var (date, until) = Dates(input);
        var lines = Sales.ParseLines(input.Lines, "offerte");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await LockDraft(c, tx, ctx, id, expectedVersion);
            await RequireCustomer(c, tx, ctx, input.CustomerId);
            var k = await Calculate(c, tx, ctx, lines);
            await c.ExecuteAsync(
                """
                update quote set customer_id=@cust, quote_date=@date, valid_until=@until, net_total=@net, vat_total=@vat, gross_total=@gross, version=version+1
                 where workspace_id=@ws and id=@id
                """, new { ws = ctx.WorkspaceId, id, cust = input.CustomerId, date, until, net = k.Net, vat = k.Vat, gross = k.Gross }, tx);
            await WriteLines(c, tx, ctx, id, k, input.Lines!);
            await ctx.Audit(c, tx, "quote.draft_updated", "quote", id, new { version = expectedVersion + 1 });
            return (object)new { id, version = expectedVersion + 1 };
        });
    }

    public static async Task<object> Delete(Ctx ctx, Guid id, int expectedVersion)
    {
        ctx.Require(Permission.Post);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var q = await LockDraft(c, tx, ctx, id, expectedVersion);
            await c.ExecuteAsync("delete from quote where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id }, tx);
            await ctx.Audit(c, tx, "quote.draft_deleted", "quote", id, new { gross = Money.Str((decimal)q.gross_total) });
            return (object)new { id, deleted = true };
        });
    }

    /// <summary>The next number of the quote year, for example O2026-0001. The series row lock keeps numbers unique.</summary>
    static async Task<string> NextNumber(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, int year)
    {
        var prefix = $"O{year}-";
        var n = await c.QuerySingleAsync<long>(
            """
            insert into number_series (workspace_id, kind, prefix, next_number) values (@ws,'quote',@prefix,2)
            on conflict (workspace_id, kind, prefix) do update set next_number = number_series.next_number + 1 returning next_number - 1
            """, new { ws = ctx.WorkspaceId, prefix }, tx);
        return prefix + n.ToString("0000", CultureInfo.InvariantCulture);
    }

    /// <summary>Makes the draft final: number and snapshot in one transaction. Nothing is booked.</summary>
    public static Task<Recorded> Finalize(Ctx ctx, Guid id, int expectedVersion, string? idemKey)
    {
        ctx.Require(Permission.Post);
        return Idempotency.Run(ctx, idemKey, "quote.finalize", new { id, expectedVersion }, async (c, tx) =>
        {
            var q = await LockDraft(c, tx, ctx, id, expectedVersion);
            var ws = await c.QuerySingleAsync("select * from workspace where id=@ws", new { ws = ctx.WorkspaceId }, tx);
            var cust = await c.QuerySingleAsync("select * from party where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = (Guid)q.customer_id }, tx);
            List<string> problems = Sales.ParticularsProblems(ws, cust);
            if (problems.Count > 0) throw AppError.Invalid("De offerte mist verplichte gegevens.", new { problems });
            var rows = await c.QueryAsync("select description, quantity, unit_price, vat_code from quote_line where workspace_id=@ws and quote_id=@id order by line_no", new { ws = ctx.WorkspaceId, id }, tx);
            var k = await Calculate(c, tx, ctx, rows.Select(l => new LineInput((string)l.description, (decimal)l.quantity, (decimal)l.unit_price, (string)l.vat_code)).ToList());
            string date = Rows.Date(q.quote_date);
            var number = await NextNumber(c, tx, ctx, int.Parse(date[..4], CultureInfo.InvariantCulture));
            var snapshot = JsonSerializer.Serialize(new
            {
                number, quoteDate = date, validUntil = (string)Rows.Date(q.valid_until),
                supplier = (object)Sales.SnapshotSupplier(ws), customer = (object)Sales.SnapshotCustomer(cust), lines = Sales.SnapshotLines(k), groups = Sales.SnapshotGroups(k),
                totals = new { net = Money.Str(k.Net), vat = Money.Str(k.Vat), gross = Money.Str(k.Gross) },
                logoDocumentId = (Guid?)ws.logo_document_id,
            }, Api.JsonOptions);
            await c.ExecuteAsync(
                """
                update quote set status='final', number=@number, snapshot=@snapshot::jsonb, net_total=@net, vat_total=@vat, gross_total=@gross,
                  finalized_at=now(), finalized_by=@actor, version=version+1 where workspace_id=@ws and id=@id
                """, new { ws = ctx.WorkspaceId, id, number, snapshot, net = k.Net, vat = k.Vat, gross = k.Gross, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, "quote.finalized", "quote", id, new { number, gross = Money.Str(k.Gross) });
            return (200, new { id, number });
        });
    }

    /// <summary>Locks a quote the customer has received and checks that it is the version the user saw.</summary>
    static async Task<dynamic> LockSent(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id, int expectedVersion)
    {
        var q = await c.QuerySingleOrDefaultAsync("select * from quote where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
            ?? throw AppError.NotFound("Offerte niet gevonden");
        if ((string)q.status == "draft") throw AppError.Conflict("QUOTE_NOT_FINAL", "Maak de offerte eerst definitief.");
        if (q.invoice_id is not null) throw AppError.Conflict("QUOTE_INVOICED", "Van deze offerte is al een factuur gemaakt.", new { invoiceId = (Guid)q.invoice_id });
        if ((int)q.version != expectedVersion) throw AppError.Conflict("STALE_VERSION", "De offerte is intussen gewijzigd. Vernieuw de pagina.", new { currentVersion = (int)q.version });
        return q;
    }

    /// <summary>Records the customer's answer. It can be corrected as long as there is no invoice. An expired quote may still be accepted.</summary>
    public static async Task<object> Decide(Ctx ctx, Guid id, int expectedVersion, bool accepted)
    {
        ctx.Require(Permission.Post);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var q = await LockSent(c, tx, ctx, id, expectedVersion);
            var status = accepted ? "accepted" : "declined";
            await c.ExecuteAsync("update quote set status=@status, decided_at=now(), decided_by=@actor, version=version+1 where workspace_id=@ws and id=@id",
                new { ws = ctx.WorkspaceId, id, status, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, $"quote.{status}", "quote", id, new { number = (string)q.number });
            return (object)new { id, status, version = expectedVersion + 1 };
        });
    }

    /// <summary>
    /// Makes one draft invoice, dated today, from an accepted quote. Nothing is booked until the user issues that invoice.
    /// If the draft is deleted, the quote can be invoiced again (migration 025).
    /// </summary>
    public static Task<Recorded> ToInvoice(Ctx ctx, Guid id, int expectedVersion, string? idemKey)
    {
        ctx.Require(Permission.Post);
        return Idempotency.Run(ctx, idemKey, "quote.invoice", new { id, expectedVersion }, async (c, tx) =>
        {
            var q = await LockSent(c, tx, ctx, id, expectedVersion);
            if ((string)q.status != "accepted") throw AppError.Conflict("QUOTE_NOT_ACCEPTED", "Leg eerst vast dat de klant de offerte heeft geaccepteerd.");
            Guid customer = q.customer_id;
            await RequireCustomer(c, tx, ctx, customer);
            var terms = await c.QuerySingleAsync<int>("select payment_terms_days from party where workspace_id=@ws and id=@customer", new { ws = ctx.WorkspaceId, customer }, tx);
            var series = await c.QuerySingleAsync<Guid>("select id from number_series where workspace_id=@ws and kind='sales' order by prefix limit 1", new { ws = ctx.WorkspaceId }, tx);
            var lines = (await c.QueryAsync(
                """
                select l.description, l.quantity, l.unit_price, l.vat_code, l.cost_centre_id, cc.is_active as cost_centre_active
                  from quote_line l left join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=l.cost_centre_id
                 where l.workspace_id=@ws and l.quote_id=@id order by l.line_no
                """, new { ws = ctx.WorkspaceId, id }, tx)).ToList();
            var today = Sales.Today();
            var (invoiceId, _, k) = await Sales.InsertDraft(c, tx, ctx, customer, series, (today, today, Sales.DueDate(today, terms)), lines);
            await c.ExecuteAsync("update quote set invoice_id=@invoiceId, version=version+1 where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id, invoiceId }, tx);
            await ctx.Audit(c, tx, "quote.invoiced", "quote", id, new { number = (string)q.number, invoiceId, gross = Money.Str(k.Gross) });
            return (201, new { invoiceId });
        });
    }

    public static byte[] RenderPdf(JsonElement s, DateTimeOffset finalizedAt, PdfImage? logo = null)
    {
        var pdf = new SimplePdf { Title = $"Offerte {Sales.G(s, "number")}", Created = finalizedAt, Logo = logo };
        pdf.Line("OFFERTE", 20, true).Space();
        Sales.PdfParties(pdf, s);
        pdf.Space().Line($"Offertenummer: {Sales.G(s, "number")}").Line($"Offertedatum: {Sales.D(Sales.G(s, "quoteDate"))}").Line($"Geldig tot en met: {Sales.D(Sales.G(s, "validUntil"))}");
        Sales.PdfLines(pdf, s);
        pdf.Space().Line($"Totaal inclusief btw: {Sales.Eur(Sales.G(s.GetProperty("totals"), "gross"))}", 12, true);
        return pdf.Render();
    }

    /// <summary>Always drawn from the snapshot, so the file is the same every time and need not be stored.</summary>
    public static async Task<(string FileName, byte[] Content)> GetPdf(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var q = await c.QuerySingleOrDefaultAsync("select number, snapshot::text as snapshot, finalized_at from quote where workspace_id=@ws and id=@id and status <> 'draft'", new { ws = ctx.WorkspaceId, id })
            ?? throw AppError.NotFound("Definitieve offerte niet gevonden");
        using var snap = JsonDocument.Parse((string)q.snapshot);
        var at = new DateTimeOffset(DateTime.SpecifyKind((DateTime)q.finalized_at, DateTimeKind.Utc));
        return ($"{(string)q.number}.pdf", RenderPdf(snap.RootElement, at, await Sales.SnapshotLogo(c, ctx, snap.RootElement)));
    }

    static string DisplayStatus(IDictionary<string, object?> r) => (string)r["status"]! switch
    {
        "draft" => "concept", "accepted" => "geaccepteerd", "declined" => "afgewezen",
        _ => string.CompareOrdinal(Rows.Date(r["valid_until"]), Sales.Today()) < 0 ? "verlopen" : "definitief",
    };

    /// <summary>A final quote shows the name it was made for, also after the customer record changed.</summary>
    const string SelectSql = """
        select q.id, q.status, q.version, q.customer_id, q.number, q.quote_date, q.valid_until, q.net_total, q.vat_total, q.gross_total, q.finalized_at, q.decided_at, q.invoice_id, i.number as invoice_number, p.email as customer_email,
               coalesce(q.snapshot->'customer'->>'name', p.name) as customer_name
          from quote q join party p on p.workspace_id=q.workspace_id and p.id=q.customer_id
          left join sales_invoice i on i.workspace_id=q.workspace_id and i.id=q.invoice_id where q.workspace_id=@ws
        """;

    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var rows = Rows.Many(await c.QueryAsync($"{SelectSql} order by q.created_at desc", new { ws = ctx.WorkspaceId }));
        foreach (var r in rows) r["display_status"] = DisplayStatus(r);
        return rows;
    }

    public static async Task<object> Get(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var row = await c.QuerySingleOrDefaultAsync($"{SelectSql} and q.id=@id", new { ws = ctx.WorkspaceId, id }) ?? throw AppError.NotFound("Offerte niet gevonden");
        var d = Rows.One(row);
        d["display_status"] = DisplayStatus(d);
        d["lines"] = Rows.Many(await c.QueryAsync(
            """
            select l.line_no, l.description, l.quantity, l.unit_price, l.vat_code, l.net, l.vat, cc.code as cost_centre
              from quote_line l left join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=l.cost_centre_id
             where l.workspace_id=@ws and l.quote_id=@id order by l.line_no
            """, new { ws = ctx.WorkspaceId, id }));
        d["emails"] = Rows.Many(await c.QueryAsync(
            "select id, recipient, status, failure, attempts, requested_at, finished_at from invoice_email where workspace_id=@ws and quote_id=@id order by requested_at", new { ws = ctx.WorkspaceId, id }));
        return d;
    }
}
