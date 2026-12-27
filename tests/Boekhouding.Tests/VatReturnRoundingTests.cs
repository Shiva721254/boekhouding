using System.Globalization;
using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>Whole euros on the VAT return, checked against tests/fixtures/vat-rounding.expected.json.</summary>
public class VatReturnRoundingTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.VatRounding;
    static List<string[]> Rows(string name) => X[name]!.AsArray().Select(r => r!.AsArray().Select(v => v!.GetValue<string>()).ToArray()).ToList();

    [Fact]
    public async Task Boxes_are_added_up_first_and_rounded_once_in_the_entrepreneurs_favour()
    {
        var c = await Client.NewOwner(f);
        var customer = await c.Customer();
        foreach (var s in Rows("sales")) await c.IssuedInvoice(customer, "2026-03-02", s[0], "1", s[1]);
        var supplier = (await c.Post("/suppliers", new { name = "Leverancier Test" }, false)).S("id");
        foreach (var b in Rows("bills"))
            Assert.Equal(201, (await c.Post("/purchase-bills", new { supplierId = supplier, supplierReference = b[1], billDate = "2026-03-10", dueDate = "2026-03-10", description = "Test", expenseAccountCode = "4500", vatCode = b[1], net = b[0] })).Code);

        var vat = await c.Get("/reports/vat?from=2026-01-01&to=2026-03-31");
        var boxes = vat.Path("boxes")!.AsArray().Select(b => new[] { "rubric", "base", "vat", "baseWholeEuros", "vatWholeEuros" }.Select(k => b![k]?.GetValue<string>() ?? "").ToArray()).ToList();
        Assert.Equal(Rows("boxes"), boxes);
        foreach (var k in new[] { "netPayable", "payableWholeEuros", "roundingAdvantage" }) Assert.Equal((k, Fixture.S(k, X)), (k, vat.S(k)));
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
    }

    [Theory]
    [InlineData("1a", "due")]
    [InlineData("5b", "deductible")]
    public void Negative_boxes_are_rounded_in_favour_too(string rubric, string name)
    {
        var x = X["negative"]![name]!.AsArray().Select(v => decimal.Parse(v!.GetValue<string>(), CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(x[1], VatReturn.Calculate([(rubric, 0m, x[0])]).Boxes.Single().VatWholeEuros);
    }
}
