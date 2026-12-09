using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Partial credit notes, checked against tests/fixtures/partial-credit.expected.json.</summary>
public class CreditNoteTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.PartialCredit;
    static string F(string path) => Fixture.S(path, X);
    static List<string[]> L(string name) => Fixture.Lines(name, X);
    static object Credit(string date, JsonNode? lines) => new { date, reason = "Gedeeltelijk geannuleerd", lines = lines?.AsArray().Select(l => new { lineNo = l!["lineNo"]!.GetValue<int>(), quantity = l["quantity"]!.GetValue<string>() }) };

    static async Task<(string Id, Res Issued)> Invoice(Client c, JsonNode lines)
    {
        var d = await c.Post("/sales-invoices", new { customerId = await c.Customer(), invoiceDate = "2026-03-02", supplyDate = "2026-03-01",
            lines = lines.AsArray().Select(l => new { description = l!["description"]!.GetValue<string>(), quantity = l["quantity"]!.GetValue<string>(), unitPrice = l["unitPrice"]!.GetValue<string>(), vatCode = l["vatCode"]!.GetValue<string>() }) }, false);
        Assert.True(d.Code == 201, d.Body?.ToJsonString());
        var i = await c.Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.True(i.Code == 200, i.Body?.ToJsonString());
        return (d.S("id"), i);
    }

    async Task<Res> Inv(Client c, string id) => await c.Get($"/sales-invoices/{id}?asOf=2026-03-31");

    [Fact]
    public async Task Partial_credit_notes_follow_the_fixture()
    {
        var c = await Client.NewOwner(f);
        var (id, issued) = await Invoice(c, X["invoice"]!["lines"]!);
        Assert.Equal(F("invoice|number"), issued.S("number"));
        var inv = await Inv(c, id);
        Assert.Equal((F("invoice|net"), F("invoice|vat"), F("invoice|gross")), (inv.S("net_total"), inv.S("vat_total"), inv.S("gross_total")));
        Assert.Equal(L("issue"), await c.EntryLines(issued.S("journalEntryId")));

        // cn1: 2 of the 10 hours.
        var cn1 = await c.Post($"/sales-invoices/{id}/credit", Credit("2026-03-10", X["steps"]!["cn1"]!["lines"]));
        Assert.True(cn1.Code == 200, cn1.Body?.ToJsonString());
        Assert.Equal(F("steps|cn1|number"), cn1.S("number"));
        Assert.Equal(L("cn1"), await c.EntryLines(cn1.S("journalEntryId")));
        var cn1Doc = await c.Get($"/sales-invoices/{cn1.S("id")}");
        Assert.Equal((F("steps|cn1|gross"), F("invoice|number"), "1"), (cn1Doc.S("gross_total"), cn1Doc.S("snapshot.creditsInvoiceNumber"), cn1Doc.Path("lines.0.credits_line_no")!.ToJsonString()));
        inv = await Inv(c, id);
        Assert.Equal((F("steps|cn1|outstandingAfter"), F("steps|cn1|statusAfter")), (inv.S("outstanding"), inv.S("display_status")));
        Assert.Equal("8.0000", inv.S("creditable_lines.0.remaining"));

        // More than remains on the line.
        var over = await c.Post($"/sales-invoices/{id}/credit", Credit("2026-03-10", X["steps"]!["overCredit"]!["lines"]));
        Assert.Equal((409, F("steps|overCredit|code"), F("steps|overCredit|remainingQuantity")), (over.Code, over.S("code"), over.S("detail.remainingQuantity")));

        // A payment of 500.
        var item = (await c.Receipt("500,00"))["id"]!.GetValue<string>();
        var alloc = await c.Post("/bank-allocations", new { bankItemId = item, allocations = new[] { new { invoiceId = id, amount = F("steps|receipt|amount") } } });
        inv = await Inv(c, id);
        Assert.Equal((F("steps|receipt|outstandingAfter"), F("steps|receipt|statusAfter")), (inv.S("outstanding"), inv.S("display_status")));

        // Crediting the rest of line 1 would exceed what is still owed: refused, and no number used.
        var above = await c.Post($"/sales-invoices/{id}/credit", Credit("2026-03-12", X["steps"]!["creditAbovePaidPart"]!["lines"]));
        Assert.Equal((409, F("steps|creditAbovePaidPart|code")), (above.Code, above.S("code")));
        var next = (await c.Get("/sales-invoices")).Body!.AsArray().Count(i => i!["number"] is not null);
        Assert.Equal(X["steps"]!["creditAbovePaidPart"]!["nextNumberUnchanged"]!.GetValue<int>() - 1, next);

        // cn2: the books (9% VAT).
        var cn2 = await c.Post($"/sales-invoices/{id}/credit", Credit("2026-03-12", X["steps"]!["cn2"]!["lines"]));
        Assert.Equal(F("steps|cn2|number"), cn2.S("number"));
        Assert.Equal(L("cn2"), await c.EntryLines(cn2.S("journalEntryId")));
        Assert.Equal(F("steps|cn2|outstandingAfter"), (await Inv(c, id)).S("outstanding"));

        // Reverse the payment, then credit everything that is left.
        await c.Post($"/bank-allocations/{alloc.S("allocationIds.0")}/reverse", new { reason = "Betaling hoort bij andere factuur", date = "2026-03-20" });
        Assert.Equal(F("steps|reverseReceipt|outstandingAfter"), (await Inv(c, id)).S("outstanding"));
        var cn3 = await c.Post($"/sales-invoices/{id}/credit", Credit("2026-03-25", null));
        Assert.Equal((F("steps|cn3|number"), F("steps|cn3|gross")), (cn3.S("number"), (await c.Get($"/sales-invoices/{cn3.S("id")}")).S("gross_total")));
        Assert.Equal(L("cn3"), await c.EntryLines(cn3.S("journalEntryId")));
        inv = await Inv(c, id);
        Assert.Equal((F("steps|cn3|outstandingAfter"), F("steps|cn3|statusAfter")), (inv.S("outstanding"), inv.S("display_status")));
        Assert.Equal(3, inv.Path("credit_notes")!.AsArray().Count);
        Assert.Equal(F("steps|again|code"), (await c.Post($"/sales-invoices/{id}/credit", Credit("2026-03-25", null))).S("code"));

        // VAT nets to zero per rubric and reconciles with the ledger.
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        var byRubric = vat.Path("rubrics")!.AsArray().ToDictionary(r => r!["rubric"]!.GetValue<string>(), r => (r!["base"]!.GetValue<string>(), r!["vat"]!.GetValue<string>()));
        Assert.Equal((F("vatMarchAfterAll|1a|base"), F("vatMarchAfterAll|1a|vat")), byRubric["1a"]);
        Assert.Equal((F("vatMarchAfterAll|1b|base"), F("vatMarchAfterAll|1b|vat")), byRubric["1b"]);
        Assert.Equal(F("vatMarchAfterAll|outputVat"), vat.S("outputVat"));
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
        Assert.True((await c.Get("/reports/trial-balance?from=2026-03-01&to=2026-03-31")).Path("balanced")!.GetValue<bool>());
    }

    [Fact]
    public async Task Closing_credit_note_takes_the_vat_rounding_remainder()
    {
        var c = await Client.NewOwner(f);
        var r = X["rounding"]!;
        var (id, _) = await Invoice(c, new JsonArray(new JsonObject { ["description"] = "Kopie", ["quantity"] = r["invoice"]!["quantity"]!.GetValue<string>(), ["unitPrice"] = r["invoice"]!["unitPrice"]!.GetValue<string>(), ["vatCode"] = "NL_HIGH_21" }));
        var inv = await Inv(c, id);
        Assert.Equal((F("rounding|invoice|net"), F("rounding|invoice|vat"), F("rounding|invoice|gross")), (inv.S("net_total"), inv.S("vat_total"), inv.S("gross_total")));
        var n = 0;
        foreach (var exp in r["credits"]!.AsArray())
        {
            var cn = await c.Post($"/sales-invoices/{id}/credit", Credit("2026-03-10", exp!["lines"]));
            Assert.True(cn.Code == 200, cn.Body?.ToJsonString());
            var doc = await c.Get($"/sales-invoices/{cn.S("id")}");
            Assert.Equal((exp["net"]!.GetValue<string>(), exp["vat"]!.GetValue<string>(), exp["gross"]!.GetValue<string>()), (doc.S("net_total"), doc.S("vat_total"), doc.S("gross_total")));
            Assert.Equal(doc.S("vat_total"), doc.S("snapshot.totals.vat")); // the document shows what was booked
            n++;
        }
        Assert.Equal(3, n);
        Assert.Equal(F("rounding|outstandingAfter"), (await Inv(c, id)).S("outstanding"));
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        Assert.Equal(F("rounding|vat1aAfter"), vat.Path("rubrics")!.AsArray().First(x => x!["rubric"]!.GetValue<string>() == "1a")!["vat"]!.GetValue<string>());
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
    }

    [Fact]
    public async Task Invalid_credit_requests_are_refused_and_retries_replay()
    {
        var c = await Client.NewOwner(f);
        var (id, _) = await Invoice(c, X["invoice"]!["lines"]!);
        object Lines(params (int, string)[] l) => new { date = "2026-03-10", reason = "test", lines = l.Select(x => new { lineNo = x.Item1, quantity = x.Item2 }) };
        var bad = await c.Post($"/sales-invoices/{id}/credit", Lines((9, "1"))); Assert.True(bad.Code == 422, bad.Body?.ToJsonString());
        Assert.Equal(422, (await c.Post($"/sales-invoices/{id}/credit", Lines((1, "0")))).Code);
        Assert.Equal(422, (await c.Post($"/sales-invoices/{id}/credit", Lines((1, "1"), (1, "1")))).Code);
        Assert.Equal(422, (await c.Post($"/sales-invoices/{id}/credit", Lines((1, "1.00001")))).Code);
        var rs = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.Post($"/sales-invoices/{id}/credit", Lines((1, "1")), "credit-retry-key-1")));
        Assert.Single(rs.Select(r => r.S("number")).Distinct());
        Assert.Equal("9.0000", (await Inv(c, id)).S("creditable_lines.0.remaining"));
        var cn = (await c.Get("/sales-invoices")).Body!.AsArray().First(i => i!["kind"]!.GetValue<string>() == "credit_note")!["id"]!.GetValue<string>();
        Assert.Equal("NOT_CREDITABLE", (await c.Post($"/sales-invoices/{cn}/credit", new { date = "2026-03-10", reason = "test" })).S("code"));
    }
}
