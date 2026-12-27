using System.Text;
using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>The KOR, checked against tests/fixtures/small-business-scheme.expected.json.</summary>
public class SmallBusinessSchemeTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.SmallBusinessScheme;
    static string F(string path) => Fixture.S(path, X);

    static async Task<Res> Invoice(Client c, string customerId, string date, string price, string code = "KOR")
    {
        var draft = await c.Post("/sales-invoices", new { customerId, invoiceDate = date, supplyDate = date, lines = new[] { new { description = "Werk", quantity = "1", unitPrice = price, vatCode = code } } }, false);
        return draft.Code == 201 ? await c.Post($"/sales-invoices/{draft.S("id")}/issue") : draft;
    }

    static Task<Res> Bill(Client c, string supplierId, string reference, string date, string net, string code) =>
        c.Post("/purchase-bills", new { supplierId, supplierReference = reference, billDate = date, dueDate = date, description = "Kosten", expenseAccountCode = "4500", vatCode = code, net });

    static async Task<string> Supplier(Client c, string country) => (await c.Post("/suppliers", new { name = $"Leverancier {country}", country }, false)).S("id");
    static Task<Res> Join(Client c, string startsOn) => c.Post("/kor", new { startsOn }, false);
    static Task<Res> Leave(Client c, string id, string vatFrom) => c.Send(HttpMethod.Put, $"/kor/{id}", new { vatFrom });

    [Fact]
    public async Task No_vat_on_sales_and_no_deduction_on_purchases()
    {
        var c = await Client.NewOwner(f);
        var customer = await c.Customer();
        Assert.Equal(200, (await Invoice(c, customer, "2026-03-10", "15000.00", "NL_HIGH_21")).Code);
        Assert.Equal("KOR_NOT_ACTIVE", (await Invoice(c, customer, "2026-06-30", "10.00")).S("code"));
        Assert.Equal(201, (await Join(c, "2026-07-01")).Code);

        var sale = await Invoice(c, customer, "2026-07-10", "1000.00");
        Assert.True(sale.Code == 200, sale.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("sale", X), await c.EntryLines(sale.S("journalEntryId")));
        Assert.Equal("KOR_APPLIES", (await Invoice(c, customer, "2026-07-10", "10.00", "NL_HIGH_21")).S("code"));

        var dutch = await Supplier(c, "NL");
        Assert.Equal("KOR_APPLIES", (await Bill(c, dutch, "B1", "2026-07-11", "100.00", "NL_HIGH_21")).S("code"));
        Assert.Equal(Fixture.Lines("bill", X), await c.EntryLines((await Bill(c, dutch, "B1", "2026-07-11", "121.00", "KOR")).S("journalEntryId")));
        Assert.Equal(Fixture.Lines("eu", X), await c.EntryLines((await Bill(c, await Supplier(c, "DE"), "B2", "2026-07-12", "100.00", "EU_SERVICES_21")).S("journalEntryId")));

        var q3 = await c.Get("/reports/vat?from=2026-07-01&to=2026-09-30");
        Assert.Equal(X["q3"]!["boxes"]!.AsArray().Select(b => string.Join(' ', b!.AsArray().Select(v => v!.GetValue<string>()))),
            q3.Path("boxes")!.AsArray().Select(b => string.Join(' ', new[] { "rubric", "base", "vat" }.Select(k => b![k]!.GetValue<string>()))));
        Assert.True(q3.Path("reconciled")!.GetValue<bool>());
    }

    [Fact]
    public async Task The_invoice_that_goes_over_the_limit_has_vat_and_leaving_is_for_two_calendar_years()
    {
        var c = await Client.NewOwner(f);
        var customer = await c.Customer();
        await Invoice(c, customer, "2026-03-10", "15000.00", "NL_HIGH_21");
        var kor = (await Join(c, "2026-07-01")).S("id");
        await Invoice(c, customer, "2026-07-10", "1000.00");
        Assert.Equal("KOR_LIMIT", (await Invoice(c, customer, "2026-08-01", "4000.01")).S("code"));
        Assert.Equal(200, (await Invoice(c, customer, "2026-08-01", "4000.00")).Code);
        Assert.Equal("KOR_LIMIT", (await Invoice(c, customer, "2026-08-15", "0.01")).S("code"));

        var left = await Leave(c, kor, "2026-08-15");
        Assert.True(left.Code == 200, left.Body?.ToJsonString());
        Assert.Equal("0", left.Path("otherDocuments")!.ToJsonString());
        var after = await Invoice(c, customer, "2026-08-15", "500.00", "NL_HIGH_21");
        Assert.Equal(F("grossAfter"), (await c.Get($"/sales-invoices/{after.S("id")}")).S("gross_total"));

        Assert.Equal("KOR_TOO_SOON", (await Join(c, "2027-12-31")).S("code"));
        Assert.Equal(201, (await Join(c, F("rejoin"))).Code);
    }

    [Fact]
    public async Task The_invoice_mentions_the_exemption_and_shows_no_vat()
    {
        var c = await Client.NewOwner(f);
        await Join(c, "2026-01-01");
        var sale = await Invoice(c, await c.Customer(), "2026-02-01", "100.00");
        var pdf = Encoding.Latin1.GetString((await c.Get($"/sales-invoices/{sale.S("id")}/pdf")).Raw);
        Assert.Contains("Vrijgesteld van btw: kleineondernemersregeling", pdf);
        Assert.DoesNotContain("Btw: ", pdf);
    }

    [Fact]
    public async Task Turnover_too_high_to_join_and_a_used_period_cannot_be_removed()
    {
        var c = await Client.NewOwner(f);
        var customer = await c.Customer();
        var unused = (await Join(c, "2026-02-01")).S("id");
        Assert.Equal("KOR_ALREADY_ACTIVE", (await Join(c, "2026-03-01")).S("code"));
        Assert.Equal(200, (await c.Send(HttpMethod.Delete, $"/kor/{unused}")).Code);

        var used = (await Join(c, "2026-02-01")).S("id");
        var sale = await Invoice(c, customer, "2026-02-01", "100.00");
        Assert.Equal("KOR_IN_USE", (await c.Send(HttpMethod.Delete, $"/kor/{used}")).S("code"));
        Assert.Equal(200, (await c.Post($"/sales-invoices/{sale.S("id")}/credit", new { date = "2026-02-02", reason = "Vergissing" })).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Delete, $"/kor/{used}")).Code);

        await Invoice(c, customer, "2026-02-03", "20000.01", "NL_HIGH_21");
        Assert.Equal("KOR_LIMIT", (await Join(c, "2026-04-01")).S("code"));
        Assert.Equal("KOR_LIMIT", (await Join(c, "2027-01-01")).S("code"));
    }
}
