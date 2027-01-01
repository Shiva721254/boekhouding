using System.Globalization;
using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>The limit for sales to consumers in other EU countries, checked against tests/fixtures/eu-consumer-limit.expected.json.</summary>
public class EuConsumerLimitTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.EuConsumerLimit;
    static decimal D(JsonNode? n, string key) => decimal.Parse(n![key]!.GetValue<string>(), CultureInfo.InvariantCulture);
    static string Nl(JsonNode? n, string key) => Money.Euro(D(n, key));

    [Fact]
    public void The_level_follows_this_year_and_the_year_before()
    {
        foreach (var x in X["levels"]!.AsArray()) Assert.Equal(x!["level"]!.GetValue<string>(), EuConsumerLimit.For(D(x, "year"), D(x, "previous")).ToString());
    }

    static async Task<string> Party(Client c, string name, string country, string? vatNumber = null) =>
        (await c.Post("/customers", new { name, addressLine = "Teststrasse 1", postalCode = "10115", city = "Teststad", country, vatNumber }, false)).S("id");

    static async Task<(string Id, JsonArray Warnings)> Sell(Client c, string customer, string net, string date = "2026-03-02")
    {
        var d = await c.Post("/sales-invoices", new { customerId = customer, invoiceDate = date, supplyDate = date, lines = new[] { new { description = "Licentie", quantity = "1", unitPrice = net, vatCode = "NL_HIGH_21" } } }, false);
        var r = await c.Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.True(r.Code is 200 or 201, r.Body?.ToJsonString());
        return (d.S("id"), new JsonArray(r.Body!["warnings"]!.AsArray().Where(w => w!["code"]!.GetValue<string>().StartsWith("EU_")).Select(w => w!.DeepClone()).ToArray()));
    }

    [Fact]
    public async Task Consumers_in_other_eu_countries_count_together_and_the_warning_comes_before_the_limit()
    {
        var c = await Client.NewOwner(f);
        var customers = new Dictionary<string, string>
        {
            ["consumerDe"] = await Party(c, "Erika Test", "DE"), ["businessDe"] = await Party(c, "Test GmbH", "DE", "DE123456789"),
            ["consumerNl"] = await Party(c, "Jan Test", "NL"), ["consumerCh"] = await Party(c, "Urs Test", "CH"), ["consumerFr"] = await Party(c, "Marie Test", "FR"),
        };
        var last = "";
        foreach (var x in X["scenario"]!.AsArray())
        {
            var (id, warnings) = await Sell(c, customers[x!["customer"]!.GetValue<string>()], x["net"]!.GetValue<string>());
            var expected = x["warning"]?.GetValue<string>();
            Assert.Equal(expected is null ? [] : [expected], warnings.Select(w => w!["code"]!.GetValue<string>()));
            if (expected is not null) Assert.Contains(Nl(x, "total"), warnings[0]!["message"]!.GetValue<string>());
            if (x["customer"]!.GetValue<string>() == "consumerFr") last = id;
        }
        const string march = "/vat-returns/preview?from=2026-03-01&to=2026-03-31";
        static IEnumerable<string> Codes(Res r) => r.Body!["warnings"]!.AsArray().Select(w => w!["code"]!.GetValue<string>());
        Assert.Contains("EU_CONSUMER_LIMIT", Codes(await c.Get(march)));
        // No such sales in April, so nothing to check in that return.
        Assert.DoesNotContain("EU_CONSUMER_LIMIT", Codes(await c.Get("/vat-returns/preview?from=2026-04-01&to=2026-04-30")));

        // A credit note brings the total down again: 7,000.01 is under the point where the warning starts.
        Assert.Equal(200, (await c.Post($"/sales-invoices/{last}/credit", new { date = "2026-03-20", reason = "Geannuleerd" })).Code);
        Assert.DoesNotContain(Codes(await c.Get(march)), w => w.StartsWith("EU_"));
    }

    [Fact]
    public async Task Above_the_limit_last_year_warns_from_the_first_sale_of_this_year()
    {
        var c = await Client.NewOwner(f, biz: new() { ["fiscalYear"] = 2025 });
        await c.Post("/fiscal-years", new { year = 2026 }, false);
        var customer = await Party(c, "Erika Test", "DE");
        await Sell(c, customer, "10000.01", "2025-05-02");
        var (_, warnings) = await Sell(c, customer, "1.00");
        Assert.Equal("EU_CONSUMER_LIMIT", warnings.Single()!["code"]!.GetValue<string>());
        Assert.Contains("heel 2026", warnings[0]!["message"]!.GetValue<string>());
    }
}
