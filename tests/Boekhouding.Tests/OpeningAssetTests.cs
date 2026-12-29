using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;
using Npgsql;
using Dapper;

namespace Boekhouding.Tests;

/// <summary>Business assets from earlier books, checked against tests/fixtures/opening-asset.expected.json.</summary>
public class OpeningAssetTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.OpeningAsset;
    static string F(string path) => Fixture.S(path, X);
    static Task<Client> Owner(AppFactory f) => Client.NewOwner(f, "oa", new() { ["fiscalYear"] = 2025 });

    static Task<Res> Camera(Client c, string depreciated = "720.00", int years = 5, string openingDate = "2025-01-01", string boughtOn = "2023-06-20", string inUseFrom = "2023-07-01", string cost = "2400.00", string residual = "") =>
        c.Post("/assets/opening", new { description = "Camera", boughtOn, inUseFrom, years, cost, residual, depreciated, openingDate });

    static async Task<string> EntryOn(Client c, string date)
    {
        await using var db = await TestDb.OpenAdmin().OpenAsync();
        return (await db.QuerySingleAsync<Guid>("select id from journal_entry where source_type='fixed_asset' and posting_date=@date::date", new { date })).ToString();
    }

    [Theory]
    [InlineData("plan", 5, "2025-01-01", 720)]
    [InlineData("planFromApril", 5, "2025-04-01", 840)]
    [InlineData("planSixYears", 6, "2025-01-01", 600)]
    public void What_is_left_is_spread_over_the_months_that_are_left(string expected, int years, string takenOver, int before)
    {
        var plan = new Depreciation(2400m, 0, years, new DateOnly(2023, 7, 1)) { TakenOverOn = DateOnly.Parse(takenOver), DepreciatedBefore = before };
        foreach (var (year, amount) in X[expected]!.AsObject()) Assert.Equal(amount!.GetValue<string>(), Money.Str(plan.ForYear(int.Parse(year))));
        Assert.Equal(2400m, plan.UpTo(2040));
        Assert.False(plan.TooFast);
    }

    [Fact]
    public async Task Take_over_depreciate_and_dispose()
    {
        var c = await Owner(f);
        var camera = await Camera(c);
        Assert.True(camera.Code == 201, camera.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("opening", X), await c.EntryLines(camera.S("journalEntryId")));
        Assert.Equal(F("suspense"), (await c.Get("/opening-items")).S("suspenseBalance"));
        var ob = await c.Post("/opening-balance", new { date = "2025-01-01", lines = new[] { new { accountCode = "0990", debit = F("bookValue"), credit = "0" }, new { accountCode = "0500", debit = "0", credit = F("bookValue") } } });
        Assert.True(ob.Code is 200 or 201, ob.Body?.ToJsonString());
        Assert.Equal("0.00", (await c.Get("/opening-items")).S("suspenseBalance"));
        var equity = await c.Get("/reports/equity?from=2025-01-01&to=2025-12-31");
        Assert.Equal((F("bookValue"), "0.00"), (equity.S("start"), equity.S("result")));

        Assert.Equal("DEPRECIATION_MISSING", (await c.Post("/fiscal-years/2025/close")).S("code"));
        Assert.Equal(201, (await c.Post("/assets/depreciation", new { year = 2025 })).Code);
        Assert.Equal(Fixture.Lines("year2025", X), await c.EntryLines(await EntryOn(c, "2025-12-31")));
        Assert.Equal(F("bookValueAfter2025"), (await c.Get("/assets")).S("0.bookValue"));
        Assert.Equal("ASSET_HAS_ENTRIES", (await c.Post($"/assets/{camera.S("billId")}/reverse-opening", new { reason = "Verkeerd" })).S("code"));
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        Assert.Equal(201, (await c.Post($"/assets/{camera.S("billId")}/dispose", new { date = "2026-03-10" })).Code);
        Assert.Equal(Fixture.Lines("disposal", X), await c.EntryLines(await EntryOn(c, "2026-03-10")));
    }

    [Fact]
    public async Task A_mistake_is_reversed_and_the_asset_can_be_entered_again()
    {
        var c = await Owner(f);
        var id = (await Camera(c, "270.00", years: 6)).S("billId");
        Assert.Equal(200, (await c.Post($"/assets/{id}/reverse-opening", new { reason = "Verkeerd bedrag" })).Code);
        Assert.Equal(404, (await c.Post($"/assets/{id}/reverse-opening", new { reason = "Nog een keer" })).Code);
        Assert.Empty((await c.Get("/assets")).Body!.AsArray());
        Assert.Equal("0.00", (await c.Get("/opening-items")).S("suspenseBalance"));
        Assert.Equal(201, (await Camera(c)).Code);
        await using var db = await TestDb.OpenAdmin().OpenAsync();
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("update fixed_asset set cost = 1 where reversal_entry_id is null"));
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("delete from fixed_asset"));
    }

    [Theory]
    [InlineData("600.00", 5, "2025-01-01", "2023-06-20", "2023-07-01", "")] // more than 20% a year is left
    [InlineData("2400.01", 5, "2025-01-01", "2023-06-20", "2023-07-01", "")] // more than the cost
    [InlineData("2400.00", 5, "2025-01-01", "2023-06-20", "2023-07-01", "100.00")] // below the residual value
    [InlineData("720.00", 1, "2025-01-01", "2023-06-20", "2023-07-01", "")] // the years are over, but not the depreciation
    [InlineData("720.00", 5, "2025-01-15", "2023-06-20", "2023-07-01", "")] // not the first of a month
    [InlineData("0", 5, "2025-01-01", "2025-01-01", "2025-01-01", "")] // bought in these books
    [InlineData("0", 5, "2025-01-01", "2023-06-20", "2023-06-01", "")] // used before it was bought
    [InlineData("10.00", 5, "2025-01-01", "2024-12-20", "2025-02-01", "")] // depreciated before it was used
    public async Task What_cannot_be_right_is_refused(string depreciated, int years, string openingDate, string boughtOn, string inUseFrom, string residual) =>
        Assert.Equal(422, (await Camera(await Owner(f), depreciated, years, openingDate, boughtOn, inUseFrom, residual: residual)).Code);

    [Fact]
    public async Task A_fully_depreciated_asset_can_be_taken_over()
    {
        var c = await Owner(f);
        Assert.Equal(201, (await Camera(c, "2400.00", years: 1)).Code);
        Assert.Equal("NOTHING_TO_DEPRECIATE", (await c.Post("/assets/depreciation", new { year = 2025 })).S("code"));
    }

    [Fact]
    public async Task An_asset_bought_earlier_in_the_same_year_counts_for_the_kia()
    {
        var c = await Client.NewOwner(f, "oa", new() { ["fiscalYear"] = 2026 });
        Assert.Equal(201, (await Camera(c, "100.00", 5, "2026-04-01", "2026-02-10", "2026-02-10", "3000.00")).Code);
        Assert.Equal(F("kia2026"), (await c.Get("/assets/allowance?year=2026")).S("kia"));
    }
}
