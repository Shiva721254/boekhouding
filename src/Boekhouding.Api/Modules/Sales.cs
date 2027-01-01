using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record PartyInput(string? Name, string? AddressLine, string? PostalCode, string? City, string? Country, string? KvkNumber, string? VatNumber, string? Email, int? PaymentTermsDays);
public sealed record DraftLineInput(string? Description, string? Quantity, string? UnitPrice, string? VatCode, string? CostCentre = null, string? RevenueAccount = null);
/// <summary>Where the turnover of a line goes: its kostenplaats and its turnover account (null is the default, 8000).</summary>
internal sealed record LineBooking(Guid? CostCentreId, Guid? RevenueAccountId);
public sealed record DraftInput(Guid CustomerId, string? InvoiceDate, string? SupplyDate, string? DueDate, List<DraftLineInput>? Lines);
public sealed record CopyDraftInput(string? InvoiceDate = null, string? SupplyDate = null, string? DueDate = null);
public sealed record CreditLineInput(int LineNo, string? Quantity);
/// <summary>Lines null or empty: credit everything that is still creditable.</summary>
/// <summary>Refund true: the customer has paid more than remains due after this credit; the difference is to be paid back.</summary>
public sealed record CreditInput(string? Date, string? Reason, List<CreditLineInput>? Lines = null, bool Refund = false);

