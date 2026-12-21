using System.Text.Json.Nodes;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Refunds after crediting a paid invoice, checked against tests/fixtures/refund.expected.json.</summary>
public class RefundTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.Refund;
    static string F(string path) => Fixture.S(path, X);
    static List<string[]> L(string name) => Fixture.Lines(name, X);
    static object Lines(JsonNode n) => n.AsArray().Select(l => new { lineNo = l!["lineNo"]!.GetValue<int>(), quantity = l["quantity"]!.GetValue<string>() });

    /// <summary>Paid invoice, credited 2 of 10 with refund confirmed, and the outgoing bank row imported.</summary>
    static async Task<(Client C, string Invoice, string OutItem)> Setup(AppFactory f, string tag)
    {
        var c = await Client.NewOwner(f, tag);
        var inv = await c.IssuedInvoice(await c.Customer(), quantity: F("invoice|quantity"), unitPrice: F("invoice|unitPrice"));
        await c.Import(Client.Csv(F("receipt|row")));
        var receipt = (await c.Get("/bank-items")).Body!.AsArray().Single()!["id"]!.GetValue<string>();
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = receipt, allocations = new[] { new { invoiceId = inv.Id, amount = F("invoice|gross") } } })).Code);
        var cn = await c.Post($"/sales-invoices/{inv.Id}/credit", new { date = F("credit|date"), reason = "2 uur niet geleverd", lines = Lines(X["credit"]!["lines"]!), refund = true });
        Assert.True(cn.Code == 200, cn.Body?.ToJsonString());
        await c.Import(Client.Csv(F("outgoing|row")));
        var outItem = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == "REF-R-2")!["id"]!.GetValue<string>();
        return (c, inv.Id, outItem);
    }

    async Task<Res> Inv(Client c, string id) => await c.Get($"/sales-invoices/{id}?asOf=2026-03-31");
    static async Task<JsonNode> Item(Client c, string id) => (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["id"]!.GetValue<string>() == id)!;

    [Fact]
    public async Task Refund_after_crediting_a_paid_invoice_follows_the_fixture()
    {
        var c = await Client.NewOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer(), quantity: F("invoice|quantity"), unitPrice: F("invoice|unitPrice"));
        Assert.Equal(F("invoice|number"), inv.Number);
        await c.Import(Client.Csv(F("receipt|row")));
        var receipt = (await c.Get("/bank-items")).Body!.AsArray().Single()!["id"]!.GetValue<string>();
        await c.Post("/bank-allocations", new { bankItemId = receipt, allocations = new[] { new { invoiceId = inv.Id, amount = F("invoice|gross") } } });
        Assert.Equal(F("receipt|statusAfter"), (await Inv(c, inv.Id)).S("display_status"));

        // Crediting a paid invoice needs explicit confirmation that money goes back.
        var refused = await c.Post($"/sales-invoices/{inv.Id}/credit", new { date = F("credit|date"), reason = "2 uur niet geleverd", lines = Lines(X["creditWithoutRefundFlag"]!["lines"]!) });
        Assert.Equal((409, F("creditWithoutRefundFlag|code"), "242.00"), (refused.Code, refused.S("code"), refused.S("detail.toRefund")));

        var cn = await c.Post($"/sales-invoices/{inv.Id}/credit", new { date = F("credit|date"), reason = "2 uur niet geleverd", lines = Lines(X["credit"]!["lines"]!), refund = true });
        Assert.Equal((200, F("credit|number")), (cn.Code, cn.S("number")));
        Assert.Equal(F("credit|gross"), (await c.Get($"/sales-invoices/{cn.S("id")}")).S("gross_total"));
        var i = await Inv(c, inv.Id);
        Assert.Equal((F("credit|outstandingAfter"), F("credit|statusAfter")), (i.S("outstanding"), i.S("display_status")));
        Assert.Equal(F("credit|receivables"), await c.BalanceOf("1300"));

        // Outgoing bank row; the suggestion points at the invoice with a credit balance.
        await c.Import(Client.Csv(F("outgoing|row")));
        var outItem = (await c.Get("/bank-items")).Body!.AsArray().First(x => x!["bank_reference"]!.GetValue<string>() == "REF-R-2")!;
        var outId = outItem["id"]!.GetValue<string>();
        Assert.Equal(L("outgoingImport"), await c.EntryLines(outItem["journal_entry_id"]!.GetValue<string>()));
        var sug = await c.Get($"/bank-items/{outId}/suggestions");
        Assert.Equal((F("suggestion|kind"), F("suggestion|number"), F("suggestion|proposedAmount"), "hoog"), (sug.S("0.kind"), sug.S("0.number"), sug.S("0.proposedAmount"), sug.S("0.confidence")));

        Assert.Equal(F("tooMuch|code"), (await c.Post("/refunds", new { bankItemId = outId, invoiceId = inv.Id, amount = F("tooMuch|amount") })).S("code"));

        var refund = await c.Post("/refunds", new { bankItemId = outId, invoiceId = inv.Id, amount = "242.00" });
        Assert.True(refund.Code == 201, refund.Body?.ToJsonString());
        Assert.Equal(L("refund"), await c.EntryLines(refund.S("journalEntryId")));
        await AssertState(c, inv.Id, outId, "afterRefund");
        // Nothing is owed any more: a second outgoing row cannot refund this invoice again.
        await c.Import(Client.Csv("02-04-2026;-1,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Test;REF-R-9"));
        var spare = (await c.Get("/bank-items")).Body!.AsArray().First(x => x!["bank_reference"]!.GetValue<string>() == "REF-R-9")!;
        Assert.Equal(F("notOwed|code"), (await c.Post("/refunds", new { bankItemId = spare["id"]!.GetValue<string>(), invoiceId = inv.Id, amount = "1.00" })).S("code"));

        var rev = await c.Post($"/refunds/{refund.S("refundId")}/reverse", new { reason = "Verkeerde rekening", date = "2026-03-21" });
        Assert.Equal(200, rev.Code);
        Assert.Equal(L("refundReversal"), await c.EntryLines(rev.S("reversalEntryId")));
        Assert.Equal(L("refund"), await c.EntryLines(refund.S("journalEntryId")));
        await AssertState(c, inv.Id, outId, "afterReversal");
        Assert.Equal("Verkeerde rekening", (await Inv(c, inv.Id)).S("refunds.0.reversal_reason"));

        var tb = await c.Get("/reports/trial-balance?from=2026-03-01&to=2026-03-31");
        Assert.Equal((F("trialBalanceMarch|debit"), F("trialBalanceMarch|credit")), (tb.S("totals.debit"), tb.S("totals.credit")));
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        var a = vat.Path("rubrics")!.AsArray().First(r => r!["rubric"]!.GetValue<string>() == "1a")!;
        Assert.Equal((F("vatMarch1a|base"), F("vatMarch1a|vat")), (a["base"]!.GetValue<string>(), a["vat"]!.GetValue<string>()));
        var bs = await c.Get("/reports/balance-sheet?asOf=2026-03-31");
        Assert.Equal((F("balanceSheet20260331|assets"), F("balanceSheet20260331|liabilities"), F("balanceSheet20260331|equityIncludingResult")),
            (bs.S("totals.assets"), bs.S("totals.liabilities"), bs.S("totals.equityIncludingResult")));
        var actions = (await c.Get("/audit-events")).Body!.AsArray().Select(x => x!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("refund.created", actions);
        Assert.Contains("refund.reversed", actions);
    }

    async Task AssertState(Client c, string invoice, string item, string stage)
    {
        var i = await Inv(c, invoice);
        Assert.Equal((F($"{stage}|outstanding"), F($"{stage}|status")), (i.S("outstanding"), i.S("display_status")));
        Assert.Equal((F($"{stage}|receivables"), F($"{stage}|clearing"), F($"{stage}|bank")), (await c.BalanceOf("1300", "2026-03-31"), await c.BalanceOf("1090", "2026-03-31"), await c.BalanceOf("1000", "2026-03-31")));
        Assert.Equal(F($"{stage}|itemState"), (await Item(c, item))["match_state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Competing_refunds_and_retries_never_pay_back_twice()
    {
        var (c, inv, outItem) = await Setup(f, "rc");
        // A second outgoing row of the same amount: only one of the two may refund the 242.
        await c.Import(Client.Csv("21-03-2026;-242,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Terugbetaling;REF-R-3"));
        var other = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == "REF-R-3")!["id"]!.GetValue<string>();
        var rs = await Task.WhenAll(new[] { outItem, other }.Select(item => c.Post("/refunds", new { bankItemId = item, invoiceId = inv, amount = "242.00" })));
        Assert.Single(rs, r => r.Code == 201);
        Assert.Contains(rs.Single(r => r.Code != 201).S("code"), new[] { "NOTHING_TO_REFUND", "EXCEEDS_REFUNDABLE" });
        Assert.Equal("0.00", (await Inv(c, inv)).S("outstanding"));

        var (c2, inv2, out2) = await Setup(f, "rr");
        var same = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c2.Post("/refunds", new { bankItemId = out2, invoiceId = inv2, amount = "242.00" }, "refund-retry-key-1")));
        Assert.All(same, r => Assert.Equal(201, r.Code));
        Assert.Single(same.Select(r => r.S("refundId")).Distinct());
    }

    [Fact]
    public async Task Refund_rules_isolation_and_database_guard()
    {
        var (c, inv, outItem) = await Setup(f, "rg");
        var receipt = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == "REF-R-1")!["id"]!.GetValue<string>();
        Assert.Equal("NOT_A_PAYMENT", (await c.Post("/refunds", new { bankItemId = receipt, invoiceId = inv, amount = "1.00" })).S("code"));
        var open = await c.IssuedInvoice(await c.Customer("Andere Klant"));
        Assert.Equal("NOTHING_TO_REFUND", (await c.Post("/refunds", new { bankItemId = outItem, invoiceId = open.Id, amount = "1.00" })).S("code"));
        Assert.Equal(422, (await c.Post("/refunds", new { bankItemId = outItem, invoiceId = inv, amount = "-5.00" })).Code);

        var other = await Client.NewOwner(f, "ro");
        var otherOut = (await other.Receipt("-10,00"))["id"]!.GetValue<string>();
        Assert.Equal(404, (await other.Post("/refunds", new { bankItemId = otherOut, invoiceId = inv, amount = "1.00" })).Code);

        Assert.Equal(201, (await c.Post("/refunds", new { bankItemId = outItem, invoiceId = inv, amount = "242.00" })).Code);
        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        foreach (var sql in new[] { "update refund set amount = 1", "delete from refund" })
        {
            var e = await Assert.ThrowsAsync<PostgresException>(() => Dapper.SqlMapper.ExecuteAsync(conn, sql));
            Assert.Contains("append-only", e.MessageText);
        }
    }
}
