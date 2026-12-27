using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Purchases where the buyer calculates the VAT, checked against tests/fixtures/purchases-abroad.expected.json.</summary>
public class PurchasesAbroadTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.PurchasesAbroad;
    static string? V(string bill, string field) => X["bills"]![bill]![field]?.GetValue<string>();

    static async Task<Res> Book(Client c, string country, string code, string net, string billDate, string? supplyDate = null, string? vat = null, string? bookingDate = null)
    {
        var sup = await c.Post("/suppliers", new { name = $"Leverancier {Guid.NewGuid()}", country }, false);
        return await c.Post("/purchase-bills", new { supplierId = sup.S("id"), supplierReference = "A-1", billDate, dueDate = billDate, description = "Test", expenseAccountCode = "4500", vatCode = code, net, vat, supplyDate, bookingDate });
    }

    static Task<Res> Book(Client c, string bill, string? bookingDate = null) =>
        Book(c, V(bill, "country")!, V(bill, "code")!, V(bill, "net")!, V(bill, "billDate")!, V(bill, "supplyDate"), bookingDate: bookingDate);

    [Fact]
    public async Task Vat_is_due_and_deductible_and_the_supplier_gets_the_net_amount()
    {
        var c = await Client.NewOwner(f);
        foreach (var bill in new[] { "euService", "euGoods", "nonEu", "reverseNl" })
        {
            var r = await Book(c, bill);
            Assert.True(r.Code == 201, r.Body?.ToJsonString());
            Assert.Equal((V(bill, "net"), "0.00"), (r.S("gross"), r.S("vat")));
            Assert.Equal(Fixture.Lines(bill, X), await c.EntryLines(r.S("journalEntryId")));
            Assert.Equal(V(bill, "taxDate"), (await c.Get($"/journal-entries/{r.S("journalEntryId")}")).S("posting_date"));
            Assert.Equal(V(bill, "net"), (await c.Get($"/purchase-bills/{r.S("id")}")).S("outstanding"));
        }

        var vat = await c.Get("/reports/vat?from=2026-01-01&to=2026-03-31");
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
        var boxes = vat.Path("boxes")!.AsArray();
        foreach (var (expected, box) in X["boxes"]!.AsArray().Zip(boxes))
        {
            Assert.Equal((expected![0]!.GetValue<string>(), expected[2]!.GetValue<string>(), expected[4]!.GetValue<string>()),
                (box!["rubric"]!.GetValue<string>(), box["vat"]!.GetValue<string>(), box["vatWholeEuros"]!.GetValue<string>()));
            if (expected[1] is JsonNode turnover) Assert.Equal((turnover.GetValue<string>(), expected[3]!.GetValue<string>()), (box["base"]!.GetValue<string>(), box["baseWholeEuros"]!.GetValue<string>()));
        }
        Assert.Equal(X["boxes"]!.AsArray().Count, boxes.Count);

        var filed = await c.Post("/vat-returns", new { from = "2026-01-01", to = "2026-03-31", filedOn = "2026-04-20" });
        Assert.Equal(X["payable"]!.GetValue<string>(), filed.S("payable"));
        Assert.Equal(Fixture.Lines("filed", X), await c.EntryLines(filed.S("journalEntryId")));

        // Late and delivered in the filed quarter: a correction of that quarter that comes to zero.
        Assert.Equal("VAT_RETURN_FILED", (await Book(c, "euService")).S("code"));
        Assert.Equal(201, (await Book(c, "euService", "2026-04-21")).Code);
        var open = await c.Get("/vat-corrections");
        Assert.Equal(("0.00", "2"), (open.S("open.0.net"), open.Path("open.0.count")!.ToJsonString()));
    }

    [Fact]
    public async Task Reversal_takes_back_both_sides_of_the_vat()
    {
        var c = await Client.NewOwner(f);
        var bill = await Book(c, "nonEu");
        Assert.Equal(200, (await c.Post($"/purchase-bills/{bill.S("id")}/reverse", new { reason = "Dubbel ingevoerd" })).Code);
        foreach (var code in new[] { "1600", "1810", "1820", "4500" }) Assert.Equal((code, "0.00"), (code, await c.BalanceOf(code)));
        var vat = await c.Get("/reports/vat?from=2026-01-01&to=2026-03-31");
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
        Assert.All(vat.Path("boxes")!.AsArray(), b => Assert.Equal("0.00", b!["vat"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("NL", "EU_SERVICES_21")] [InlineData("US", "EU_GOODS_21")] [InlineData("DE", "NON_EU_SERVICES_21")] [InlineData("DE", "REVERSE_CHARGE_NL_9")]
    public async Task Treatment_must_fit_the_country_of_the_supplier(string country, string code) =>
        Assert.Equal("SUPPLIER_COUNTRY", (await Book(await Client.NewOwner(f), country, code, "10.00", "2026-03-01")).S("code"));

    [Fact]
    public async Task Refuses_charged_vat_a_stray_delivery_date_and_use_on_the_wrong_side()
    {
        var c = await Client.NewOwner(f);
        Assert.Equal(422, (await Book(c, "DE", "EU_GOODS_21", "10.00", "2026-03-01", vat: "2.10")).Code);
        Assert.Equal(422, (await Book(c, "NL", "NL_HIGH_21", "10.00", "2026-03-01", "2026-03-01")).Code);
        Assert.Equal(422, (await Book(c, "DE", "EU_GOODS_21", "10.00", "2026-03-01", "1 maart")).Code);
        Assert.Equal("VAT_TREATMENT_BLOCKED", (await Book(c, "DE", "EU_B2B_SERVICES", "10.00", "2026-03-01")).S("code"));
        Assert.Equal("VAT_TREATMENT_BLOCKED", (await c.Post("/products", new { name = "x", unitPrice = "1.00", vatCode = "EU_SERVICES_21" }, false)).S("code"));
    }
}
