using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>
/// The A-D end-to-end slice against real PostgreSQL through the HTTP API: issue a EUR 1,210 invoice,
/// import a EUR 484 receipt, allocate it (726 outstanding), reverse it (1,210 outstanding), and compare
/// journals, reports, VAT and audit with the hand-derived tests/fixtures/slice.expected.json.
/// Steps share state, so they run as one ordered scenario.
/// </summary>
public class SliceTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static string F(string path) => Fixture.S(path);

    [Fact]
    public async Task Invoice_receipt_partial_allocation_and_reversal()
    {
        var c = await Client.NewOwner(f, "slice");

        // 1. Issue invoice 2026-0001 for EUR 1,210.
        var inv = await c.IssuedInvoice(await c.Customer());
        Assert.Equal(F("invoice|number"), inv.Number);
        var i0 = await c.Get($"/sales-invoices/{inv.Id}");
        Assert.Equal((F("invoice|net"), F("invoice|vat"), F("invoice|gross"), F("invoice|dueDate")), (i0.S("net_total"), i0.S("vat_total"), i0.S("gross_total"), i0.S("due_date")));
        Assert.Equal("1210.00", i0.S("outstanding"));
        Assert.Equal(Fixture.Lines("issue"), await c.EntryLines(inv.EntryId));

        // 2. Invoice PDF rendered from the snapshot, stored once, stable hash.
        var p1 = await c.Get($"/sales-invoices/{inv.Id}/pdf");
        var p2 = await c.Get($"/sales-invoices/{inv.Id}/pdf");
        Assert.Equal(200, p1.Code);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(p1.Raw, 0, 5));
        Assert.Equal(p1.Header("X-Content-Sha256"), p2.Header("X-Content-Sha256"));

        // 3. Import a EUR 484 receipt via preview + commit.
        var (preview, commit) = await c.Import(Client.Csv("16-03-2026;484,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Deelbetaling factuur 2026-0001;REF-0001"));
        Assert.Empty(preview.Body!["errors"]!.AsArray());
        Assert.Equal((1, 0), (commit!.Path("posted")!.GetValue<int>(), commit.Path("heldForReview")!.GetValue<int>()));
        var item = (await c.Get("/bank-items")).Body!.AsArray()[0]!;
        Assert.Equal(("484.00", "unmatched"), (item["amount"]!.GetValue<string>(), item["match_state"]!.GetValue<string>()));
        Assert.Equal(Fixture.Lines("import"), await c.EntryLines(item["journal_entry_id"]!.GetValue<string>()));
        var itemId = item["id"]!.GetValue<string>();

        // 4. Suggestion with evidence; nothing posted.
        var sug = await c.Get($"/bank-items/{itemId}/suggestions");
        Assert.Equal((inv.Id, "hoog", "484.00"), (sug.S("0.invoiceId"), sug.S("0.confidence"), sug.S("0.proposedAmount")));
        Assert.Contains("2026-0001", sug.Path("0.reasons")!.ToJsonString());

        // 5. Allocate 484 -> 726 outstanding.
        var alloc = await c.Post("/bank-allocations", new { bankItemId = itemId, allocations = new[] { new { invoiceId = inv.Id, amount = "484.00" } } });
        Assert.Equal(201, alloc.Code);
        var allocationId = alloc.S("allocationIds.0");
        var allocationEntry = alloc.S("journalEntryId");
        Assert.Equal(Fixture.Lines("allocate"), await c.EntryLines(allocationEntry));
        var i1 = await c.Get($"/sales-invoices/{inv.Id}?asOf=2026-03-18");
        Assert.Equal((F("afterAllocation|outstanding"), F("afterAllocation|status")), (i1.S("outstanding"), i1.S("display_status")));
        Assert.Equal(F("afterAllocation|clearingBalance"), await c.BalanceOf("1090"));
        Assert.Equal(F("afterAllocation|bankBalance"), await c.BalanceOf("1000"));
        Assert.Equal(F("afterAllocation|receivables"), await c.BalanceOf("1300"));
        Assert.Equal("matched", (await c.Get("/bank-items")).S("0.match_state"));
        var ageing18 = await c.Get("/reports/receivables-ageing?asOf=2026-03-18");
        Assert.Equal(F("ageing|2026-03-18"), ageing18.S("total"));
        Assert.True(ageing18.Path("reconciled")!.GetValue<bool>());

        // 6. Reverse the allocation -> 1,210 outstanding; statement row and audit trail preserved.
        var auditBefore = (await c.Get("/audit-events")).Body!.AsArray().Count;
        var rev = await c.Post($"/bank-allocations/{allocationId}/reverse", new { reason = "Verkeerde factuur gekozen", date = "2026-03-20" });
        Assert.Equal(200, rev.Code);
        var reversalEntry = rev.S("reversalEntryId");
        Assert.Equal(Fixture.Lines("reversal"), await c.EntryLines(reversalEntry));
        Assert.Equal(allocationEntry, (await c.Get($"/journal-entries/{reversalEntry}")).S("reverses_entry_id"));
        var i2 = await c.Get($"/sales-invoices/{inv.Id}?asOf=2026-03-20");
        Assert.Equal((F("afterReversal|outstanding"), F("afterReversal|status")), (i2.S("outstanding"), i2.S("display_status")));
        var allocs = i2.Path("allocations")!.AsArray();
        Assert.Single(allocs);
        Assert.Equal(("484.00", "Verkeerde factuur gekozen"), (allocs[0]!["amount"]!.GetValue<string>(), allocs[0]!["reversal_reason"]!.GetValue<string>()));
        var items = (await c.Get("/bank-items")).Body!.AsArray();
        Assert.Single(items);
        Assert.Equal((itemId, "484.00", "posted", item["journal_entry_id"]!.GetValue<string>(), F("afterReversal|bankItemState")),
            (items[0]!["id"]!.GetValue<string>(), items[0]!["amount"]!.GetValue<string>(), items[0]!["review_status"]!.GetValue<string>(),
             items[0]!["journal_entry_id"]!.GetValue<string>(), items[0]!["match_state"]!.GetValue<string>()));
        Assert.Equal(F("afterReversal|clearingBalance"), await c.BalanceOf("1090"));
        Assert.Equal(F("afterReversal|bankBalance"), await c.BalanceOf("1000"));
        Assert.Equal(F("afterReversal|receivables"), await c.BalanceOf("1300"));
        Assert.Equal(Fixture.Lines("allocate"), await c.EntryLines(allocationEntry)); // original entry untouched
        var audit = (await c.Get("/audit-events")).Body!.AsArray();
        Assert.True(audit.Count > auditBefore);
        var actions = audit.Select(a => a!["action"]!.GetValue<string>()).ToList();
        foreach (var a in new[] { "invoice.issued", "bank_import.committed", "allocation.created", "allocation.reversed" }) Assert.Contains(a, actions);
        Assert.Equal("Verkeerde factuur gekozen", audit.First(a => a!["action"]!.GetValue<string>() == "allocation.reversed")!["data"]!["reason"]!.GetValue<string>());

        // 7. A second reversal is refused.
        var again = await c.Post($"/bank-allocations/{allocationId}/reverse", new { reason = "nogmaals", date = "2026-03-20" });
        Assert.Equal((409, "ALREADY_REVERSED"), (again.Code, again.S("code")));

        // 8. Supplier bill 100 + 21.
        var sup = await c.Post("/suppliers", new { name = "Kantoorartikelen Test" }, false);
        var bill = await c.Post("/purchase-bills", new { supplierId = sup.S("id"), supplierReference = "INK-77", billDate = "2026-03-10", dueDate = "2026-04-09",
            description = "Printerpapier", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net = "100.00", vat = "21.00" });
        Assert.Equal(201, bill.Code);
        Assert.Equal(Fixture.Lines("bill"), await c.EntryLines(bill.S("journalEntryId")));

        // 9. Reports reconcile to the independent fixture.
        var tb = await c.Get("/reports/trial-balance?from=2026-03-01&to=2026-03-31");
        Assert.Equal((F("trialBalanceMarchAfterReversal|debit"), F("trialBalanceMarchAfterReversal|credit")), (tb.S("totals.debit"), tb.S("totals.credit")));
        Assert.True(tb.Path("balanced")!.GetValue<bool>());
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        var byRubric = vat.Path("rubrics")!.AsArray().ToDictionary(r => r!["rubric"]!.GetValue<string>(), r => (r!["base"]!.GetValue<string>(), r!["vat"]!.GetValue<string>()));
        Assert.Equal((F("vatMarch|1a|base"), F("vatMarch|1a|vat")), byRubric["1a"]);
        Assert.Equal((F("vatMarch|5b|base"), F("vatMarch|5b|vat")), byRubric["5b"]);
        Assert.Equal((F("vatMarch|outputVat"), F("vatMarch|inputVat"), F("vatMarch|netPayable")), (vat.S("outputVat"), vat.S("inputVat"), vat.S("netPayable")));
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
        var pl = await c.Get("/reports/profit-and-loss?from=2026-03-01&to=2026-03-31");
        Assert.Equal((F("profitAndLossMarch|revenue"), F("profitAndLossMarch|expenses"), F("profitAndLossMarch|result")), (pl.S("revenue"), pl.S("expenses"), pl.S("result")));
        var bs = await c.Get("/reports/balance-sheet?asOf=2026-03-31");
        Assert.Equal((F("balanceSheet20260331|assets"), F("balanceSheet20260331|liabilities"), F("balanceSheet20260331|equityIncludingResult")),
            (bs.S("totals.assets"), bs.S("totals.liabilities"), bs.S("totals.equityIncludingResult")));
        Assert.True(bs.Path("balanced")!.GetValue<bool>());
        Assert.Equal(F("ageing|2026-03-31"), (await c.Get("/reports/receivables-ageing?asOf=2026-03-31")).S("total"));
        var late = await c.Get("/reports/receivables-ageing?asOf=2026-05-15");
        Assert.Equal(F("ageing|2026-05-15|bucket"), late.S("rows.0.bucket"));
        Assert.Equal(F("ageing|2026-05-15|amount"), late.Path("buckets")![F("ageing|2026-05-15|bucket")]!.GetValue<string>());

        // 10. Accountant export reconciles to the ledger and carries a manifest.
        var exp = await c.Post("/exports", new { from = "2026-01-01", to = "2026-12-31" }, false);
        Assert.Equal(200, exp.Code);
        Assert.Equal("""{"trialBalanceBalanced":true,"receivablesReconciled":true,"payablesReconciled":true,"vatReconciled":true}""", exp.Path("manifest.checks")!.ToJsonString());
        Assert.Equal(["btw.csv", "grootboek.csv", "kostenplaatsen.csv", "openstaande_inkoop.csv", "openstaande_posten.csv", "proefbalans.csv"],
            exp.Path("manifest.files")!.AsArray().Select(x => x!["name"]!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal));
        var gl = exp.Path("files")!["grootboek.csv"]!.GetValue<string>().Trim().Split("\r\n").Skip(1).Select(l => l.Split(';')).ToList();
        Assert.Equal(2783.00m, gl.Sum(l => decimal.Parse(l[6], System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(2783.00m, gl.Sum(l => decimal.Parse(l[7], System.Globalization.CultureInfo.InvariantCulture)));
    }
}
