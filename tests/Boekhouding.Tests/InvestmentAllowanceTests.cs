using System.Globalization;
using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>KIA indication, checked against tests/fixtures/kia.expected.json.</summary>
public class InvestmentAllowanceTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.Kia;
    static string V(JsonNode? n, string key) => n![key]!.GetValue<string>();
    static decimal D(JsonNode? n, string key) => decimal.Parse(V(n, key), CultureInfo.InvariantCulture);

    [Theory, InlineData(2026), InlineData(2027)]
    public void The_table_of_each_year_gives_the_amounts_of_the_fixture(int year)
    {
        foreach (var a in X[$"amounts{year}"]!.AsArray()) Assert.Equal((V(a, "invested"), D(a, "kia")), (V(a, "invested"), InvestmentAllowance.For(year, D(a, "invested"))));
    }

    static async Task<string> Buy(Client c, string supplier, JsonNode b)
    {
        var r = await c.Post("/purchase-bills", new { supplierId = supplier, supplierReference = V(b, "reference"), billDate = V(b, "date"), dueDate = V(b, "date"), description = V(b, "reference"),
            vatCode = "NL_HIGH_21", net = V(b, "net"), asset = new { years = b["years"]!.GetValue<int>(), inUseFrom = V(b, "inUseFrom") } });
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return r.S("id");
    }

    [Fact]
    public async Task Assets_of_the_year_add_up_and_can_be_left_out()
    {
        var s = X["scenario"]!;
        var c = await Client.NewOwner(f, "kia", new() { ["fiscalYear"] = 2026 });
        var supplier = (await c.Post("/suppliers", new { name = "Computerwinkel Test" }, false)).S("id");
        var ids = new List<string>();
        foreach (var b in s["bills"]!.AsArray()) ids.Add(await Buy(c, supplier, b!));

        var all = await c.Get("/assets/allowance?year=2026");
        Assert.Equal((V(s["all"], "invested"), V(s["all"], "kia")), (all.S("invested"), all.S("kia")));
        Assert.Equal([false, false, true], all.Path("assets")!.AsArray().Select(a => a!["tooSmall"]!.GetValue<bool>()));
        Assert.Equal(("2900.00", "398236.00"), (all.S("above"), all.S("upTo")));
        var less = await c.Get($"/assets/allowance?year=2026&exclude={ids[1]}");
        Assert.Equal((V(s["withoutServer"], "invested"), V(s["withoutServer"], "kia")), (less.S("invested"), less.S("kia")));

        var unknown = await c.Get($"/assets/allowance?year={s["unknownYear"]}");
        Assert.False(unknown.Path("known")!.GetValue<bool>());
        Assert.Null(unknown.Path("kia"));
        Assert.Equal(422, (await c.Get("/assets/allowance?year=2026&exclude=x")).Code);
        Assert.Equal(422, (await c.Get("/assets/allowance")).Code);
    }
}