public static class Sales
{
    public static bool IsDate(string? s) => DateOnly.TryParseExact(s ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    static string Req(string? s, string field, int max)
    {
        var t = (s ?? "").Trim();
        if (t.Length == 0 || t.Length > max) throw AppError.Invalid($"Veld {field} is verplicht (max. {max} tekens).");
        return t;
    }
    static string Opt(string? s, int max) => (s ?? "").Trim() is var t && t.Length <= max ? t : throw AppError.Invalid("Veld is te lang.");

    static int Terms(int days) => days is >= 0 and <= 365 ? days : throw AppError.Invalid("Betaaltermijn tussen 0 en 365 dagen.");
    static string Country(string? s) => string.IsNullOrWhiteSpace(s) ? "NL" : s.Trim().ToUpperInvariant() is { Length: 2 } c ? c : throw AppError.Invalid("Landcode heeft 2 letters.");
    static string Email(string? s)
    {
        var e = Opt(s, 200);
        return e == "" || (e.IndexOf('@') is > 0 and var at && at < e.Length - 1 && !e.Any(char.IsWhiteSpace)) ? e : throw AppError.Invalid("Vul een geldig e-mailadres in, of laat het leeg.");
    }

    public static async Task<object> CreateParty(Ctx ctx, string kind, PartyInput p)
    {
        ctx.Require(Permission.Post);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync(
                """
                insert into party (workspace_id, kind, name, address_line, postal_code, city, country, kvk_number, vat_number, email, payment_terms_days)
                values (@ws,@kind,@name,@addr,@pc,@city,@country,@kvk,@vat,@email,@terms) returning *
                """,
                new { ws = ctx.WorkspaceId, kind, name = Req(p.Name, "naam", 200), addr = Opt(p.AddressLine, 200), pc = Opt(p.PostalCode, 20), city = Opt(p.City, 100),
                    country = Country(p.Country), kvk = Opt(p.KvkNumber, 20), vat = Opt(p.VatNumber, 20), email = Email(p.Email), terms = Terms(p.PaymentTermsDays ?? 30) }, tx);
            await ctx.Audit(c, tx, $"{kind}.created", "party", (Guid)row.id, new { name = (string)row.name });
            return (object)Rows.One(row);
        });
    }

    /// <summary>
    /// Changes the given fields; a field left out stays as it is, an empty text clears it. Issued invoices keep the details
    /// in their snapshot; drafts and later credit notes take the new ones when they are issued.
    /// </summary>
    public static async Task<object> UpdateParty(Ctx ctx, string kind, Guid id, PartyInput p)
    {
        ctx.Require(Permission.Post);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var old = await c.QuerySingleOrDefaultAsync("select * from party where workspace_id=@ws and id=@id and kind=@kind for update", new { ws = ctx.WorkspaceId, id, kind }, tx)
                ?? throw AppError.NotFound(kind == "customer" ? "Klant niet gevonden" : "Leverancier niet gevonden");
            if (old.erased_at is not null)
                throw AppError.Conflict("PARTY_ERASED", "De gegevens van deze relatie zijn verwijderd en kunnen niet meer worden gewijzigd.");
            var changes = new Dictionary<string, object>();
            T Field<T>(string name, T current, bool given, Func<T> value) where T : notnull
            {
                if (!given) return current;
                var next = value();
                if (!next.Equals(current)) changes[name] = new { from = current, to = next };
                return next;
            }
            var row = await c.QuerySingleAsync(
                """
                update party set name=@name, address_line=@addr, postal_code=@pc, city=@city, country=@country, kvk_number=@kvk, vat_number=@vat, email=@email, payment_terms_days=@terms
                 where workspace_id=@ws and id=@id returning *
                """,
                new
                {
                    ws = ctx.WorkspaceId, id,
                    name = Field("name", (string)old.name, p.Name is not null, () => Req(p.Name, "naam", 200)),
                    addr = Field("addressLine", (string)old.address_line, p.AddressLine is not null, () => Opt(p.AddressLine, 200)),
                    pc = Field("postalCode", (string)old.postal_code, p.PostalCode is not null, () => Opt(p.PostalCode, 20)),
                    city = Field("city", (string)old.city, p.City is not null, () => Opt(p.City, 100)),
                    country = Field("country", (string)old.country, p.Country is not null, () => Country(p.Country)),
                    kvk = Field("kvkNumber", (string)old.kvk_number, p.KvkNumber is not null, () => Opt(p.KvkNumber, 20)),
                    vat = Field("vatNumber", (string)old.vat_number, p.VatNumber is not null, () => Opt(p.VatNumber, 20)),
                    email = Field("email", (string)old.email, p.Email is not null, () => Email(p.Email)),
                    terms = Field("paymentTermsDays", (int)old.payment_terms_days, p.PaymentTermsDays is not null, () => Terms(p.PaymentTermsDays!.Value)),
                }, tx);
            if (changes.Count > 0) await ctx.Audit(c, tx, $"{kind}.updated", "party", id, changes);
            return (object)Rows.One(row);
        });
    }

    public static async Task<object> ListParties(Ctx ctx, string kind)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync("select * from party where workspace_id=@ws and kind=@kind order by name", new { ws = ctx.WorkspaceId, kind }));
    }

    internal static List<LineInput> ParseLines(List<DraftLineInput>? lines, string document = "factuur")
    {
        if (lines is null || lines.Count is 0 or > 200) throw AppError.Invalid($"Een {document} heeft 1 tot 200 regels.");
        try
        {
            return lines.Select(l => new LineInput(Req(l.Description, "omschrijving", 500), Money.Parse(l.Quantity, 4), Money.Parse(l.UnitPrice, 4), l.VatCode ?? "")).ToList();
        }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
    }

    internal static InvoiceCalc Calc(List<LineInput> lines, RoundingMethod method)
    {
        try { return Vat.Calculate(lines, method); }
        catch (VatBlockedException e) { throw AppError.Conflict("VAT_TREATMENT_BLOCKED", e.Message, new { vatCode = e.VatCode }); }
        catch (Exception e) when (e is ArgumentException or MoneyException) { throw AppError.Invalid(e.Message); }
    }

    // Read by InsertDraft from the line "l" of an existing invoice or quote.
    internal const string BookingColumns = "l.cost_centre_id, cc.is_active as cost_centre_active, l.revenue_account_id, ra.is_active as revenue_account_active";
    internal const string BookingJoins = """
        left join cost_centre cc on cc.workspace_id=l.workspace_id and cc.id=l.cost_centre_id
        left join account ra on ra.workspace_id=l.workspace_id and ra.id=l.revenue_account_id
        """;

    /// <summary>Per draft line the chosen kostenplaats and turnover account, both active, or the workspace defaults.</summary>
    internal static async Task<List<LineBooking>> ResolveBookings(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, List<DraftLineInput> lines)
    {
        var def = await CostCentres.Default(c, tx, ctx.WorkspaceId);
        var result = new List<LineBooking>();
        foreach (var l in lines)
            result.Add(new(await CostCentres.ResolveForNewLine(c, tx, ctx.WorkspaceId, l.CostCentre) ?? def, await Accounts.ResolveTurnover(c, tx, ctx.WorkspaceId, l.RevenueAccount)));
        return result;
    }

    static async Task WriteLines(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid invoiceId, InvoiceCalc k, IReadOnlyList<LineBooking> bookings, IReadOnlyList<int>? creditsLineNos = null)
    {
        await c.ExecuteAsync("delete from sales_invoice_line where workspace_id=@ws and invoice_id=@invoiceId", new { ws = ctx.WorkspaceId, invoiceId }, tx);
        var n = 1;
        foreach (var (l, b) in k.Lines.Zip(bookings))
        {
            var lineNo = n++;
            await c.ExecuteAsync(
                """
                insert into sales_invoice_line (workspace_id, invoice_id, line_no, description, quantity, unit_price, vat_code, net, vat, credits_line_no, cost_centre_id, revenue_account_id)
                values (@ws,@invoiceId,@n,@d,@q,@p,@v,@net,@vat,@cl,@cc,@ra)
                """,
                new { ws = ctx.WorkspaceId, invoiceId, n = lineNo, d = l.Description, q = l.Quantity, p = l.UnitPrice, v = l.VatCode, net = l.Net, vat = l.Vat,
                    cl = creditsLineNos?[lineNo - 1], cc = b.CostCentreId, ra = b.RevenueAccountId }, tx);
        }
    }

    static void CheckDates(DraftInput i)
    {
        if (!IsDate(i.InvoiceDate) || !IsDate(i.SupplyDate) || (i.DueDate != null && !IsDate(i.DueDate))) throw AppError.Invalid("Datums als jjjj-mm-dd.");
    }

    public static async Task<object> CreateDraft(Ctx ctx, DraftInput input)
    {
        ctx.Require(Permission.Post);
        CheckDates(input);
        var lines = ParseLines(input.Lines);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var method = Vat.ParseMethod(await c.QuerySingleAsync<string>("select vat_rounding from workspace where id=@ws", new { ws = ctx.WorkspaceId }, tx));
            var k = Calc(lines, method);
            var terms = await c.QuerySingleOrDefaultAsync<int?>("select payment_terms_days from party where workspace_id=@ws and id=@id and kind='customer' and erased_at is null",
                new { ws = ctx.WorkspaceId, id = input.CustomerId }, tx) ?? throw AppError.NotFound("Klant niet gevonden");
            var series = await c.QuerySingleAsync<Guid>("select id from number_series where workspace_id=@ws and kind='sales' order by prefix limit 1", new { ws = ctx.WorkspaceId }, tx);
            var due = input.DueDate ?? DateOnly.ParseExact(input.InvoiceDate!, "yyyy-MM-dd").AddDays(terms).ToString("yyyy-MM-dd");
            var row = await c.QuerySingleAsync(
                """
                insert into sales_invoice (workspace_id, customer_id, series_id, invoice_date, supply_date, due_date, net_total, vat_total, gross_total)
                values (@ws,@cust,@series,@inv::date,@sup::date,@due::date,@net,@vat,@gross) returning id, version
                """,
                new { ws = ctx.WorkspaceId, cust = input.CustomerId, series, inv = input.InvoiceDate, sup = input.SupplyDate, due, net = k.Net, vat = k.Vat, gross = k.Gross }, tx);
            Guid id = row.id;
            await WriteLines(c, tx, ctx, id, k, await ResolveBookings(c, tx, ctx, input.Lines!));
            await ctx.Audit(c, tx, "invoice.draft_created", "sales_invoice", id, new { gross = Money.Str(k.Gross) });
            return (object)new { id, version = (int)row.version, totals = new { net = k.Net, vat = k.Vat, gross = k.Gross } };
        });
    }

    static async Task LockDraft(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id, int expectedVersion)
    {
        var cur = await c.QuerySingleOrDefaultAsync("select status, version from sales_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
            ?? throw AppError.NotFound("Factuur niet gevonden");
        if ((string)cur.status != "draft") throw AppError.Conflict("IMMUTABLE", "Een uitgereikte factuur kan niet worden gewijzigd. Maak een creditnota.");
        if ((int)cur.version != expectedVersion) throw AppError.Conflict("STALE_VERSION", "De factuur is intussen gewijzigd. Vernieuw de pagina.", new { currentVersion = (int)cur.version });
    }

    /// <summary>A draft has no number and no postings, so it may be deleted for good. The audit log keeps that it existed.</summary>
    public static async Task<object> DeleteDraft(Ctx ctx, Guid id, int expectedVersion)
    {
        ctx.Require(Permission.Post);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await LockDraft(c, tx, ctx, id, expectedVersion);
            var gross = await c.QuerySingleAsync<decimal>("delete from sales_invoice where workspace_id=@ws and id=@id returning gross_total", new { ws = ctx.WorkspaceId, id }, tx);
            await ctx.Audit(c, tx, "invoice.draft_deleted", "sales_invoice", id, new { gross = Money.Str(gross) });
            return (object)new { id, deleted = true };
        });
    }

    public static async Task<object> UpdateDraft(Ctx ctx, Guid id, int expectedVersion, DraftInput input)
    {
        ctx.Require(Permission.Post);
        CheckDates(input);
        var lines = ParseLines(input.Lines);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await LockDraft(c, tx, ctx, id, expectedVersion);
            var method = Vat.ParseMethod(await c.QuerySingleAsync<string>("select vat_rounding from workspace where id=@ws", new { ws = ctx.WorkspaceId }, tx));
            var k = Calc(lines, method);
            await c.ExecuteAsync(
                """
                update sales_invoice set customer_id=@cust, invoice_date=@inv::date, supply_date=@sup::date, due_date=coalesce(@due::date, due_date),
                  net_total=@net, vat_total=@vat, gross_total=@gross, version=version+1 where workspace_id=@ws and id=@id
                """,
                new { ws = ctx.WorkspaceId, id, cust = input.CustomerId, inv = input.InvoiceDate, sup = input.SupplyDate, due = input.DueDate, net = k.Net, vat = k.Vat, gross = k.Gross }, tx);
            await WriteLines(c, tx, ctx, id, k, await ResolveBookings(c, tx, ctx, input.Lines!));
            await ctx.Audit(c, tx, "invoice.draft_updated", "sales_invoice", id, new { version = expectedVersion + 1 });
            return (object)new { id, version = expectedVersion + 1 };
        });
    }

    internal static string DueDate(string invoiceDate, int termsDays) => DateOnly.ParseExact(invoiceDate, "yyyy-MM-dd").AddDays(termsDays).ToString("yyyy-MM-dd");

    /// <summary>
    /// A new draft from lines that already exist, of an invoice or a quote (description, quantity, unit_price, vat_code,
    /// and <see cref="BookingColumns"/>). A cost centre or turnover account that is no longer active becomes the default one.
    /// </summary>
    internal static async Task<(Guid Id, int Version, InvoiceCalc Calc)> InsertDraft(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid customerId, Guid seriesId,
        (string Invoice, string Supply, string Due) dates, List<dynamic> source)
    {
        var lines = source.Select(l => new LineInput((string)l.description, (decimal)l.quantity, (decimal)l.unit_price, (string)l.vat_code)).ToList();
        var defCc = await CostCentres.Default(c, tx, ctx.WorkspaceId);
        var bookings = source.Select(l => new LineBooking(l.cost_centre_id is Guid cc && l.cost_centre_active is true ? cc : defCc, l.revenue_account_id is Guid ra && l.revenue_account_active is true ? ra : null)).ToList();
        var k = Calc(lines, Vat.ParseMethod(await c.QuerySingleAsync<string>("select vat_rounding from workspace where id=@ws", new { ws = ctx.WorkspaceId }, tx)));
        var row = await c.QuerySingleAsync(
            """
            insert into sales_invoice (workspace_id, customer_id, series_id, invoice_date, supply_date, due_date, net_total, vat_total, gross_total)
            values (@ws,@customerId,@seriesId,@inv::date,@sup::date,@due::date,@net,@vat,@gross) returning id, version
            """,
            new { ws = ctx.WorkspaceId, customerId, seriesId, inv = dates.Invoice, sup = dates.Supply, due = dates.Due, net = k.Net, vat = k.Vat, gross = k.Gross }, tx);
        await WriteLines(c, tx, ctx, (Guid)row.id, k, bookings);
        return ((Guid)row.id, (int)row.version, k);
    }

    /// <summary>
    /// Copies an earlier invoice (draft or issued) into a brand-new draft with fresh dates and no invoice number.
    /// Frozen/issued metadata is never copied; inactive cost centres fall back to the workspace default.
    /// </summary>
    public static async Task<Recorded> CopyDraft(Ctx ctx, Guid id, CopyDraftInput? input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var invoiceDate = string.IsNullOrWhiteSpace(input?.InvoiceDate) ? Today() : input!.InvoiceDate!.Trim();
        var supplyDate = string.IsNullOrWhiteSpace(input?.SupplyDate) ? invoiceDate : input!.SupplyDate!.Trim();
        var dueDate = string.IsNullOrWhiteSpace(input?.DueDate) ? null : input!.DueDate!.Trim();
        if (!IsDate(invoiceDate) || !IsDate(supplyDate) || (dueDate != null && !IsDate(dueDate)))
            throw AppError.Invalid("Datums als jjjj-mm-dd.");

        return await Idempotency.Run(ctx, idemKey, "sales_invoice.copy", new { id, invoiceDate, supplyDate, dueDate }, async (c, tx) =>
        {
            var src = await c.QuerySingleOrDefaultAsync(
                "select id, kind, status, number, customer_id, series_id, erased_at from sales_invoice where workspace_id=@ws and id=@id",
                new { ws = ctx.WorkspaceId, id }, tx) ?? throw AppError.NotFound("Factuur niet gevonden");
            if ((string)src.kind == "credit_note")
                throw AppError.Conflict("NOT_COPYABLE", "Een creditnota kan niet worden gekopieerd. Kopieer een gewone factuur of maak een nieuw concept.");
            if ((string)src.kind != "invoice")
                throw AppError.Conflict("NOT_COPYABLE", "Een openstaande post uit uw vorige administratie kan niet worden gekopieerd.");
            if (src.erased_at is not null)
                throw AppError.Conflict("INVOICE_ERASED", "De inhoud van deze factuur is na de bewaartermijn verwijderd en kan niet meer worden gekopieerd.");

            var cust = await c.QuerySingleOrDefaultAsync(
                "select payment_terms_days, erased_at from party where workspace_id=@ws and id=@cid and kind='customer'",
                new { ws = ctx.WorkspaceId, cid = (Guid)src.customer_id }, tx) ?? throw AppError.NotFound("Klant niet gevonden");
            if (cust.erased_at is not null)
                throw AppError.Conflict("PARTY_ERASED", "De gegevens van deze klant zijn na de bewaartermijn verwijderd en kunnen niet meer voor een nieuwe factuur worden gebruikt.");

            var srcLines = (await c.QueryAsync(
                $"""
                select l.description, l.quantity, l.unit_price, l.vat_code, {BookingColumns}
                  from sales_invoice_line l {BookingJoins}
                 where l.workspace_id=@ws and l.invoice_id=@id
                 order by l.line_no
                """, new { ws = ctx.WorkspaceId, id }, tx)).ToList();
            if (srcLines.Count == 0)
                throw AppError.Invalid("De bronfactuur heeft geen regels.");

            var due = dueDate ?? DueDate(invoiceDate, (int)cust.payment_terms_days);
            var (newId, version, k) = await InsertDraft(c, tx, ctx, (Guid)src.customer_id, (Guid)src.series_id, (invoiceDate, supplyDate, due), srcLines);
            await ctx.Audit(c, tx, "invoice.draft_copied", "sales_invoice", newId, new { sourceInvoiceId = id, sourceNumber = (string?)src.number, gross = Money.Str(k.Gross) });
            return (201, (object)new { id = newId, version, copiedFromId = id, totals = new { net = k.Net, vat = k.Vat, gross = k.Gross } });
        });
    }

    /// <summary>Mandatory particulars (Belastingdienst factuureisen; KVK number on business correspondence).</summary>
    internal static List<string> ParticularsProblems(dynamic ws, dynamic cust)
    {
        var p = new List<string>();
        if (string.IsNullOrEmpty((string)ws.legal_name)) p.Add("Je bedrijfsnaam ontbreekt.");
        if (string.IsNullOrEmpty((string)ws.address_line) || string.IsNullOrEmpty((string)ws.postal_code) || string.IsNullOrEmpty((string)ws.city)) p.Add("Je volledige adres ontbreekt.");
        if (string.IsNullOrEmpty((string)ws.vat_number)) p.Add("Je btw-identificatienummer ontbreekt.");
        if (string.IsNullOrEmpty((string)ws.kvk_number)) p.Add("Je KVK-nummer ontbreekt.");
        if (string.IsNullOrEmpty((string)cust.name)) p.Add("De naam van de klant ontbreekt.");
        if (string.IsNullOrEmpty((string)cust.address_line) || string.IsNullOrEmpty((string)cust.city)) p.Add("Het adres van de klant ontbreekt.");
        return p;
    }

    /// <summary>Without VAT on the invoice, the customer must be a business in the right country with a VAT number.</summary>
    static IEnumerable<string> ReverseChargeProblems(List<VatTreatment> used, string country, string vatNumber)
    {
        if (used.All(t => t.Region == PartyRegion.Any)) yield break;
        foreach (var t in used.Where(t => !CrossBorder.Fits(t.Region, country)))
            yield return $"\"{t.Label}\" past niet bij het land van de klant ({country}). Pas de landcode aan bij Relaties, of kies een andere btw-behandeling.";
        if (!VatNumber.Fits(vatNumber, country)) yield return "Het btw-id van de klant ontbreekt of past niet bij het land van de klant. Vul het in bij Relaties.";
        if (used.Count > 1 && used.Any(t => t.CountsOnDelivery)) yield return "Zet een dienst aan een ondernemer in een ander EU-land op een eigen factuur, zonder regels met een andere btw-behandeling.";
    }

    /// <summary>
    /// A service to an EU business counts in the period of delivery, also on the ICP list; a credit note counts on its own
    /// date. If the return over the delivery date is already filed, the invoice counts on its own date as a correction.
    /// </summary>
    static async Task<(string Date, string? Corrects)> TaxDate(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, VatTreatment t, string invoiceDate, string supplyDate, bool isCredit)
    {
        if (!t.CountsOnDelivery || isCredit || supplyDate == invoiceDate) return (invoiceDate, null);
        if (!await VatCorrections.IsFiled(c, tx, ctx.WorkspaceId, supplyDate)) return (supplyDate, null);
        return (invoiceDate, string.CompareOrdinal(supplyDate, invoiceDate) < 0 ? supplyDate : null);
    }

    /// <summary>Put an amount on its natural side; a negative amount (credit note) moves to the other side.</summary>
    static PostingLine Side(Guid account, decimal amount, bool naturalDebit, Guid? party, string desc) =>
        (naturalDebit == amount >= 0) ? new PostingLine(account, Math.Abs(amount), 0, party, desc) : new PostingLine(account, 0, Math.Abs(amount), party, desc);

    // The parts of a snapshot that invoices and quotes share.
    internal static object SnapshotSupplier(dynamic ws) =>
        new { name = (string)ws.legal_name, address = (string)ws.address_line, postalCode = (string)ws.postal_code, city = (string)ws.city, kvk = (string)ws.kvk_number, vat = (string)ws.vat_number, iban = (string)ws.iban };
    internal static object SnapshotCustomer(dynamic cust) =>
        new { name = (string)cust.name, address = (string)cust.address_line, postalCode = (string)cust.postal_code, city = (string)cust.city, country = (string)cust.country, kvk = (string)cust.kvk_number, vat = (string)cust.vat_number };
    internal static object SnapshotLines(InvoiceCalc k) =>
        k.Lines.Select(l => new { description = l.Description, quantity = l.Quantity.ToString("0.0000", CultureInfo.InvariantCulture), unitPrice = l.UnitPrice.ToString("0.0000", CultureInfo.InvariantCulture), vatCode = l.VatCode, net = Money.Str(l.Net) });
    internal static object SnapshotGroups(InvoiceCalc k) =>
        k.Groups.Select(g => new { vatCode = g.VatCode, label = Vat.Treatments[g.VatCode].Label, ratePercent = g.RateBp / 100m, @base = Money.Str(g.Base), vat = Money.Str(g.Vat) });

    /// <summary>
    /// Issue: number, snapshot, journal entry and tax facts in one transaction. A failure rolls back the
    /// number. Issuing an already issued invoice returns it unchanged.
    /// </summary>
    static async Task<object> IssueInTx(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid id)
    {
        var inv = await c.QuerySingleOrDefaultAsync("select * from sales_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
            ?? throw AppError.NotFound("Factuur niet gevonden");
        if ((string)inv.status == "issued") return new { id, number = (string)inv.number, journalEntryId = (Guid)inv.journal_entry_id, alreadyIssued = true, warnings = new List<object>() };

        var ws = await c.QuerySingleAsync("select * from workspace where id=@ws for share", new { ws = ctx.WorkspaceId }, tx);
        var cust = await c.QuerySingleAsync("select * from party where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = (Guid)inv.customer_id }, tx);
        List<string> problems = ParticularsProblems(ws, cust);

        var lineRows = await c.QueryAsync("select * from sales_invoice_line where workspace_id=@ws and invoice_id=@id order by line_no", new { ws = ctx.WorkspaceId, id }, tx);
        var lines = lineRows.Select(l => new LineInput((string)l.description, (decimal)l.quantity, (decimal)l.unit_price, (string)l.vat_code)).ToList();
        var k = Calc(lines, Vat.ParseMethod((string?)inv.rounding_method ?? (string)ws.vat_rounding));
        if ((string)inv.kind == "credit_note" && inv.credits_invoice_id is Guid creditsId)
            k = await ClosingCreditAdjustment(c, tx, ctx, creditsId, lineRows.ToList(), k);

        var isCredit = (string)inv.kind == "credit_note";
        if (!isCredit) problems.AddRange(ReverseChargeProblems(k.Groups.Select(g => Vat.Treatments[g.VatCode]).ToList(), (string)cust.country, (string)cust.vat_number));
        if (problems.Count > 0) throw AppError.Invalid("De factuur mist verplichte gegevens.", new { problems });

        // The series row lock serialises issuance: numbers are unique and gapless per series.
        Guid seriesId = inv.series_id;
        var s = await c.QuerySingleAsync("select prefix, next_number from number_series where workspace_id=@ws and id=@seriesId for update", new { ws = ctx.WorkspaceId, seriesId }, tx);
        var number = $"{(string)s.prefix}{((long)s.next_number).ToString(CultureInfo.InvariantCulture).PadLeft(4, '0')}";
        await c.ExecuteAsync("update number_series set next_number = next_number + 1 where workspace_id=@ws and id=@seriesId", new { ws = ctx.WorkspaceId, seriesId }, tx);

        // After the series lock, so two invoices issued at once cannot both fit under the turnover limit.
        if (!isCredit) await SmallBusiness.RequireSaleFits(c, tx, ctx.WorkspaceId, k, (string)Rows.Date(inv.supply_date));

        var receivables = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "receivables");
        var revenue = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "revenue_services");
        string invoiceDate = Rows.Date(inv.invoice_date);
        var onReceipt = await CashBasis.WaitsForPayment(c, tx, ctx.WorkspaceId, k, invoiceDate, (Guid?)inv.credits_invoice_id);
        var vatOut = await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, onReceipt ? "vat_deferred" : "vat_output");
        var label = isCredit ? "Creditnota" : "Factuur";
        Guid custId = cust.id;
        var postLines = new List<PostingLine> { Side(receivables, k.Gross, true, custId, $"{label} {number}") };
        // Revenue per VAT group, split by turnover account and kostenplaats. A group's base is the sum of its line nets, so the split adds up exactly.
        var bookings = lineRows.Select(l => (Account: (Guid?)l.revenue_account_id ?? revenue, CostCentre: (Guid?)l.cost_centre_id)).ToList();
        foreach (var g in k.Groups)
            foreach (var part in k.Lines.Zip(bookings).Where(x => x.First.VatCode == g.VatCode).GroupBy(x => x.Second).OrderBy(x => x.Key.ToString(), StringComparer.Ordinal))
            {
                var amount = part.Sum(x => x.First.Net);
                if (amount != 0) postLines.Add(Side(part.Key.Account, amount, false, custId, $"Omzet {Vat.Treatments[g.VatCode].Label}") with { CostCentreId = part.Key.CostCentre });
            }
        postLines.AddRange(k.Groups.Where(g => g.Vat != 0).Select(g => Side(vatOut, g.Vat, false, null, $"Btw {Vat.Treatments[g.VatCode].Label}")));
        var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(invoiceDate, $"{label} {number} – {(string)cust.name}", "sales_invoice", id, $"sales_invoice.issue:{id}", postLines));

        // The KOR has no box on the return. On the cash basis, VAT that the customer pays has none until the payment.
        foreach (var g in k.Groups.Where(g => g.VatCode != SmallBusinessScheme.Code && !(onReceipt && g.RateBp > 0)))
        {
            (string taxDate, string? corrects) = await TaxDate(c, tx, ctx, Vat.Treatments[g.VatCode], (string)invoiceDate, (string)Rows.Date(inv.supply_date), (bool)isCredit);
            await c.ExecuteAsync(
                """
                insert into tax_fact (workspace_id, source_type, source_id, journal_entry_id, tax_date, vat_code, rubric, base, vat, rule_version, corrects_date)
                values (@ws,'sales_invoice',@id,@entry,@date::date,@code,@rubric,@base,@vat,@rule,@corrects::date)
                """,
                new { ws = ctx.WorkspaceId, id, entry = posted.EntryId, date = taxDate, corrects, code = g.VatCode, rubric = Vat.Treatments[g.VatCode].SalesRubric, @base = g.Base, vat = g.Vat, rule = Vat.RuleVersion }, tx);
        }

        string? originalNumber = inv.credits_invoice_id is Guid orig
            ? await c.QuerySingleOrDefaultAsync<string>("select number from sales_invoice where workspace_id=@ws and id=@orig", new { ws = ctx.WorkspaceId, orig }, tx)
            : null;
        var snapshot = new
        {
            kind = (string)inv.kind, number, invoiceDate, supplyDate = Rows.Date(inv.supply_date), dueDate = Rows.Date(inv.due_date), creditsInvoiceNumber = originalNumber,
            supplier = SnapshotSupplier(ws), customer = SnapshotCustomer(cust), lines = SnapshotLines(k), groups = SnapshotGroups(k),
            totals = new { net = Money.Str(k.Net), vat = Money.Str(k.Vat), gross = Money.Str(k.Gross) },
            roundingMethod = Vat.MethodName(k.Method), ruleVersion = Vat.RuleVersion,
            logoDocumentId = (Guid?)ws.logo_document_id,
        };
        await c.ExecuteAsync(
            """
            update sales_invoice set status='issued', number=@number, snapshot=@snap::jsonb, journal_entry_id=@entry, rounding_method=@method, vat_on_receipt=@onReceipt,
              net_total=@net, vat_total=@vat, gross_total=@gross, issued_at=now(), issued_by=@actor where workspace_id=@ws and id=@id
            """,
            new { ws = ctx.WorkspaceId, id, number, snap = JsonSerializer.Serialize(snapshot, Api.JsonOptions), entry = posted.EntryId, method = Vat.MethodName(k.Method),
                net = k.Net, vat = k.Vat, gross = k.Gross, actor = ctx.UserId, onReceipt }, tx);
        if (onReceipt && inv.credits_invoice_id is Guid credited) await CashBasis.Settle(c, tx, ctx, credited, new(posted.EntryId, invoiceDate));
        var warnings = new List<object>();
        int? daysLate = null;
        if ((string)inv.kind == "invoice")
        {
            var dl = InvoiceDeadline.Evaluate(DateOnly.ParseExact(Rows.Date(inv.supply_date), "yyyy-MM-dd"), DateOnly.ParseExact(invoiceDate, "yyyy-MM-dd"), InvoiceDeadline.DutchToday(), issued: true);
            if (dl.State == "late")
            {
                daysLate = dl.DaysLate;
                warnings.Add(new { code = "LATE_INVOICE", deadline = dl.Deadline, daysLate = dl.DaysLate,
                    message = $"Let op: deze factuur had uiterlijk {Nl(dl.Deadline)} verstuurd moeten zijn (15e van de maand na levering). Hij is {dl.DaysLate} dag(en) te laat. Verstuur hem nu direct." });
            }
            if (await EuConsumers.ForInvoice(c, tx, ctx.WorkspaceId, (string)cust.country, (string)cust.vat_number, DateOnly.ParseExact(Rows.Date(inv.supply_date), "yyyy-MM-dd")) is { } limit)
                warnings.Add(new { code = limit.Code, message = limit.Message });
        }
        await ctx.Audit(c, tx, isCredit ? "credit_note.issued" : "invoice.issued", "sales_invoice", id, new { number, gross = Money.Str(k.Gross), journalEntryId = posted.EntryId, daysLate });
        return new { id, number, journalEntryId = posted.EntryId, alreadyIssued = false, warnings };
    }

    public static async Task<Recorded> Issue(Ctx ctx, Guid id, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var r = await Idempotency.Run(ctx, idemKey, "sales_invoice.issue", new { id }, async (c, tx) => (200, await IssueInTx(c, tx, ctx, id)));
        try { await EnsurePdf(ctx, id); } catch { /* delivery is separate from the financial state; the PDF is retried on demand */ }
        return r;
    }

    /// <summary>Remaining creditable quantity per line of an issued invoice (original minus issued credit notes).</summary>
    const string RemainingSql = """
        select l.line_no, l.description, l.quantity, l.unit_price, l.vat_code, l.cost_centre_id, l.revenue_account_id,
               l.quantity + coalesce((select sum(cl.quantity) from sales_invoice_line cl
                   join sales_invoice cn on cn.workspace_id=cl.workspace_id and cn.id=cl.invoice_id
                  where cl.workspace_id=l.workspace_id and cn.credits_invoice_id=l.invoice_id and cn.status='issued' and cl.credits_line_no=l.line_no),0) as remaining
          from sales_invoice_line l where l.workspace_id=@ws and l.invoice_id=@id order by l.line_no
        """;

    /// <summary>The amounts per VAT treatment of an issued invoice and its credit notes, as they are on the documents.</summary>
    internal const string IssuedGroupsSql = """
        select x->>'vatCode' as vat_code, (x->>'base')::numeric(19,2) as base, (x->>'vat')::numeric(19,2) as vat, i.id <> @id as credit
          from sales_invoice i cross join lateral jsonb_array_elements(i.snapshot->'groups') x
         where i.workspace_id=@ws and i.status='issued' and (i.id=@id or i.credits_invoice_id=@id)
        """;

    /// <summary>
    /// When a credit note credits everything that is left, its VAT per group is the original VAT minus what earlier
    /// credit notes already took, so the VAT on the invoice nets to exactly zero despite rounding per credit note.
    /// </summary>
    static async Task<InvoiceCalc> ClosingCreditAdjustment(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid originalId, List<dynamic> noteLines, InvoiceCalc k)
    {
        var remaining = (await c.QueryAsync(RemainingSql, new { ws = ctx.WorkspaceId, id = originalId }, tx)).ToDictionary(r => (int)r.line_no, r => (decimal)r.remaining);
        foreach (var l in noteLines) if (l.credits_line_no is int ln && remaining.ContainsKey(ln)) remaining[ln] += (decimal)l.quantity;
        if (remaining.Values.Any(v => v != 0)) return k;
        var taken = (await c.QueryAsync(
            $"select vat_code, sum(vat) as vat from ({IssuedGroupsSql}) g group by vat_code", new { ws = ctx.WorkspaceId, id = originalId }, tx)).ToDictionary(r => (string)r.vat_code, r => (decimal)r.vat);
        var groups = k.Groups.Select(g => g with { Vat = -taken.GetValueOrDefault(g.VatCode) }).ToList();
        var vat = groups.Sum(g => g.Vat);
        return k with { Groups = groups, Vat = vat, Gross = k.Net + vat };
    }

    /// <summary>
    /// Credit note for an issued invoice: whole lines or part of a line's quantity, or (no lines) everything still creditable.
    /// It refers to the original (EU VAT Directive art. 219), reuses its prices, VAT codes and rounding method, and may not exceed
    /// what is still outstanding, because refunds are not supported yet.
    /// </summary>
    public static async Task<Recorded> Credit(Ctx ctx, Guid id, CreditInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (!IsDate(input.Date)) throw AppError.Invalid("Ongeldige datum");
        if ((input.Reason ?? "").Trim().Length < 3) throw AppError.Invalid("Geef een reden voor de creditnota.");
        List<(int LineNo, decimal Quantity)>? requested = null;
        if (input.Lines is { Count: > 0 })
        {
            if (input.Lines.Count > 200) throw AppError.Invalid("Te veel regels.");
            try { requested = input.Lines.Select(l => (l.LineNo, Money.Parse(l.Quantity, 4))).ToList(); }
            catch (MoneyException e) { throw AppError.Invalid(e.Message); }
            if (requested.Any(r => r.Quantity <= 0)) throw AppError.Invalid("Elk aantal moet groter dan 0 zijn.");
            if (requested.Select(r => r.LineNo).Distinct().Count() != requested.Count) throw AppError.Invalid("Elke regel mag één keer voorkomen.");
        }
        var r = await Idempotency.Run(ctx, idemKey, "sales_invoice.credit", new { id, input.Date, input.Reason, input.Refund, lines = requested?.Select(x => new { x.LineNo, quantity = x.Quantity }) }, async (c, tx) =>
        {
            var o = await c.QuerySingleOrDefaultAsync("select * from sales_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
                ?? throw AppError.NotFound("Factuur niet gevonden");
            if ((string)o.status != "issued" || (string)o.kind != "invoice") throw AppError.Conflict("NOT_CREDITABLE", "Alleen een uitgereikte factuur kan worden gecrediteerd.");
            var remaining = (await c.QueryAsync(RemainingSql, new { ws = ctx.WorkspaceId, id }, tx)).ToDictionary(x => (int)x.line_no);
            var pick = requested ?? remaining.Values.Where(x => (decimal)x.remaining > 0).Select(x => ((int)x.line_no, (decimal)x.remaining)).ToList();
            if (pick.Count == 0) throw AppError.Conflict("NOTHING_TO_CREDIT", "Deze factuur is al volledig gecrediteerd.");
            foreach (var (lineNo, qty) in pick)
            {
                if (!remaining.TryGetValue(lineNo, out var line)) throw AppError.Invalid($"Regel {lineNo} bestaat niet op deze factuur.");
                if (qty > (decimal)line.remaining)
                    throw AppError.Conflict("CREDIT_EXCEEDS_REMAINING", $"Regel {lineNo} kan nog maximaal {((decimal)line.remaining).ToString("0.####", CultureInfo.InvariantCulture)} worden gecrediteerd.",
                        new { lineNo, remainingQuantity = ((decimal)line.remaining).ToString("0.0000", CultureInfo.InvariantCulture) });
            }
            var cnId = await c.QuerySingleAsync<Guid>(
                """
                insert into sales_invoice (workspace_id, kind, customer_id, series_id, invoice_date, supply_date, due_date, credits_invoice_id, rounding_method)
                values (@ws,'credit_note',@cust,@series,@date::date,@supply::date,@date::date,@id,@method) returning id
                """,
                new { ws = ctx.WorkspaceId, cust = (Guid)o.customer_id, series = (Guid)o.series_id, date = input.Date, supply = (string)Rows.Date(o.supply_date), id, method = (string)o.rounding_method }, tx);
            var ordered = pick.OrderBy(p => p.Item1).ToList();
            var lines = ordered.Select(p => new LineInput((string)remaining[p.Item1].description, -p.Item2, (decimal)remaining[p.Item1].unit_price, (string)remaining[p.Item1].vat_code)).ToList();
            // Each credit line keeps the kostenplaats and turnover account of the line it credits, so turnover is corrected where it was earned.
            var bookings = ordered.Select(p => new LineBooking((Guid?)remaining[p.Item1].cost_centre_id, (Guid?)remaining[p.Item1].revenue_account_id)).ToList();
            await WriteLines(c, tx, ctx, cnId, Calc(lines, Vat.ParseMethod((string)o.rounding_method)), bookings, ordered.Select(p => p.Item1).ToList());
            var issued = await IssueInTx(c, tx, ctx, cnId);
            // A credit above what is still owed means money must go back to the customer: only when explicitly confirmed.
            var after = await c.QuerySingleAsync<decimal>($"select outstanding from ({OutstandingSql}) o where o.id=@id", new { ws = ctx.WorkspaceId, id }, tx);
            if (after < 0 && !input.Refund)
                throw AppError.Conflict("CREDIT_EXCEEDS_OUTSTANDING",
                    $"De klant heeft al meer betaald dan na deze creditnota nog verschuldigd is. Bevestig dat je {Money.Str(-after)} terugbetaalt, of crediteer minder.",
                    new { toRefund = Money.Str(-after) });
            await ctx.Audit(c, tx, "credit_note.created", "sales_invoice", cnId, new { credits = (string)o.number, reason = input.Reason, lines = ordered.Select(p => new { lineNo = p.Item1, quantity = p.Item2 }) });
            return (200, issued);
        });
        try { await EnsurePdf(ctx, r.Body.GetProperty("id").GetGuid()); } catch { /* retried on demand */ }
        return r;
    }

    // ------------------------------------------------------------ PDF from the immutable snapshot

    public static byte[] RenderPdf(JsonElement s, DateTimeOffset issuedAt, PdfImage? logo = null)
    {
        var credit = G(s, "kind") == "credit_note";
        var pdf = new SimplePdf { Title = $"{(credit ? "Creditnota" : "Factuur")} {G(s, "number")}", Created = issuedAt, Logo = logo };
        pdf.Line(credit ? "CREDITNOTA" : "FACTUUR", 20, true).Space();
        PdfParties(pdf, s);
        pdf.Space().Line($"Factuurnummer: {G(s, "number")}").Line($"Factuurdatum: {D(G(s, "invoiceDate"))}").Line($"Leverdatum: {D(G(s, "supplyDate"))}");
        if (!credit) pdf.Line($"Vervaldatum: {D(G(s, "dueDate"))}");
        if (G(s, "creditsInvoiceNumber") != "") pdf.Line($"Correctie op factuur: {G(s, "creditsInvoiceNumber")}");
        PdfLines(pdf, s);
        pdf.Space().Line($"Totaal te betalen: {Eur(G(s.GetProperty("totals"), "gross"))}", 12, true);
        return pdf.Render();
    }

    // Shared by invoices and quotes.
    internal static string G(JsonElement e, string p) => e.GetProperty(p).ValueKind == JsonValueKind.Null ? "" : e.GetProperty(p).GetString() ?? "";
    internal static string Eur(string v) => Money.Euro(decimal.Parse(v, CultureInfo.InvariantCulture));
    internal static string D(string iso) => string.Join('-', iso.Split('-').Reverse());

    internal static void PdfParties(SimplePdf pdf, JsonElement s)
    {
        var sup = s.GetProperty("supplier"); var cus = s.GetProperty("customer");
        pdf.Line(G(sup, "name"), 10, true).Line(G(sup, "address")).Line($"{G(sup, "postalCode")} {G(sup, "city")}")
           .Line($"KVK-nummer: {G(sup, "kvk")}").Line($"Btw-id: {G(sup, "vat")}").Line($"IBAN: {G(sup, "iban")}").Space();
        pdf.Line("Aan:").Line(G(cus, "name"), 10, true).Line(G(cus, "address")).Line($"{G(cus, "postalCode")} {G(cus, "city")}");
        if (G(cus, "country") is not ("NL" or "")) pdf.Line($"Land: {G(cus, "country")}");
        if (G(cus, "vat") != "") pdf.Line($"Btw-id klant: {G(cus, "vat")}");
    }

    internal static void PdfLines(SimplePdf pdf, JsonElement s)
    {
        pdf.Space();
        foreach (var l in s.GetProperty("lines").EnumerateArray())
        {
            var q = decimal.Parse(G(l, "quantity"), CultureInfo.InvariantCulture).ToString("0.####", CultureInfo.InvariantCulture).Replace('.', ',');
            var price = Money.Euro(decimal.Parse(G(l, "unitPrice"), CultureInfo.InvariantCulture));
            pdf.Line($"{G(l, "description")}  {q} × {price}  ({Vat.Treatments[G(l, "vatCode")].Label})  {Eur(G(l, "net"))}");
        }
        pdf.Space();
        foreach (var g in s.GetProperty("groups").EnumerateArray().Where(g => G(g, "vatCode") != SmallBusinessScheme.Code)) // no VAT at all on the document
            pdf.Line($"Grondslag {G(g, "label")}: {Eur(G(g, "base"))}    Btw: {Eur(G(g, "vat"))}");
        foreach (var note in s.GetProperty("groups").EnumerateArray().Select(g => Vat.Treatments[G(g, "vatCode")].Note).OfType<string>().Distinct())
            pdf.Line(note, 10, true);
    }

    /// <summary>The logo the document was made final with (snapshot), not today's: invoices issued before 018 have none.</summary>
    internal static async Task<PdfImage?> SnapshotLogo(NpgsqlConnection c, Ctx ctx, JsonElement snapshot) =>
        snapshot.TryGetProperty("logoDocumentId", out var lp) && lp.ValueKind == JsonValueKind.String
            ? PdfImage.Parse(await c.QuerySingleAsync<byte[]>("select content from document where workspace_id=@ws and id=@id and kind='logo'", new { ws = ctx.WorkspaceId, id = lp.GetGuid() }))
            : null;

    public static async Task<(Guid DocumentId, string Sha256)> EnsurePdf(Ctx ctx, Guid id)
    {
        await using (var c0 = await ctx.Db.OpenAsync())
        {
            var inv = await c0.QuerySingleOrDefaultAsync("select status, kind, number, pdf_document_id, snapshot, issued_at, erased_at from sales_invoice where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id });
            if (inv is null || (string)inv.status != "issued") throw AppError.NotFound("Uitgereikte factuur niet gevonden");
            if (inv.erased_at is not null) throw new AppError(410, "ERASED", "De bewaartermijn van deze factuur is verstreken; de inhoud en de PDF zijn verwijderd. De bedragen staan nog in de boekhouding.");
            if ((string)inv.kind == "opening_item") throw AppError.Conflict("NO_PDF", "Een openstaande post uit je vorige administratie heeft hier geen PDF; de factuur staat in je oude systeem.");
            if (inv.pdf_document_id is Guid existing)
                return (existing, await c0.QuerySingleAsync<string>("select sha256 from document where workspace_id=@ws and id=@existing", new { ws = ctx.WorkspaceId, existing }));
            using var snap = JsonDocument.Parse((string)inv.snapshot);
            var logo = await SnapshotLogo(c0, ctx, snap.RootElement);
            var bytes = RenderPdf(snap.RootElement, new DateTimeOffset(DateTime.SpecifyKind((DateTime)inv.issued_at, DateTimeKind.Utc)), logo);
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            string number = inv.number;
            return await Ledger.Command(ctx, async (c, tx) =>
            {
                var cur = await c.QuerySingleAsync<Guid?>("select pdf_document_id from sales_invoice where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx);
                if (cur is Guid already) return (already, sha);
                var docId = await c.QuerySingleAsync<Guid>(
                    """
                    insert into document (workspace_id, kind, file_name, mime_type, size_bytes, sha256, content, created_by)
                    values (@ws,'invoice_pdf',@name,'application/pdf',@size,@sha,@bytes,@actor) returning id
                    """, new { ws = ctx.WorkspaceId, name = $"{number}.pdf", size = bytes.Length, sha, bytes, actor = ctx.UserId }, tx);
                await c.ExecuteAsync("update sales_invoice set pdf_document_id=@docId where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id, docId }, tx);
                await ctx.Audit(c, tx, "invoice.pdf_stored", "sales_invoice", id, new { sha256 = sha });
                return (docId, sha);
            });
        }
    }

    public static async Task<(string FileName, byte[] Content, string Sha256)> GetPdf(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.Read);
        var (docId, _) = await EnsurePdf(ctx, id);
        await using var c = await ctx.Db.OpenAsync();
        var d = await c.QuerySingleAsync("select file_name, content, sha256 from document where workspace_id=@ws and id=@docId", new { ws = ctx.WorkspaceId, docId });
        return ((string)d.file_name, (byte[])d.content, (string)d.sha256);
    }

    // ------------------------------------------------------------ queries

    /// <summary>Outstanding per invoice: gross + issued credit notes − active allocations.</summary>
    public const string OutstandingSql = """
        select i.id,
          i.gross_total
          + coalesce((select sum(cn.gross_total) from sales_invoice cn where cn.workspace_id=i.workspace_id and cn.credits_invoice_id=i.id and cn.status='issued'),0)
          - coalesce((select sum(a.amount) from allocation a where a.workspace_id=i.workspace_id and a.invoice_id=i.id and a.reversal_entry_id is null),0)
          + coalesce((select sum(r.amount) from refund r where r.workspace_id=i.workspace_id and r.invoice_id=i.id and r.reversal_entry_id is null),0) as outstanding,
          coalesce((select sum(cn.gross_total) from sales_invoice cn where cn.workspace_id=i.workspace_id and cn.credits_invoice_id=i.id and cn.status='issued'),0) as credited_total,
          exists (select 1 from sales_invoice cn where cn.workspace_id=i.workspace_id and cn.credits_invoice_id=i.id and cn.status='issued')
            and i.gross_total + coalesce((select sum(cn.gross_total) from sales_invoice cn where cn.workspace_id=i.workspace_id and cn.credits_invoice_id=i.id and cn.status='issued'),0) = 0 as credited
        from sales_invoice i where i.workspace_id=@ws
        """;

    public static string DisplayStatus(IDictionary<string, object?> r, string today)
    {
        if ((string)r["status"]! == "draft") return "concept";
        if ((string)r["kind"]! == "credit_note") return "creditnota";
        if ((decimal)r["outstanding"]! < 0) return "te restitueren";
        if ((bool)r["credited"]!) return "gecrediteerd";
        var outstanding = (decimal)r["outstanding"]!;
        if (outstanding == 0) return "betaald";
        if (string.CompareOrdinal((string)r["due_date"]!, today) < 0) return "vervallen";
        // Partly paid means money was received; a partial credit note lowers what is due but is not a payment.
        var due = (decimal)r["gross_total"]! + (r.TryGetValue("credited_total", out var ct) && ct is decimal cd ? cd : 0m);
        if (outstanding < due) return "deels betaald";
        return "openstaand";
    }

    public static string Today() => InvoiceDeadline.DutchToday().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    static string Nl(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd").ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);

    /// <summary>R-INV-3 status for a normal invoice; null for credit notes and opening items.</summary>
    static DeadlineInfo? Deadline(IDictionary<string, object?> r, string? asOf)
    {
        if ((string)r["kind"]! != "invoice") return null;
        var issued = (string)r["status"]! == "issued";
        var day = issued && r["issued_at"] is DateTime at
            ? InvoiceDeadline.DutchDate(new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)))
            : DateOnly.ParseExact(asOf ?? Today(), "yyyy-MM-dd");
        return InvoiceDeadline.Evaluate(DateOnly.ParseExact(Rows.Date(r["supply_date"]), "yyyy-MM-dd"), DateOnly.ParseExact(Rows.Date(r["invoice_date"]), "yyyy-MM-dd"), day, issued);
    }

    /// <summary>An issued invoice shows the name it was sent to, also after the customer record changed.</summary>
    const string CustomerNameSql = "coalesce(i.snapshot->'customer'->>'name', p.name)";

    public static async Task<object> List(Ctx ctx, string? asOf)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var rows = Rows.Many(await c.QueryAsync(
            $"""
            select i.id, i.kind, i.status, i.number, i.version, i.invoice_date, i.supply_date, i.issued_at, i.due_date, i.net_total, i.vat_total, i.gross_total, i.credits_invoice_id,
                   {CustomerNameSql} as customer_name, o.outstanding, o.credited, o.credited_total
              from sales_invoice i join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
              join ({OutstandingSql}) o on o.id=i.id order by i.created_at desc
            """, new { ws = ctx.WorkspaceId }));
        foreach (var r in rows) { r["display_status"] = DisplayStatus(r, asOf ?? Today()); r["deadline"] = Deadline(r, asOf); }
        return rows;
    }

    public static async Task<object> Get(Ctx ctx, Guid id, string? asOf)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var row = await c.QuerySingleOrDefaultAsync(
            $"""
            select i.*, {CustomerNameSql} as customer_name, p.email as customer_email, o.outstanding, o.credited, o.credited_total from sales_invoice i
              join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id
              join ({OutstandingSql}) o on o.id=i.id where i.id=@id
            """, new { ws = ctx.WorkspaceId, id }) ?? throw AppError.NotFound("Factuur niet gevonden");
        var d = Rows.One(row);
        d["display_status"] = DisplayStatus(d, asOf ?? Today());
        d["deadline"] = Deadline(d, asOf);
        d["lines"] = Rows.Many(await c.QueryAsync(
            $"""
            select l.line_no, l.description, l.quantity, l.unit_price, l.vat_code, l.net, l.vat, l.credits_line_no, cc.code as cost_centre, ra.code as revenue_account
              from sales_invoice_line l {BookingJoins}
             where l.workspace_id=@ws and l.invoice_id=@id order by l.line_no
            """, new { ws = ctx.WorkspaceId, id }));
        if ((string)d["kind"]! == "invoice" && (string)d["status"]! == "issued")
        {
            d["creditable_lines"] = Rows.Many(await c.QueryAsync(RemainingSql, new { ws = ctx.WorkspaceId, id }));
            d["credit_notes"] = Rows.Many(await c.QueryAsync(
                "select id, number, invoice_date, gross_total from sales_invoice where workspace_id=@ws and credits_invoice_id=@id and status='issued' order by number", new { ws = ctx.WorkspaceId, id }));
        }
        d["emails"] = Rows.Many(await c.QueryAsync(
            "select id, kind, amount_due, recipient, status, failure, attempts, requested_at, finished_at from invoice_email where workspace_id=@ws and invoice_id=@id order by requested_at", new { ws = ctx.WorkspaceId, id }));
        d["quote"] = await c.QuerySingleOrDefaultAsync("select id, number from quote where workspace_id=@ws and invoice_id=@id", new { ws = ctx.WorkspaceId, id }) is { } quote ? Rows.One(quote) : null;
        d["refunds"] = Rows.Many(await c.QueryAsync(
            """
            select r.id, r.amount, r.created_at, r.reversed_at, r.reversal_reason, r.journal_entry_id, r.reversal_entry_id, b.booking_date, b.description as bank_description
              from refund r join bank_item b on b.workspace_id=r.workspace_id and b.id=r.bank_item_id
             where r.workspace_id=@ws and r.invoice_id=@id order by r.created_at
            """, new { ws = ctx.WorkspaceId, id }));
        d["allocations"] = Rows.Many(await c.QueryAsync(
            """
            select a.id, a.amount, a.created_at, a.reversed_at, a.reversal_reason, a.journal_entry_id, a.reversal_entry_id, b.booking_date, b.description as bank_description
              from allocation a join bank_item b on b.workspace_id=a.workspace_id and b.id=a.bank_item_id
             where a.workspace_id=@ws and a.invoice_id=@id order by a.created_at
            """, new { ws = ctx.WorkspaceId, id }));
        return d;
    }
}
