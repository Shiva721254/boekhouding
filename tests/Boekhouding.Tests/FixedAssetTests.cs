using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Modules;
using Dapper;

namespace Boekhouding.Tests;

/// <summary>Business assets and depreciation, checked against tests/fixtures/depreciation.expected.json.</summary>
public class FixedAssetTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.Depreciation;
    static string F(string path) => Fixture.S(path, X);
    static Task<Client> Owner(AppFactory f) => Client.NewOwner(f, "fa", new() { ["fiscalYear"] = 2025 });

    static async Task<Res> Laptop(Client c, string vatCode = "NL_HIGH_21", string net = "1500.00", int years = 5, string residual = "", string inUseFrom = "2025-07-01")
    {
        var supplierId = (await c.Post("/suppliers", new { name = "Computerwinkel" }, false)).S("id");
        return await c.Post("/purchase-bills", new { supplierId, supplierReference = "L-1", billDate = "2025-06-28", dueDate = "2025-07-28", description = "Laptop", vatCode, net, asset = new { years, residual, inUseFrom } });
    }

    static Task<Res> Depreciate(Client c, int year) => c.Post("/assets/depreciation", new { year });
    static async Task<string> EntryOn(Client c, string date)
    {
        await using var db = await TestDb.OpenAdmin().OpenAsync();
        return (await db.QuerySingleAsync<Guid>("select id from journal_entry where source_type='fixed_asset' and posting_date=@date::date and reverses_entry_id is null order by created_at desc limit 1", new { date })).ToString();
    }

    [Fact]
    public void The_official_example_and_a_plan_that_does_not_divide_evenly()
    {
        var machine = new Depreciation(30000m, 5000m, 10, new DateOnly(2025, 10, 1));
        foreach (var (year, amount) in X["machine"]!.AsObject()) Assert.Equal(amount!.GetValue<string>(), Money.Str(machine.ForYear(int.Parse(year))));
        var uneven = new Depreciation(1000m, 0, 7, new DateOnly(2025, 1, 1));
        Assert.Equal(X["uneven"]!.AsArray().Select(a => a!.GetValue<string>()), Enumerable.Range(2025, 7).Select(y => Money.Str(uneven.ForYear(y))));
        Assert.Equal(1000m, Enumerable.Range(2025, 10).Sum(uneven.ForYear));
    }

    [Theory]
    [InlineData(4, "", 422)]
    [InlineData(4, "200.00", 201)]
    [InlineData(5, "1000.00", 422)]
    [InlineData(0, "", 422)]
    public async Task At_most_twenty_percent_a_year(int years, string residual, int expected) =>
        Assert.Equal(expected, (await Laptop(await Owner(f), net: "1000.00", years: years, residual: residual)).Code);

    [Fact]
    public async Task Buy_depreciate_and_dispose()
    {
        var c = await Owner(f);
        var bill = await Laptop(c);
        Assert.True(bill.Code == 201, bill.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("purchase", X), await c.EntryLines(bill.S("journalEntryId")));

        Assert.Equal("DEPRECIATION_MISSING", (await c.Post("/fiscal-years/2025/close")).S("code"));
        Assert.Equal("EARLIER_YEAR_MISSING", (await c.Post($"/assets/{bill.S("id")}/dispose", new { date = "2026-03-10" })).S("code"));
        var booked = await Depreciate(c, 2025);
        Assert.True(booked.Code == 201, booked.Body?.ToJsonString());
        Assert.Equal("NOTHING_TO_DEPRECIATE", (await Depreciate(c, 2025)).S("code"));
        Assert.Equal(Fixture.Lines("year2025", X), await c.EntryLines(await EntryOn(c, "2025-12-31")));
        Assert.Equal(F("bookValueAfter2025"), (await c.Get("/assets")).S("0.bookValue"));
        Assert.Equal("ASSET_HAS_ENTRIES", (await c.Post($"/purchase-bills/{bill.S("id")}/reverse", new { reason = "Verkeerd" })).S("code"));

        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        var disposed = await c.Post($"/assets/{bill.S("id")}/dispose", new { date = "2026-03-10" });
        Assert.True(disposed.Code == 201, disposed.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("disposal", X), await c.EntryLines(await EntryOn(c, "2026-03-10")));
        Assert.Equal("NOTHING_TO_DEPRECIATE", (await Depreciate(c, 2026)).S("code"));

        Assert.Equal(200, (await c.Post($"/assets/{bill.S("id")}/reverse", new { reason = "Toch niet verkocht" })).Code);
        Assert.Equal(201, (await Depreciate(c, 2026)).Code);
    }

    [Fact]
    public async Task Taking_everything_back_leaves_no_asset()
    {
        var c = await Owner(f);
        var bill = (await Laptop(c)).S("id");
        await Depreciate(c, 2025);
        Assert.Equal(200, (await c.Post($"/assets/{bill}/reverse", new { reason = "Verkeerd geboekt" })).Code);
        Assert.Equal(200, (await c.Post($"/purchase-bills/{bill}/reverse", new { reason = "Verkeerd geboekt" })).Code);
        Assert.Empty((await c.Get("/assets")).Body!.AsArray());
        var trial = await c.Get("/reports/balance-sheet?asOf=2025-12-31");
        Assert.Equal("0.00", trial.S("totals.assets"));
    }

    [Fact]
    public async Task Under_the_KOR_the_vat_is_part_of_the_cost()
    {
        var c = await Owner(f);
        Assert.Equal(201, (await c.Post("/kor", new { startsOn = "2025-01-01" }, false)).Code);
        Assert.Equal(Fixture.Lines("purchaseKor", X), await c.EntryLines((await Laptop(c, "KOR", "1815.00")).S("journalEntryId")));
    }

    [Fact]
    public async Task The_bill_is_kept_seven_years_after_the_last_entry_on_the_asset()
    {
        var c = await Owner(f);
        var bill = (await Laptop(c)).S("id");
        await c.Import(Client.Csv("01-08-2025;-1815,00;NL00TEST0987654321;Computerwinkel;Laptop;REF-L"));
        var item = (await c.Get("/bank-items")).S("0.id");
        Assert.Equal(201, (await c.Post("/bill-payments", new { bankItemId = item, payments = new[] { new { billId = bill, amount = "1815.00" } } })).Code);
        await Depreciate(c, 2025);
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        Assert.Equal(201, (await c.Post($"/assets/{bill}/dispose", new { date = "2026-03-10" })).Code);

        var db = TestDb.OpenAdmin();
        Guid ws;
        await using (var cn = await db.OpenAsync())
        {
            ws = await cn.QuerySingleAsync<Guid>("select workspace_id from purchase_bill where id=@id::uuid", new { id = bill });
            await cn.ExecuteAsync("insert into fiscal_year_close (workspace_id, year, result, closed_by) select workspace_id, 2026, 0, closed_by from fiscal_year_close where workspace_id=@ws", new { ws });
        }
        Assert.Equal(0, (await Retention.EraseWorkspace(db, ws, DateOnly.Parse(F("retention|keptOn")))).Bills);
        Assert.Equal(1, (await Retention.EraseWorkspace(db, ws, DateOnly.Parse(F("retention|erasedOn")))).Bills);
    }
}
