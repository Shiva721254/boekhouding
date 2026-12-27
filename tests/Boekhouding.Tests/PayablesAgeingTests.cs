using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>What is owed to suppliers, by age, checked against tests/fixtures/payables-ageing.expected.json.</summary>
public class PayablesAgeingTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.PayablesAgeing;

    static async Task<string> Bill(Client c, string key)
    {
        var b = X["bills"]![key]!;
        var supplierId = (await c.Post("/suppliers", new { name = b["supplier"] }, false)).S("id");
        var r = await c.Post("/purchase-bills", new { supplierId, supplierReference = b["reference"], billDate = b["billDate"], dueDate = b["dueDate"],
            description = "Test", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net = b["net"] });
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return r.S("id");
    }

    static async Task<Client> Scenario(AppFactory f)
    {
        var c = await Client.NewOwner(f, "ageing");
        var office = await Bill(c, "office");
        await Bill(c, "print");
        await c.Import(Client.Csv(Fixture.S("payment|bankRow", X)));
        var item = (await c.Get("/bank-items")).S("0.id");
        var paid = await c.Post("/bill-payments", new { bankItemId = item, date = "2026-03-20", payments = new[] { new { billId = office, amount = Fixture.S("payment|amount", X) } } });
        Assert.True(paid.Code == 201, paid.Body?.ToJsonString());
        var payment = (await c.Get($"/purchase-bills/{office}")).S("payments.0.id");
        var reversed = await c.Post($"/bill-payments/{payment}/reverse", new { reason = "verkeerde factuur", date = Fixture.S("payment|reversedOn", X) });
        Assert.True(reversed.Code == 200, reversed.Body?.ToJsonString());
        return c;
    }

    static string[] Lines(JsonNode? rows, params string[] fields) =>
        [.. rows!.AsArray().Select(r => string.Join(' ', fields.Select(x => r![x]!.GetValue<string>())))];

    [Fact]
    public async Task Ageing_on_any_date_follows_the_postings_and_matches_the_ledger()
    {
        var c = await Scenario(f);
        foreach (var (date, expected) in X["asOf"]!.AsObject())
        {
            var r = await c.Get($"/reports/payables-ageing?asOf={date}");
            Assert.True(r.Code == 200, r.Body?.ToJsonString());
            Assert.Equal(Lines(expected!["rows"]), Lines(r.Path("rows"), "supplier_reference", "outstanding", "bucket"));
            Assert.Equal(Lines(expected["suppliers"]), Lines(r.Path("suppliers"), "supplier_name", "outstanding"));
            Assert.Equal((expected["total"]!.GetValue<string>(), expected["control"]!.GetValue<string>()), (r.S("total"), r.S("controlAccountBalance")));
            Assert.True(r.Path("reconciled")!.GetValue<bool>());
        }
        Assert.Equal(422, (await c.Get("/reports/payables-ageing?asOf=31-03-2026")).Code);
        Assert.Equal(404, (await (await Client.NewOwner(f, "ageingother")).As(c.WorkspaceId).Get("/reports/payables-ageing?asOf=2026-03-31")).Code);
    }

    static string[] Lines(JsonNode? texts) => [.. texts!.AsArray().Select(t => t!.GetValue<string>())];

    [Fact]
    public async Task Accountant_export_lists_the_open_purchase_bills()
    {
        var c = await Scenario(f);
        var exp = await c.Post("/exports", new { from = "2026-01-01", to = "2026-03-31" }, false);
        Assert.Equal(200, exp.Code);
        Assert.Equal(Lines(X["export20260331"]), exp.Path("files")!["openstaande_inkoop.csv"]!.GetValue<string>().Trim().Split("\r\n"));
        Assert.True(exp.Path("manifest.checks.payablesReconciled")!.GetValue<bool>());
    }
}
