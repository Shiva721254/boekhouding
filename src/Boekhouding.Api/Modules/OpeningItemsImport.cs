using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record OpeningImportInput(string? Content, string? FileName, bool? CreateMissingParties, string? OpeningDate);

/// <summary>
/// Bulk entry of opening open items from a CSV file (docs/OPENING-ITEMS-CSV-FORMAT.md), in two steps like the bank import:
/// Preview checks every row and changes nothing; Commit checks again inside one transaction and books all rows, or none.
/// "All or nothing" matters here: a half-imported opening would leave 0990 out of balance in a way that is hard to find back.
/// Each row is booked exactly like an item entered by hand (OpeningItems), so it can be paid, allocated and aged the same way.
/// </summary>
public static class OpeningItemsImport
{
    const int DefaultTermsDays = 30;

    sealed record Party(Guid Id, string Name, int Terms);

    /// <summary>One checked row: the party it books against (null = to be created) and the due date to use.</summary>
    sealed record PlannedRow(OpeningCsvRow Row, Party? Party, string DueDate, bool DueDateDerived);

    sealed record Plan(List<PlannedRow> Rows, List<RowError> Errors, List<(OpeningItemKind Kind, string Name)> NewParties, string? OpeningDate, OpeningCsvResult Parsed);

    static string KindLabel(OpeningItemKind k) => k == OpeningItemKind.Customer ? "debiteur" : "crediteur";
    static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    static async Task<Plan> MakePlan(NpgsqlConnection c, NpgsqlTransaction? tx, Ctx ctx, OpeningImportInput input)
    {
        if (string.IsNullOrEmpty(input.Content)) throw AppError.Invalid("Kies een CSV-bestand.");
        if (input.Content.Length > 2_000_000) throw AppError.Invalid("Het bestand is te groot (max. 2 MB).");
        var parsed = OpeningItemsCsv.Parse(input.Content);
        var errors = parsed.Errors.ToList();
        var createMissing = input.CreateMissingParties == true;

        string? openingDate = null;
        if (input.OpeningDate is not null)
        {
            if (!Sales.IsDate(input.OpeningDate)) throw AppError.Invalid("Ongeldige openingsdatum");
            openingDate = input.OpeningDate;
        }
        else if (await c.ExecuteScalarAsync<object>("select min(start_date) from fiscal_period where workspace_id=@ws", new { ws = ctx.WorkspaceId }, tx) is { } first and not DBNull)
            openingDate = Rows.Date(first);
        else errors.Add(new RowError(0, "Er is nog geen boekjaar. Maak eerst een boekjaar aan; de eerste dag daarvan is de beginbalansdatum."));

        if (openingDate is not null && parsed.Rows.Any(r => r.Kind == OpeningItemKind.Customer) && await CashBasis.Applies(c, tx, ctx.WorkspaceId, openingDate))
            errors.Add(new RowError(0, CashBasis.OpeningItemRefused));

        // Every party once, grouped by normalised name: "ACME  b.v." and "Acme B.V." are the same relation.
        var parties = (await c.QueryAsync("select id, kind, name, payment_terms_days from party where workspace_id=@ws", new { ws = ctx.WorkspaceId }, tx))
            .GroupBy(p => ((string)p.kind == "customer" ? OpeningItemKind.Customer : OpeningItemKind.Supplier, OpeningItemsCsv.NormaliseName((string)p.name)))
            .ToDictionary(g => g.Key, g => g.Select(p => new Party((Guid)p.id, (string)p.name, (int)p.payment_terms_days)).ToList());

        // What is already booked, so a second import of the same file is refused row by row instead of booking twice.
        var series = await c.ExecuteScalarAsync<Guid?>("select id from number_series where workspace_id=@ws and kind='opening'", new { ws = ctx.WorkspaceId }, tx);
        var bookedNumbers = series is null ? [] : (await c.QueryAsync<string>("select number from sales_invoice where workspace_id=@ws and series_id=@series", new { ws = ctx.WorkspaceId, series }, tx)).ToHashSet();
        var bookedBills = (await c.QueryAsync("select supplier_id, supplier_reference from purchase_bill where workspace_id=@ws and reversal_entry_id is null", new { ws = ctx.WorkspaceId }, tx))
            .Select(b => ((Guid)b.supplier_id, (string)b.supplier_reference)).ToHashSet();

        var seenNumbers = new Dictionary<string, int>();
        var seenBills = new Dictionary<(string, string), int>();
        var newParties = new List<(OpeningItemKind, string)>();
        var planned = new List<PlannedRow>();
        foreach (var r in parsed.Rows)
        {
            var rowErrors = new List<string>();
            var key = (r.Kind, OpeningItemsCsv.NormaliseName(r.PartyName));
            Party? party = null;
            if (parties.TryGetValue(key, out var matches))
            {
                if (matches.Count > 1) rowErrors.Add($"Er zijn {matches.Count} {(r.Kind == OpeningItemKind.Customer ? "klanten" : "leveranciers")} met de naam \"{r.PartyName}\". Maak de namen eerst uniek.");
                else party = matches[0];
            }
            else if (!createMissing)
                rowErrors.Add($"{(r.Kind == OpeningItemKind.Customer ? "Klant" : "Leverancier")} \"{r.PartyName}\" bestaat niet. Maak de relatie eerst aan, of kies \"Ontbrekende relaties aanmaken\".");
            else if (!newParties.Any(p => p.Item1 == r.Kind && OpeningItemsCsv.NormaliseName(p.Item2) == key.Item2))
                newParties.Add((r.Kind, r.PartyName));

            if (openingDate is not null && string.CompareOrdinal(Iso(r.InvoiceDate), openingDate) >= 0)
                rowErrors.Add($"De factuurdatum moet vóór de beginbalansdatum {openingDate} liggen. Nieuwe facturen boek je gewoon.");

            if (r.Kind == OpeningItemKind.Customer)
            {
                if (seenNumbers.TryGetValue(r.Number, out var other)) rowErrors.Add($"Factuurnummer {r.Number} staat ook op regel {other}.");
                else seenNumbers[r.Number] = r.RowNo;
                if (bookedNumbers.Contains(r.Number)) rowErrors.Add($"Openstaande post {r.Number} is al ingevoerd.");
            }
            else
            {
                if (seenBills.TryGetValue((key.Item2, r.Number), out var other)) rowErrors.Add($"Factuur {r.Number} van deze leverancier staat ook op regel {other}.");
                else seenBills[(key.Item2, r.Number)] = r.RowNo;
                if (party is not null && bookedBills.Contains((party.Id, r.Number))) rowErrors.Add($"Factuur {r.Number} van deze leverancier is al ingevoerd.");
            }

            // An empty Vervaldatum: the invoice date plus the relation's payment terms (30 days for a new relation).
            var derived = r.DueDate is null;
            var due = r.DueDate ?? r.InvoiceDate.AddDays(party?.Terms ?? DefaultTermsDays);
            errors.AddRange(rowErrors.Select(m => new RowError(r.RowNo, m)));
            planned.Add(new PlannedRow(r, party, Iso(due), derived));
        }
        return new Plan(planned, errors.OrderBy(e => e.RowNo).ToList(), newParties, openingDate, parsed);
    }

