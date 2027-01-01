using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Year-end close, checked against tests/fixtures/year-end-close.expected.json (fiscal year 2025, already ended).</summary>
public class YearEndTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.YearEnd;
    static string F(string path) => Fixture.S(path, X);
    static List<string[]> L(JsonNode n) => n.AsArray().Select(l => l!.AsArray().Select(x => x!.GetValue<string>()).ToArray()).OrderBy(x => x[0], StringComparer.Ordinal).ToList();
    static List<string[]> PreviewLines(Res r) => r.Body!["lines"]!.AsArray().Select(l => new[] { l!["code"]!.GetValue<string>(), l["debit"]!.GetValue<string>(), l["credit"]!.GetValue<string>() }).ToList();
    static Dictionary<string, object?> Year2025 => new() { ["fiscalYear"] = 2025 };

    async Task<(Client C, string InvoiceId, string ReceiptId)> Scenario(string tag)
    {
        var c = await Client.NewOwner(f, tag, Year2025);
        var cust = await c.Customer();
        var inv = await c.IssuedInvoice(cust, F("scenario|invoice|date"), F("scenario|invoice|unitPrice"), F("scenario|invoice|quantity"));
        Assert.Equal("2025-0001", inv.Number);
        var sup = (await c.Post("/suppliers", new { name = "Kantoorartikelen Test" }, false)).S("id");
        foreach (var b in X["scenario"]!["bills"]!.AsArray())
        {
            var r = await c.Post("/purchase-bills", new { supplierId = sup, supplierReference = b!["reference"]!.GetValue<string>(), billDate = b["date"]!.GetValue<string>(),
                dueDate = b["date"]!.GetValue<string>(), description = "Kosten", expenseAccountCode = b["account"]!.GetValue<string>(), vatCode = "NL_HIGH_21", net = b["net"]!.GetValue<string>() });
            Assert.True(r.Code == 201, r.Body?.ToJsonString());
        }
        await c.Import(Client.Csv(F("scenario|receipt|row")));
        var receipt = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == "REF-Y-1")!["id"]!.GetValue<string>();
        Assert.Equal(201, (await c.Post("/sales-invoices", new { customerId = cust, invoiceDate = F("scenario|draft|date"), supplyDate = F("scenario|draft|date"),
            lines = new[] { new { description = "Concept", quantity = "1", unitPrice = "10.00", vatCode = "NL_HIGH_21" } } }, false)).Code);
        return (c, inv.Id, receipt);
    }

    [Fact]
    public async Task Close_follows_the_fixture_and_reopen_reverses_it()
    {
        var (c, invoiceId, receipt) = await Scenario("ye");

        // Blocked while a bank item is unmatched.
        var blocked = await c.Post("/fiscal-years/2025/close");
        Assert.Equal((X["blockedBeforeMatching"]!["status"]!.GetValue<int>(), F("blockedBeforeMatching|code")), (blocked.Code, blocked.S("code")));
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = receipt, allocations = new[] { new { invoiceId, amount = F("scenario|receipt|amount") } } })).Code);

        var pv = await c.Get("/fiscal-years/2025/close");
        Assert.True(pv.Path("canClose")!.GetValue<bool>(), pv.Body!.ToJsonString());
        Assert.Equal(F("preview|result"), pv.S("result"));
        Assert.Equal(L(X["preview"]!["lines"]!), PreviewLines(pv));
        Assert.Equal(X["preview"]!["warnings"]!.AsArray().Select(w => w!.GetValue<string>()), pv.Body!["warnings"]!.AsArray().Select(w => w!["code"]!.GetValue<string>()));
        var before = await c.Get("/reports/balance-sheet?asOf=2025-12-31");
        Assert.Equal((F("afterClose|balanceSheetBeforeClose|currentResult"), F("afterClose|balanceSheetBeforeClose|equityIncludingResult")), (before.S("currentResult"), before.S("totals.equityIncludingResult")));

        var closed = await c.Post("/fiscal-years/2025/close");
        Assert.True(closed.Code == 201, closed.Body?.ToJsonString());
        Assert.Equal(F("preview|result"), closed.S("result"));
        Assert.True(closed.Path("nextYearCreated")!.GetValue<bool>());
        Assert.Equal(L(X["closingEntry"]!["lines"]!), await c.EntryLines(closed.S("journalEntryId")));
        Assert.Equal(F("closingEntry|date"), (await c.Get($"/journal-entries/{closed.S("journalEntryId")}")).S("posting_date"));

        var pl = await c.Get("/reports/profit-and-loss?from=2025-01-01&to=2025-12-31");
        Assert.Equal((F("afterClose|profitAndLoss2025|revenue"), F("afterClose|profitAndLoss2025|expenses"), F("afterClose|profitAndLoss2025|result")), (pl.S("revenue"), pl.S("expenses"), pl.S("result")));
        var bs = await c.Get("/reports/balance-sheet?asOf=2025-12-31");
        Assert.Equal((F("afterClose|balanceSheet20251231|assets"), F("afterClose|balanceSheet20251231|liabilities"), F("afterClose|balanceSheet20251231|equityIncludingResult"), F("afterClose|balanceSheet20251231|currentResult")),
            (bs.S("totals.assets"), bs.S("totals.liabilities"), bs.S("totals.equityIncludingResult"), bs.S("currentResult")));
        Assert.True(bs.Path("balanced")!.GetValue<bool>());
        Assert.Equal(F("afterClose|balanceSheet20251231|account0900"), bs.Body!["equity"]!.AsArray().First(r => r!["code"]!.GetValue<string>() == "0900")!["amount"]!.GetValue<string>());

        var periods = (await c.Get("/periods")).Body!.AsArray();
        Assert.Equal(X["afterClose"]!["periodsLocked"]!.GetValue<int>(), periods.Count(p => p!["start_date"]!.GetValue<string>().StartsWith("2025") && p["status"]!.GetValue<string>() == "locked"));
        Assert.Equal(X["afterClose"]!["nextYearPeriods"]!.GetValue<int>(), periods.Count(p => p!["start_date"]!.GetValue<string>().StartsWith("2026")));

        var late = await c.Post("/opening-balance", new { date = "2025-06-01", lines = new[] { new { accountCode = "1000", debit = "1.00", credit = "0" }, new { accountCode = "0500", debit = "0", credit = "1.00" } } });
        Assert.Equal((X["afterClose"]!["postingInClosedYear"]!["status"]!.GetValue<int>(), F("afterClose|postingInClosedYear|code")), (late.Code, late.S("code")));
        var again = await c.Post("/fiscal-years/2025/close");
        Assert.Equal((X["afterClose"]!["secondClose"]!["status"]!.GetValue<int>(), F("afterClose|secondClose|code")), (again.Code, again.S("code")));
        var june = periods.First(p => p!["start_date"]!.GetValue<string>() == "2025-06-01")!["id"]!.GetValue<string>();
        Assert.Equal("YEAR_CLOSED", (await c.Post($"/periods/{june}/status", new { status = "open", reason = "correctie nodig" }, false)).S("code"));
        Assert.Contains((await c.Get("/fiscal-years")).Body!.AsArray(), y => y!["year"]!.GetValue<int>() == 2025 && y["closed_at"] is not null);

        // Reopen: owner only, with a reason; the reversal mirrors the closing entry.
        Assert.Equal(422, (await c.Post("/fiscal-years/2025/reopen", new { reason = "kort" }, false)).Code);
        var reopened = await c.Post("/fiscal-years/2025/reopen", new { reason = "Correctie afschrijving" }, false);
        Assert.True(reopened.Code == 200, reopened.Body?.ToJsonString());
        Assert.Equal(L(X["reopen"]!["reversalLines"]!), await c.EntryLines(reopened.S("reversalEntryId")));
        Assert.Equal(F("reopen|balance0900After"), (await c.Get("/reports/balance-sheet?asOf=2025-12-31")).Body!["equity"]!.AsArray()
            .FirstOrDefault(r => r!["code"]!.GetValue<string>() == "0900")?["amount"]?.GetValue<string>() ?? "0.00");
        Assert.Equal(X["reopen"]!["periodsOpenAfter"]!.GetValue<int>(), (await c.Get("/periods")).Body!.AsArray().Count(p => p!["start_date"]!.GetValue<string>().StartsWith("2025") && p["status"]!.GetValue<string>() == "open"));
        Assert.Equal("NOT_CLOSED", (await c.Post("/fiscal-years/2025/reopen", new { reason = "nogmaals heropenen" }, false)).S("code"));

        // And it can be closed again, with a new entry.
        var second = await c.Post("/fiscal-years/2025/close");
        Assert.True(second.Code == 201, second.Body?.ToJsonString());
        Assert.False(second.Path("nextYearCreated")!.GetValue<bool>());
        Assert.NotEqual(closed.S("journalEntryId"), second.S("journalEntryId"));
        var actions = (await c.Get("/audit-events")).Body!.AsArray().Select(a => a!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(2, actions.Count(a => a == "year.closed"));
        Assert.Single(actions, a => a == "year.reopened");
    }

    [Fact]
    public async Task Blockers_and_permissions()
    {
        // The current year has not ended.
        var cur = await Client.NewOwner(f, "cur", new() { ["fiscalYear"] = DateTime.UtcNow.Year });
        Assert.Contains((await cur.Get($"/fiscal-years/{DateTime.UtcNow.Year}/close")).Body!["blockers"]!.AsArray(), b => b!["code"]!.GetValue<string>() == F("yearNotEnded|code"));
        Assert.Equal(404, (await cur.Get("/fiscal-years/1999/close")).Code);

        var owner = await Client.NewOwner(f, "yeo", Year2025);
        // A locked last period blocks: the closing entry has to be posted there.
        var dec = (await owner.Get("/periods")).Body!.AsArray().First(p => p!["start_date"]!.GetValue<string>() == "2025-12-01")!["id"]!.GetValue<string>();
        await owner.Post($"/periods/{dec}/status", new { status = "locked" }, false);
        Assert.Equal("LAST_PERIOD_LOCKED", (await owner.Post("/fiscal-years/2025/close")).S("code"));
        await owner.Post($"/periods/{dec}/status", new { status = "open", reason = "afsluiten jaar" }, false);

        // An unbalanced opening suspense account blocks.
        var cust = await owner.Customer();
        await owner.Post("/opening-items/customers", new { customerId = cust, number = "OUD-1", invoiceDate = "2024-12-01", dueDate = "2024-12-31", amount = "50.00" });
        Assert.Equal("OPENING_SUSPENSE_OPEN", (await owner.Post("/fiscal-years/2025/close")).S("code"));
        await owner.Post("/opening-balance", new { date = "2025-01-01", lines = new[] { new { accountCode = "0990", debit = "50.00", credit = "0" }, new { accountCode = "0500", debit = "0", credit = "50.00" } } });

        var viewer = await Client.NewOwner(f, "yev");
        var bk = await Client.NewOwner(f, "yebk");
        Assert.Equal(200, (await owner.Post("/members", new { email = "eigenaar-yev@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(200, (await owner.Post("/members", new { email = "eigenaar-yebk@voorbeeld.test", role = "bookkeeper" }, false)).Code);
        Assert.Equal(403, (await viewer.As(owner.WorkspaceId).Post("/fiscal-years/2025/close")).Code);
        var k = bk.As(owner.WorkspaceId);
        var closed = await k.Post("/fiscal-years/2025/close");
        Assert.True(closed.Code == 201, closed.Body?.ToJsonString());
        // No revenue or expenses in 2025: nothing to close out, so no entry, but the year is still locked.
        Assert.Equal(("0.00", null), (closed.S("result"), closed.Body!["journalEntryId"]));
        Assert.Equal(403, (await k.Post("/fiscal-years/2025/reopen", new { reason = "correctie nodig" }, false)).Code);

        // Another workspace sees nothing.
        Assert.Equal(404, (await cur.As(owner.WorkspaceId).Get("/fiscal-years/2025/close")).Code);
    }
}
