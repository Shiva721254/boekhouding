using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>The result of a closed year to equity, checked against tests/fixtures/result-to-equity.expected.json.</summary>
public class YearResultTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.ResultToEquity;
    static string F(string path) => Fixture.S(path, X);
    static async Task<string> Equity(Client c, string asOf) => (await c.Get($"/reports/balance-sheet?asOf={asOf}")).S("totals.equityIncludingResult");

    async Task<Client> ProfitYear()
    {
        var c = await Client.NewOwner(f, "yr", new() { ["fiscalYear"] = 2025 });
        var inv = await c.IssuedInvoice(await c.Customer(), "2025-03-02", "1000.00", "1");
        await c.Import(Client.Csv("20-03-2025;1210,00;NL00TEST0987654321;Klant;Betaling;REF-IN", "21-03-2025;-300,00;NL00TEST0987654322;Eigenaar;Opname;REF-OUT"));
        var items = (await c.Get("/bank-items")).Body!.AsArray().ToDictionary(i => i!["bank_reference"]!.GetValue<string>(), i => i!["id"]!.GetValue<string>());
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = items["REF-IN"], allocations = new[] { new { invoiceId = inv.Id, amount = "1210.00" } } })).Code);
        Assert.Equal(201, (await c.Post("/bank-bookings", new { bankItemId = items["REF-OUT"], accountCode = "0510", amount = "300.00" })).Code);
        return c;
    }

    [Fact]
    public async Task Result_and_private_withdrawals_move_to_equity_and_come_back_on_reopening()
    {
        var c = await ProfitYear();
        Assert.Equal("NOT_CLOSED", (await c.Post("/fiscal-years/2025/result-to-equity")).S("code"));
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        Assert.Equal(F("equity"), (await c.Get("/fiscal-years/2025/close")).S("equity.toEquity"));

        var moved = await c.Post("/fiscal-years/2025/result-to-equity");
        Assert.True(moved.Code == 201, moved.Body?.ToJsonString());
        Assert.Equal(F("date"), moved.S("date"));
        Assert.Equal(Fixture.Lines("profit", X), await c.EntryLines(moved.S("journalEntryId")));
        Assert.Equal((F("equity"), F("equity")), (await Equity(c, "2025-12-31"), await Equity(c, "2026-01-01")));
        Assert.Equal("ALREADY_MOVED", (await c.Post("/fiscal-years/2025/result-to-equity")).S("code"));

        Assert.Equal(200, (await c.Post("/fiscal-years/2025/reopen", new { reason = "Factuur vergeten" }, false)).Code);
        var sheet = (await c.Get("/reports/balance-sheet?asOf=2026-01-01")).Body!["equity"]!.AsArray();
        Assert.DoesNotContain(sheet, r => r!["code"]!.GetValue<string>() == "0500" && r["amount"]!.GetValue<string>() != "0.00");
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        Assert.Equal(Fixture.Lines("profit", X), await c.EntryLines((await c.Post("/fiscal-years/2025/result-to-equity")).S("journalEntryId")));
    }

    [Fact]
    public async Task A_loss_lowers_equity_and_a_closed_january_is_refused()
    {
        var c = await Client.NewOwner(f, "yl", new() { ["fiscalYear"] = 2025 });
        var supplierId = (await c.Post("/suppliers", new { name = "Leverancier" }, false)).S("id");
        await c.Post("/purchase-bills", new { supplierId, supplierReference = "B1", billDate = "2025-04-10", dueDate = "2025-04-10", description = "Kosten", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net = "100.00" });
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);

        var january = (await c.Get("/periods")).Body!.AsArray().First(p => p!["start_date"]!.GetValue<string>() == "2026-01-01")!["id"]!.GetValue<string>();
        Assert.Equal(200, (await c.Post($"/periods/{january}/status", new { status = "locked" }, false)).Code);
        Assert.Equal("PERIOD_CLOSED", (await c.Post("/fiscal-years/2025/result-to-equity")).S("code"));
        Assert.Equal(200, (await c.Post($"/periods/{january}/status", new { status = "open", reason = "Resultaat boeken" }, false)).Code);
        Assert.Equal(Fixture.Lines("loss", X), await c.EntryLines((await c.Post("/fiscal-years/2025/result-to-equity")).S("journalEntryId")));
    }

    [Fact]
    public async Task Nothing_to_move_in_an_empty_year()
    {
        var c = await Client.NewOwner(f, "ye0", new() { ["fiscalYear"] = 2025 });
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        Assert.Equal("NOTHING_TO_MOVE", (await c.Post("/fiscal-years/2025/result-to-equity")).S("code"));
    }
}