    static object Summary(Plan p, decimal suspenseNow)
    {
        decimal Sum(OpeningItemKind k) => p.Rows.Where(r => r.Row.Kind == k).Sum(r => r.Row.Amount);
        var customers = Sum(OpeningItemKind.Customer);
        var suppliers = Sum(OpeningItemKind.Supplier);
        return new
        {
            customers = new { count = p.Rows.Count(r => r.Row.Kind == OpeningItemKind.Customer), amount = Money.Str(customers) },
            suppliers = new { count = p.Rows.Count(r => r.Row.Kind == OpeningItemKind.Supplier), amount = Money.Str(suppliers) },
            // A customer item credits 0990 and a supplier item debits it (balance = debit - credit).
            suspenseBefore = Money.Str(suspenseNow),
            suspenseAfter = Money.Str(suspenseNow - customers + suppliers),
        };
    }

    static Task<decimal> Suspense(NpgsqlConnection c, NpgsqlTransaction? tx, Ctx ctx) => c.QuerySingleAsync<decimal>(
        "select coalesce(sum(l.debit-l.credit),0)::numeric(19,2) from journal_line l join account a on a.workspace_id=l.workspace_id and a.id=l.account_id where l.workspace_id=@ws and a.system_role='opening_suspense'",
        new { ws = ctx.WorkspaceId }, tx);

