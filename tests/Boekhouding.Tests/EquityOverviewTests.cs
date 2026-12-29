using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Equity overview for the income tax return, checked against tests/fixtures/equity-overview.expected.json.</summary>
public class EquityOverviewTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.EquityOverview;
    static string V(JsonNode? n, string key) => n![key]!.GetValue<string>();

    static async Task ExpectYear(Client c, string year)
    {
        var r = await c.Get($"/reports/equity?from={year}-01-01&to={year}-12-31");
        Assert.Equal(200, r.Code);
        Assert.True(r.Path("ledgerCutoff")!.GetValue<long>() > 0);
        foreach (var (key, expected) in X[year]!.AsObject()) Assert.Equal((key, expected!.ToJsonString()), (key, r.Body![key]!.ToJsonString()));
    }

    static async Task BookPrivate(Client c, JsonNode b)
    {
        var reference = V(b, "row").Split(';')[^1];
        await c.Import(Client.Csv(V(b, "row")), $"{reference}.csv");
        var item = (await c.Get("/bank-items")).Body!.AsArray().Single(i => V(i, "bank_reference") == reference);
        var booked = await c.Post("/bank-bookings", new { bankItemId = V(item, "id"), accountCode = "0510", amount = V(b, "amount") });
        Assert.True(booked.Code == 201, booked.Body?.ToJsonString());
        if (b["reversed"] is { } date)
            Assert.Equal(200, (await c.Post($"/bank-bookings/{booked.S("bookingId")}/reverse", new { reason = "Verkeerde rekening", date = date.GetValue<string>() })).Code);
    }

    [Fact]
    public async Task Deposits_and_withdrawals_are_apart_and_explain_the_result_before_and_after_the_year_end()
    {
        var c = await Client.NewOwner(f, "eq", new() { ["fiscalYear"] = 2025 });
        var opening = await c.Post("/opening-balance", new { date = "2025-01-01", lines = X["opening"]! });
        Assert.True(opening.Code is 200 or 201, opening.Body?.ToJsonString());
        await c.IssuedInvoice(await c.Customer(), "2025-03-02", V(X, "invoiceNet"));
        foreach (var b in X["bank"]!.AsArray()) await BookPrivate(c, b!);
        await ExpectYear(c, "2025");

        // The mistake has to be off the clearing account before the year can close.
        var item = (await c.Get("/bank-items")).Body!.AsArray().Single(i => V(i, "bank_reference") == "REF-3");
        Assert.Equal(201, (await c.Post("/bank-bookings", new { bankItemId = V(item, "id"), accountCode = "1830", amount = "40.00" })).Code);
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/result-to-equity")).Code);
        await ExpectYear(c, "2025");
        await ExpectYear(c, "2026");
    }

    [Fact]
    public async Task Bad_dates_are_refused() =>
        Assert.Equal(422, (await (await Client.NewOwner(f, "eqd")).Get("/reports/equity?from=2025&to=2025-12-31")).Code);
}
