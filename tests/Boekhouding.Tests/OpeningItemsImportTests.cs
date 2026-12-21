using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>Importing opening open items from CSV, checked against tests/fixtures/opening-items-import.expected.json.</summary>
public class OpeningItemsImportTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.OpeningItemsImport;
    static string F(string path) => Fixture.S(path, X);
    static string File => string.Join('\n', X["file"]!.AsArray().Select(l => l!.GetValue<string>())) + "\n";
    static List<string[]> L(JsonNode n) => n.AsArray().Select(l => l!.AsArray().Select(x => x!.GetValue<string>()).ToArray()).OrderBy(x => x[0], StringComparer.Ordinal).ToList();
    static int[] Ints(JsonNode n) => n.AsArray().Select(x => x!.GetValue<int>()).ToArray();
    static int[] ErrorRows(JsonNode? errors) => errors!.AsArray().Select(e => e!["rowNo"]!.GetValue<int>()).Distinct().ToArray();

    static async Task<Client> OwnerWithParties(AppFactory f)
    {
        var c = await Client.NewOwner(f);
        await c.Customer();
        Assert.Equal(201, (await c.Post("/suppliers", new { name = "Kantoorartikelen Test" }, false)).Code);
        return c;
    }

    [Fact]
    public async Task A_file_is_previewed_then_booked_as_normal_open_items()
    {
        var c = await OwnerWithParties(f);

        // Without permission to create relations, the unknown supplier is an error on its own line.
        var strict = await c.Post("/opening-items/import/preview", new { content = File }, false);
        Assert.Equal(200, strict.Code);
        Assert.False(strict.Path("valid")!.GetValue<bool>());
        Assert.Equal(Ints(X["withoutCreateMissing"]!["errorRows"]!), ErrorRows(strict.Path("errors")));

        var pv = await c.Post("/opening-items/import/preview", new { content = File, createMissingParties = true }, false);
        Assert.True(pv.Path("valid")!.GetValue<bool>(), pv.Body?.ToJsonString());
        Assert.Equal(F("openingDate"), pv.S("openingDate"));
        Assert.Equal(X["preview"]!["newParties"]!.AsArray().Select(p => $"{p![0]}|{p[1]}"), pv.Path("newParties")!.AsArray().Select(p => $"{p!["kind"]}|{p["name"]}"));
        foreach (var row in pv.Path("rows")!.AsArray())
        {
            var exp = X["preview"]!["dueDates"]![row!["number"]!.GetValue<string>()]!;
            Assert.Equal((exp[0]!.GetValue<string>(), exp[1]!.GetValue<bool>()), (row["dueDate"]!.GetValue<string>(), row["dueDateDerived"]!.GetValue<bool>()));
        }
        Assert.Equal((F("preview|customers|amount"), X["preview"]!["customers"]!["count"]!.GetValue<int>()), (pv.S("totals.customers.amount"), pv.Path("totals.customers.count")!.GetValue<int>()));
        Assert.Equal((F("preview|suppliers|amount"), X["preview"]!["suppliers"]!["count"]!.GetValue<int>()), (pv.S("totals.suppliers.amount"), pv.Path("totals.suppliers.count")!.GetValue<int>()));
        Assert.Equal((F("preview|suspenseBefore"), F("preview|suspenseAfter")), (pv.S("totals.suspenseBefore"), pv.S("totals.suspenseAfter")));
        // The preview wrote nothing.
        Assert.Empty((await c.Get("/opening-items")).Path("suppliers")!.AsArray());
        Assert.Single((await c.Get("/suppliers")).Body!.AsArray());

        var key = $"t-{Guid.NewGuid()}";
        var body = new { content = File, fileName = "openstaand.csv", createMissingParties = true };
        var commit = await c.Post("/opening-items/import", body, key);
        Assert.True(commit.Code == 201, commit.Body?.ToJsonString());
        Assert.Equal((X["commit"]!["imported"]!.GetValue<int>(), X["commit"]!["createdParties"]!.GetValue<int>()),
            (commit.Path("imported")!.GetValue<int>(), commit.Path("createdParties")!.GetValue<int>()));
        foreach (var (number, lines) in X["commit"]!["journal"]!.AsObject())
        {
            var item = commit.Path("items")!.AsArray().First(i => i!["number"]!.GetValue<string>() == number)!;
            Assert.Equal(L(lines!), await c.EntryLines(item["journalEntryId"]!.GetValue<string>()));
        }

        // A double click replays the stored answer instead of booking twice.
        var replay = await c.Post("/opening-items/import", body, key);
        Assert.Equal(("true", commit.Body!.ToJsonString()), (replay.Header("Idempotent-Replayed"), replay.Body!.ToJsonString()));

        var ov = await c.Get("/opening-items");
        Assert.Equal((X["overview"]!["customers"]!.GetValue<int>(), X["overview"]!["suppliers"]!.GetValue<int>(), F("overview|suspenseBalance"), X["overview"]!["complete"]!.GetValue<bool>()),
            (ov.Path("customers")!.AsArray().Count, ov.Path("suppliers")!.AsArray().Count, ov.S("suspenseBalance"), ov.Path("complete")!.GetValue<bool>()));
        Assert.Contains((await c.Get("/suppliers")).Body!.AsArray(), s => s!["name"]!.GetValue<string>() == "Drukkerij Nieuw");
        var derived = ov.Path("customers")!.AsArray().First(i => i!["number"]!.GetValue<string>() == "F-2025-120")!;
        Assert.Equal(X["preview"]!["dueDates"]!["F-2025-120"]![0]!.GetValue<string>(), derived["due_date"]!.GetValue<string>());

        // The same file again (new key): every row is already booked, so the whole file is refused.
        var again = await c.Post("/opening-items/import", body);
        Assert.Equal((X["secondImport"]!["status"]!.GetValue<int>(), F("secondImport|code")), (again.Code, again.S("code")));
        Assert.Equal(Ints(X["secondImport"]!["errorRows"]!), ErrorRows(again.Path("detail.errors")));
        Assert.Equal(F("overview|suspenseBalance"), (await c.Get("/opening-items")).S("suspenseBalance"));

        var audit = (await c.Get("/audit-events")).Body!.AsArray();
        Assert.Single(audit, e => e!["action"]!.GetValue<string>() == "opening_item.imported");
    }

    [Fact]
    public async Task One_bad_row_books_nothing()
    {
        var c = await OwnerWithParties(f);
        var file = string.Join('\n',
            "Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag",
            "debiteur;Klant Testbedrijf B.V.;F-1;15-12-2025;;100,00",
            "crediteur;Onbekend B.V.;X-1;15-12-2025;;50,00",          // unknown supplier
            "debiteur;Klant Testbedrijf B.V.;F-2;02-01-2026;;10,00",   // on/after the opening date
            "debiteur;Klant Testbedrijf B.V.;F-1;16-12-2025;;20,00");  // same number twice in the file
        var r = await c.Post("/opening-items/import", new { content = file });
        Assert.Equal((422, "IMPORT_INVALID"), (r.Code, r.S("code")));
        Assert.Equal([3, 4, 5], ErrorRows(r.Path("detail.errors")));
        var ov = await c.Get("/opening-items");
        Assert.Equal((0, "0.00"), (ov.Path("customers")!.AsArray().Count, ov.S("suspenseBalance")));
    }

    [Fact]
    public async Task Relations_of_another_workspace_are_not_matched()
    {
        var a = await OwnerWithParties(f);
        var b = await Client.NewOwner(f);
        var file = "Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\ndebiteur;Klant Testbedrijf B.V.;F-9;15-12-2025;;100,00\n";
        var pv = await b.Post("/opening-items/import/preview", new { content = file }, false);
        Assert.Equal([2], ErrorRows(pv.Path("errors")));
        Assert.True((await a.Post("/opening-items/import/preview", new { content = file }, false)).Path("valid")!.GetValue<bool>());
    }

    [Theory]
    [InlineData("Datum;Bedrag\n", 1, "kolomkoppen")]
    [InlineData("Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\nvoorraad;A;1;01-12-2025;;1,00\n", 2, "soort")]
    [InlineData("Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\ndebiteur;A;1;2025-12-01;;1,00\n", 2, "datum")]
    [InlineData("Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\ndebiteur;A;1;01-12-2025;;-5,00\n", 2, "groter dan 0")]
    [InlineData("Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\ndebiteur;A;1;01-12-2025;30-11-2025;5,00\n", 2, "vervaldatum")]
    [InlineData("Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\ndebiteur;A;1;01-12-2025;5,00\n", 2, "kolommen")]
    [InlineData("Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\ndebiteur;;1;01-12-2025;;5,00\n", 2, "Relatie")]
    [InlineData("Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\n;;;;;\n", 0, "geen openstaande posten")]
    public void The_parser_names_the_line_and_the_problem(string content, int rowNo, string message)
    {
        var r = OpeningItemsCsv.Parse(content);
        Assert.Empty(r.Rows);
        var e = Assert.Single(r.Errors);
        Assert.Equal(rowNo, e.RowNo);
        Assert.Contains(message, e.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_parser_accepts_excel_output()
    {
        // BOM, CRLF, quoted name with a semicolon, thousands separator, header in other case, trailing empty Excel rows.
        var r = OpeningItemsCsv.Parse("\uFEFFsoort;relatie;factuurnummer;factuurdatum;vervaldatum;openstaand bedrag\r\nDebiteur;\"Jansen; Zonen\";A-1;01-12-2025;31-12-2025;1.234,56\r\n;;;;;\r\n");
        Assert.Empty(r.Errors);
        var row = Assert.Single(r.Rows);
        Assert.Equal((OpeningItemKind.Customer, "Jansen; Zonen", 1234.56m, new DateOnly(2025, 12, 31)), (row.Kind, row.PartyName, row.Amount, row.DueDate!.Value));
    }
}
