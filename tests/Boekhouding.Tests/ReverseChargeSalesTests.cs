using System.Text;
using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>Sales where the customer accounts for the VAT, checked against tests/fixtures/reverse-charge-sales.expected.json.</summary>
public class ReverseChargeSalesTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.ReverseChargeSales;
    static string F(string path) => Fixture.S(path, X);
    const string Q1 = "/reports/vat?from=2026-01-01&to=2026-03-31", Q2 = "/reports/vat?from=2026-04-01&to=2026-06-30";

    static async Task<string> Customer(Client c, string country, string vatNumber) =>
        (await c.Post("/customers", new { name = $"Klant {country}", addressLine = "Teststrasse 1", postalCode = "10115", city = "Berlin", country, vatNumber }, false)).S("id");

    static async Task<Res> Invoice(Client c, string customerId, string code, string price, string invoiceDate, string supplyDate, string quantity = "1", string? secondCode = null)
    {
        object Line(string vatCode, string q) => new { description = "Advies", quantity = q, unitPrice = price, vatCode };
        var lines = secondCode is null ? new[] { Line(code, quantity) } : [Line(code, quantity), Line(secondCode, "1")];
        var draft = await c.Post("/sales-invoices", new { customerId, invoiceDate, supplyDate, lines }, false);
        return draft.Code == 201 ? await c.Post($"/sales-invoices/{draft.S("id")}/issue") : draft;
    }

    static string Icp(Res vat) => vat.Path("icp")!.AsArray().Count == 0 ? "" : $"{vat.S("icp.0.vat_number")} {vat.S("icp.0.services")}";

    [Fact]
    public async Task No_vat_box_1e_and_3b_and_the_icp_list_follow_the_delivery()
    {
        var c = await Client.NewOwner(f);
        var german = await Customer(c, "DE", "DE123456789");
        var eu = await Invoice(c, german, "EU_B2B_SERVICES", "1000.00", "2026-04-02", "2026-03-31", "2");
        Assert.True(eu.Code == 200, eu.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("eu", X), await c.EntryLines(eu.S("journalEntryId")));
        Assert.Equal(200, (await Invoice(c, await c.Customer(), "REVERSE_CHARGE_NL", "1000.50", "2026-03-05", "2026-03-05")).Code);

        var q1 = await c.Get(Q1);
        Assert.Equal(X["q1"]!["boxes"]!.AsArray().Select(b => string.Join(' ', b!.AsArray().Select(v => v!.GetValue<string>()))),
            q1.Path("boxes")!.AsArray().Select(b => string.Join(' ', new[] { "rubric", "base", "vat", "baseWholeEuros" }.Select(k => b![k]!.GetValue<string>()))));
        Assert.Equal($"DE123456789 {F("q1|icp")}", Icp(q1));
        Assert.True(q1.Path("reconciled")!.GetValue<bool>());

        // The customer moves; a credit note still follows the number on the invoice it credits.
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/customers/{german}", new { country = "FR", vatNumber = "FR12345678901" })).Code);
        var credit = await c.Post($"/sales-invoices/{eu.S("id")}/credit", new { date = "2026-04-10", reason = "Minder uren", lines = new[] { new { lineNo = 1, quantity = "1" } } });
        Assert.True(credit.Code == 200, credit.Body?.ToJsonString());
        Assert.Equal($"DE123456789 {F("q2|afterCredit")}", Icp(await c.Get(Q2)));

        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/customers/{german}", new { country = "DE", vatNumber = "DE123456789" })).Code);
        Assert.Equal(201, (await c.Post("/vat-returns", new { from = "2026-01-01", to = "2026-03-31", filedOn = "2026-04-20" })).Code);
        Assert.Equal(200, (await Invoice(c, german, "EU_B2B_SERVICES", "300.00", "2026-05-01", "2026-03-20")).Code);
        Assert.Equal($"DE123456789 {F("q2|afterLate")}", Icp(await c.Get(Q2)));
        Assert.Equal($"DE123456789 {F("q1|icp")}", Icp(await c.Get(Q1)));
        Assert.Equal("1", (await c.Get("/vat-corrections")).Path("open.0.count")!.ToJsonString());
    }

    [Fact]
    public async Task Invoice_says_that_the_vat_is_reverse_charged()
    {
        var c = await Client.NewOwner(f);
        var eu = await Invoice(c, await Customer(c, "DE", "DE123456789"), "EU_B2B_SERVICES", "10.00", "2026-04-02", "2026-04-02");
        var pdf = Encoding.Latin1.GetString((await c.Get($"/sales-invoices/{eu.S("id")}/pdf")).Raw);
        foreach (var text in new[] { "Btw verlegd / VAT reverse-charged", "Btw-id klant: DE123456789", "Land: DE" }) Assert.Contains(text, pdf);
    }

    [Theory]
    [InlineData("NL", "NL000000000B01", "EU_B2B_SERVICES", null, "past niet bij het land")]
    [InlineData("DE", "DE123456789", "REVERSE_CHARGE_NL_LOW", null, "past niet bij het land")]
    [InlineData("US", "US123", "EU_B2B_SERVICES", null, "past niet bij het land")]
    [InlineData("DE", "", "EU_B2B_SERVICES", null, "btw-id van de klant")]
    [InlineData("NL", "NL12", "REVERSE_CHARGE_NL", null, "btw-id van de klant")]
    [InlineData("DE", "DE123456789", "EU_B2B_SERVICES", "NL_HIGH_21", "op een eigen factuur")]
    public async Task Refuses_an_unfit_customer_or_mix(string country, string vatNumber, string code, string? second, string message)
    {
        var c = await Client.NewOwner(f);
        var r = await Invoice(c, await Customer(c, country, vatNumber), code, "10.00", "2026-03-02", "2026-03-02", secondCode: second);
        Assert.Equal(422, r.Code);
        Assert.Contains(message, r.Body!["problems"]?.ToString() ?? r.Body.ToString());
    }

    [Theory]
    [InlineData("nl 1234.56.789 b01", "NL", true)] [InlineData("NL123456789", "NL", false)] [InlineData("EL123456789", "GR", true)]
    [InlineData("GR123456789", "GR", false)] [InlineData("ATU12345678", "AT", true)] [InlineData("DE123456789", "FR", false)]
    public void Vat_number_fits_the_country(string number, string country, bool fits) => Assert.Equal(fits, VatNumber.Fits(number, country));
}