    static object RowView(PlannedRow r) => new
    {
        rowNo = r.Row.RowNo, kind = KindLabel(r.Row.Kind), partyName = r.Party?.Name ?? r.Row.PartyName, partyId = r.Party?.Id, newParty = r.Party is null,
        number = r.Row.Number, invoiceDate = Iso(r.Row.InvoiceDate), dueDate = r.DueDate, dueDateDerived = r.DueDateDerived, amount = Money.Str(r.Row.Amount),
    };

    /// <summary>Step 1: check the file. Nothing is written; the response lists every row, every error and the effect on 0990.</summary>
    public static async Task<object> Preview(Ctx ctx, OpeningImportInput input)
    {
        ctx.Require(Permission.Post);
        await using var c = await ctx.Db.OpenAsync();
        var plan = await MakePlan(c, null, ctx, input);
        return new
        {
            valid = plan.Errors.Count == 0, openingDate = plan.OpeningDate, parserVersion = OpeningItemsCsv.ParserVersion, sha256 = plan.Parsed.Sha256,
            rows = plan.Rows.Select(RowView), errors = plan.Errors.Select(e => new { rowNo = e.RowNo, message = e.Message }),
            newParties = plan.NewParties.Select(p => new { kind = KindLabel(p.Kind), name = p.Name }),
            totals = Summary(plan, await Suspense(c, null, ctx)),
        };
    }

    /// <summary>Step 2: book the whole file in one transaction. Any error refuses the file and nothing is booked.</summary>
    public static async Task<Recorded> Commit(Ctx ctx, OpeningImportInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        return await Idempotency.Run(ctx, idemKey, "opening_item.import", input, async (c, tx) =>
        {
            // Lock first, then check: a concurrent import or hand entry waits here and then sees our rows.
            var series = await OpeningItems.OpeningSeries(c, tx, ctx);
            var plan = await MakePlan(c, tx, ctx, input);
            if (plan.Errors.Count > 0)
                throw new AppError(422, "IMPORT_INVALID", $"Het bestand bevat {plan.Errors.Count} fout(en). Er is niets geboekt.",
                    new { errors = plan.Errors.Select(e => new { rowNo = e.RowNo, message = e.Message }) });
            var suspenseBefore = await Suspense(c, tx, ctx);

            // New relations get only a name and the default payment terms; the user can complete them later.
            var created = new Dictionary<(OpeningItemKind, string), Party>();
            foreach (var (kind, name) in plan.NewParties)
            {
                var dbKind = kind == OpeningItemKind.Customer ? "customer" : "supplier";
                var id = await c.QuerySingleAsync<Guid>("insert into party (workspace_id, kind, name, payment_terms_days) values (@ws,@kind,@name,@terms) returning id",
                    new { ws = ctx.WorkspaceId, kind = dbKind, name, terms = DefaultTermsDays }, tx);
                await ctx.Audit(c, tx, $"{dbKind}.created", "party", id, new { name, source = "opening_item.import" });
                created[(kind, OpeningItemsCsv.NormaliseName(name))] = new Party(id, name, DefaultTermsDays);
            }

            var items = new List<object>();
            foreach (var p in plan.Rows)
            {
                var r = p.Row;
                var party = p.Party ?? created[(r.Kind, OpeningItemsCsv.NormaliseName(r.PartyName))];
                var (id, entryId) = r.Kind == OpeningItemKind.Customer
                    ? await OpeningItems.BookCustomerItem(c, tx, ctx, party.Id, party.Name, series, r.Number, Iso(r.InvoiceDate), p.DueDate, r.Amount, plan.OpeningDate!)
                    : await OpeningItems.BookSupplierItem(c, tx, ctx, party.Id, party.Name, r.Number, Iso(r.InvoiceDate), p.DueDate, r.Amount, plan.OpeningDate!);
                items.Add(new { rowNo = r.RowNo, kind = KindLabel(r.Kind), id, number = r.Number, journalEntryId = entryId });
            }
            var totals = Summary(plan, suspenseBefore);
            await ctx.Audit(c, tx, "opening_item.imported", "opening_item_import", null, new
            {
                fileName = input.FileName is { } fn ? fn[..Math.Min(200, fn.Length)] : null, sha256 = plan.Parsed.Sha256, parserVersion = OpeningItemsCsv.ParserVersion,
                rows = plan.Rows.Count, newParties = plan.NewParties.Count, openingDate = plan.OpeningDate, totals,
            });
            return (201, (object)new { imported = items.Count, createdParties = created.Count, openingDate = plan.OpeningDate, items, totals });
        });
    }
}
