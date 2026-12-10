using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Opening open items from a previous system, checked against tests/fixtures/opening-items.expected.json.</summary>
public class OpeningItemsTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.OpeningItems;
    static string F(string path) => Fixture.S(path, X);
    static List<string[]> L(JsonNode n) => n.AsArray().Select(l => l!.AsArray().Select(x => x!.GetValue<string>()).ToArray()).OrderBy(x => x[0], StringComparer.Ordinal).ToList();

    static object CustomerItem(string customerId) => new { customerId, number = F("customerItem|number"), invoiceDate = F("customerItem|invoiceDate"), dueDate = F("customerItem|dueDate"), amount = F("customerItem|amount") };
    static object SupplierItem(string supplierId) => new { supplierId, reference = F("supplierItem|reference"), billDate = F("supplierItem|billDate"), dueDate = F("supplierItem|dueDate"), amount = F("supplierItem|amount") };

    [Fact]
    public async Task Opening_items_follow_the_fixture_and_behave_like_normal_open_items()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        var sup = (await c.Post("/suppliers", new { name = "Kantoorartikelen Test" }, false)).S("id");

        var ci = await c.Post("/opening-items/customers", CustomerItem(cust));
        Assert.True(ci.Code == 201, ci.Body?.ToJsonString());
        Assert.Equal(F("openingDate"), ci.S("openingDate"));
        Assert.Equal(L(X["customerItem"]!["journal"]!), await c.EntryLines(ci.S("journalEntryId")));
        var si = await c.Post("/opening-items/suppliers", SupplierItem(sup));
        Assert.Equal(L(X["supplierItem"]!["journal"]!), await c.EntryLines(si.S("journalEntryId")));
        Assert.Equal(F("duplicateCode"), (await c.Post("/opening-items/customers", CustomerItem(cust))).S("code"));
        Assert.Equal(F("duplicateCode"), (await c.Post("/opening-items/suppliers", SupplierItem(sup))).S("code"));

        var ov = await c.Get("/opening-items");
        Assert.Equal((F("suspenseAfterItems"), false), (ov.S("suspenseBalance"), ov.Path("complete")!.GetValue<bool>()));

        // Receivables cannot be opened as a lump sum; the regular opening balance clears the suspense account.
        var blocked = await c.Post("/opening-balance", new { date = F("openingDate"), lines = new[] { new { accountCode = F("blockedInOpeningBalance|account"), debit = "1.00", credit = "0" }, new { accountCode = "0500", debit = "0", credit = "1.00" } } });
        Assert.Equal(X["blockedInOpeningBalance"]!["status"]!.GetValue<int>(), blocked.Code);
        var ob = await c.Post("/opening-balance", new { date = F("openingDate"), lines = X["openingBalance"]!["lines"]!.AsArray().Select(l => new { accountCode = l![0]!.GetValue<string>(), debit = l[1]!.GetValue<string>(), credit = l[2]!.GetValue<string>() }) });
        Assert.True(ob.Code is 200 or 201, ob.Body?.ToJsonString());
        ov = await c.Get("/opening-items");
        Assert.Equal((F("openingBalance|suspenseAfter"), true), (ov.S("suspenseBalance"), ov.Path("complete")!.GetValue<bool>()));

        // Ageing and status use the original due date.
        var a1 = await c.Get("/reports/receivables-ageing?asOf=2026-01-05");
        Assert.Equal((F("ageing20260105|total"), F("ageing20260105|bucket")), (a1.S("total"), a1.S("rows.0.bucket")));
        var a2 = await c.Get("/reports/receivables-ageing?asOf=2026-01-20");
        Assert.Equal((F("ageing20260120|total"), F("ageing20260120|bucket")), (a2.S("total"), a2.S("rows.0.bucket")));
        Assert.Equal(F("status20260105"), (await c.Get($"/sales-invoices/{ci.S("id")}?asOf=2026-01-05")).S("display_status"));

        // Not creditable here and no PDF: the document lives in the old system.
        Assert.Equal(F("notCreditable"), (await c.Post($"/sales-invoices/{ci.S("id")}/credit", new { date = "2026-01-05", reason = "test" })).S("code"));
        Assert.Equal(X["noPdf"]!.GetValue<int>(), (await c.Get($"/sales-invoices/{ci.S("id")}/pdf")).Code);

        // Paid like any other invoice.
        await c.Import(Client.Csv(F("receipt|row")));
        var receipt = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == "REF-O-1")!["id"]!.GetValue<string>();
        var sug = await c.Get($"/bank-items/{receipt}/suggestions");
        Assert.Equal((F("receipt|suggestion|kind"), F("receipt|suggestion|number"), F("receipt|suggestion|confidence")), (sug.S("0.kind"), sug.S("0.number"), sug.S("0.confidence")));
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = receipt, allocations = new[] { new { invoiceId = ci.S("id"), amount = F("customerItem|amount") } } })).Code);
        Assert.Equal(F("receipt|statusAfter"), (await c.Get($"/sales-invoices/{ci.S("id")}?asOf=2026-01-31")).S("display_status"));

        await c.Import(Client.Csv(F("payment|row")));
        var payment = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == "REF-O-2")!["id"]!.GetValue<string>();
        Assert.Equal(201, (await c.Post("/bill-payments", new { bankItemId = payment, payments = new[] { new { billId = si.S("id"), amount = F("supplierItem|amount") } } })).Code);
        Assert.Equal(F("payment|statusAfter"), (await c.Get($"/purchase-bills/{si.S("id")}?asOf=2026-01-31")).S("display_status"));

        var tb = await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-01-31");
        Assert.Equal((F("trialBalanceJanuary|debit"), F("trialBalanceJanuary|credit")), (tb.S("totals.debit"), tb.S("totals.credit")));
        var bs = await c.Get("/reports/balance-sheet?asOf=2026-01-31");
        Assert.Equal((F("balanceSheet20260131|assets"), F("balanceSheet20260131|liabilities"), F("balanceSheet20260131|equityIncludingResult")),
            (bs.S("totals.assets"), bs.S("totals.liabilities"), bs.S("totals.equityIncludingResult")));
        var vat = await c.Get("/reports/vat?from=2026-01-01&to=2026-01-31");
        Assert.Equal(F("vatJanuaryOutput"), vat.S("outputVat"));
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());

        // The gapless sales series is untouched: the next real invoice is 2026-0001.
        var inv = await c.IssuedInvoice(cust);
        Assert.Equal("2026-0001", inv.Number);
    }

    [Fact]
    public async Task Invalid_opening_items_are_refused()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        object Item(string number = "X-1", string date = "2025-12-01", string due = "2025-12-31", string amount = "10.00", string? openingDate = null) =>
            new { customerId = cust, number, invoiceDate = date, dueDate = due, amount, openingDate };
        Assert.Equal(422, (await c.Post("/opening-items/customers", Item(number: ""))).Code);
        Assert.Equal(422, (await c.Post("/opening-items/customers", Item(amount: "0.00"))).Code);
        Assert.Equal(422, (await c.Post("/opening-items/customers", Item(due: "2025-11-01"))).Code);
        Assert.Equal(422, (await c.Post("/opening-items/customers", Item(date: "2026-02-01", due: "2026-03-01"))).Code); // not before the opening date
        Assert.Equal(404, (await c.Post("/opening-items/suppliers", new { supplierId = cust, reference = "X", billDate = "2025-12-01", dueDate = "2025-12-31", amount = "1.00" })).Code);

        var jan = (await c.Get("/periods")).Body!.AsArray().First(p => p!["start_date"]!.GetValue<string>() == "2026-01-01")!["id"]!.GetValue<string>();
        await c.Post($"/periods/{jan}/status", new { status = "locked" }, false);
        Assert.Equal("PERIOD_CLOSED", (await c.Post("/opening-items/customers", Item())).S("code"));

        var other = await Client.NewOwner(f, "oi");
        Assert.Equal(404, (await other.Post("/opening-items/customers", Item())).Code);
        Assert.Equal(404, (await other.As(c.WorkspaceId).Get("/opening-items")).Code);
    }
}
