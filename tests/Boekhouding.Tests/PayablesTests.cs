using System.Text.Json.Nodes;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Supplier payments: outgoing bank rows allocated to purchase bills, checked against tests/fixtures/bill-payment.expected.json.</summary>
public class PayablesTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.BillPayment;
    static string F(string path) => Fixture.S(path, X);
    static List<string[]> L(string name) => Fixture.Lines(name, X);
    static object Pay(string item, string bill, string amount) => new { bankItemId = item, payments = new[] { new { billId = bill, amount } } };

    static async Task<string> Supplier(Client c, string name = "Kantoorartikelen Test") => (await c.Post("/suppliers", new { name }, false)).S("id");

    static async Task<string> Bill(Client c, string supplierId, string reference = "A-1", string net = "100.00")
    {
        var r = await c.Post("/purchase-bills", new { supplierId, supplierReference = reference, billDate = "2026-03-10", dueDate = "2026-04-09",
            description = "Printerpapier", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net });
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return r.S("id");
    }

    static async Task<JsonNode> Outgoing(Client c, string amount, string? reference = null, string description = "Betaling")
    {
        reference ??= Guid.NewGuid().ToString("N")[..10];
        await c.Import(Client.Csv($"20-03-2026;{amount};NL00TEST04;Kantoorartikelen Test;{description};{reference}"), $"{reference}.csv");
        return (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == reference)!;
    }

    static async Task<JsonNode> Item(Client c, string id) => (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["id"]!.GetValue<string>() == id)!;

    [Fact]
    public async Task Partial_and_full_payment_then_reversal_match_the_fixture()
    {
        var c = await Client.NewOwner(f);
        var bill = await Bill(c, await Supplier(c));

        // Import the outgoing payment: Bank C / Kruisposten D.
        await c.Import(Client.Csv(F("bankRow")));
        var item = (await c.Get("/bank-items")).Body!.AsArray().Single()!;
        var itemId = item["id"]!.GetValue<string>();
        Assert.Equal(L("import"), await c.EntryLines(item["journal_entry_id"]!.GetValue<string>()));

        // The suggestion explains itself: reference, exact amount, supplier name.
        var sug = await c.Get($"/bank-items/{itemId}/suggestions");
        Assert.Equal(("bill", bill, "hoog", "121.00"), (sug.S("0.kind"), sug.S("0.billId"), sug.S("0.confidence"), sug.S("0.proposedAmount")));
        Assert.Equal(3, sug.Path("0.reasons")!.AsArray().Count);

        // Pay 50.
        var p50 = await c.Post("/bill-payments", Pay(itemId, bill, "50.00"));
        Assert.Equal((201, "71.00"), (p50.Code, p50.S("remaining")));
        Assert.Equal(L("pay50"), await c.EntryLines(p50.S("journalEntryId")));
        await AssertState(c, bill, itemId, "afterPay50");

        // Pay the remaining 71.
        var p71 = await c.Post("/bill-payments", Pay(itemId, bill, "71.00"));
        Assert.Equal(L("pay71"), await c.EntryLines(p71.S("journalEntryId")));
        await AssertState(c, bill, itemId, "afterPay71");
        Assert.Equal(F("afterPay71|bank"), await c.BalanceOf("1000"));

        // Reverse the 71: own entry, original untouched, bank row kept.
        var rev = await c.Post($"/bill-payments/{p71.S("paymentIds.0")}/reverse", new { reason = "Dubbel betaald?", date = "2026-03-25" });
        Assert.Equal(200, rev.Code);
        Assert.Equal(L("reverse71"), await c.EntryLines(rev.S("reversalEntryId")));
        Assert.Equal(L("pay71"), await c.EntryLines(p71.S("journalEntryId")));
        await AssertState(c, bill, itemId, "afterReverse71");
        Assert.Equal(F("afterReverse71|bank"), await c.BalanceOf("1000"));
        var detail = await c.Get($"/purchase-bills/{bill}?asOf=2026-03-31");
        Assert.Equal(("Dubbel betaald?", 2), (detail.S("payments.1.reversal_reason"), detail.Path("payments")!.AsArray().Count));
        Assert.Equal((409, "ALREADY_REVERSED"), (await c.Post($"/bill-payments/{p71.S("paymentIds.0")}/reverse", new { reason = "nogmaals", date = "2026-03-25" })) is var again ? (again.Code, again.S("code")) : default);

        // Reports reconcile.
        var tb = await c.Get("/reports/trial-balance?from=2026-03-01&to=2026-03-31");
        Assert.Equal((F("trialBalanceMarch|debit"), F("trialBalanceMarch|credit")), (tb.S("totals.debit"), tb.S("totals.credit")));
        var bs = await c.Get("/reports/balance-sheet?asOf=2026-03-31");
        Assert.Equal((F("balanceSheet20260331|assets"), F("balanceSheet20260331|liabilities"), F("balanceSheet20260331|equityIncludingResult")),
            (bs.S("totals.assets"), bs.S("totals.liabilities"), bs.S("totals.equityIncludingResult")));
        Assert.True(bs.Path("balanced")!.GetValue<bool>());
        Assert.Equal(F("statusOn20260415WithOutstanding"), (await c.Get($"/purchase-bills/{bill}?asOf=2026-04-15")).S("display_status"));

        var actions = (await c.Get("/audit-events")).Body!.AsArray().Select(a => a!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(2, actions.Count(a => a == "bill_payment.created"));
        Assert.Contains("bill_payment.reversed", actions);
    }

    static async Task AssertState(Client c, string bill, string itemId, string stage)
    {
        var b = await c.Get($"/purchase-bills/{bill}?asOf=2026-03-31");
        Assert.Equal((F($"{stage}|outstanding"), F($"{stage}|status")), (b.S("outstanding"), b.S("display_status")));
        Assert.Equal(F($"{stage}|payables"), await c.BalanceOf("1600"));
        Assert.Equal(F($"{stage}|clearing"), await c.BalanceOf("1090"));
        var i = await Item(c, itemId);
        Assert.Equal((F($"{stage}|itemUnallocated"), F($"{stage}|itemState")), (i["unallocated"]!.GetValue<string>(), i["match_state"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Receipts_and_payments_cannot_be_crossed()
    {
        var c = await Client.NewOwner(f);
        var bill = await Bill(c, await Supplier(c));
        var inv = await c.IssuedInvoice(await c.Customer());
        var receipt = (await c.Receipt("1210,00"))["id"]!.GetValue<string>();
        var payment = (await Outgoing(c, "-121,00"))["id"]!.GetValue<string>();
        Assert.Equal("NOT_A_PAYMENT", (await c.Post("/bill-payments", Pay(receipt, bill, "1.00"))).S("code"));
        Assert.Equal("NOT_A_RECEIPT", (await c.Post("/bank-allocations", new { bankItemId = payment, allocations = new[] { new { invoiceId = inv.Id, amount = "1.00" } } })).S("code"));
        Assert.Equal("invoice", (await c.Get($"/bank-items/{receipt}/suggestions")).S("0.kind"));
    }

    [Fact]
    public async Task Competing_payments_never_exceed_bill_outstanding_or_bank_amount()
    {
        var c = await Client.NewOwner(f);
        var sup = await Supplier(c);
        var bill = await Bill(c, sup); // 121
        var items = new[] { await Outgoing(c, "-100,00"), await Outgoing(c, "-100,00"), await Outgoing(c, "-100,00") };
        var rs = await Task.WhenAll(items.Select(i => c.Post("/bill-payments", Pay(i["id"]!.GetValue<string>(), bill, "100.00"))));
        Assert.Single(rs, r => r.Code == 201);
        Assert.All(rs.Where(r => r.Code != 201), r => Assert.Equal("EXCEEDS_OUTSTANDING", r.S("code")));
        Assert.Equal("21.00", (await c.Get($"/purchase-bills/{bill}")).S("outstanding"));

        var bills = new[] { await Bill(c, sup, "B-1"), await Bill(c, sup, "B-2"), await Bill(c, sup, "B-3") };
        var one = (await Outgoing(c, "-150,00"))["id"]!.GetValue<string>();
        var rs2 = await Task.WhenAll(bills.Select(b => c.Post("/bill-payments", Pay(one, b, "100.00"))));
        Assert.Single(rs2, r => r.Code == 201);
        Assert.All(rs2.Where(r => r.Code != 201), r => Assert.Equal("ALLOCATION_EXCEEDS", r.S("code")));
        Assert.Equal("50.00", (await Item(c, one))["unallocated"]!.GetValue<string>());
    }

    [Fact]
    public async Task One_payment_settles_several_bills_and_retries_replay()
    {
        var c = await Client.NewOwner(f);
        var sup = await Supplier(c);
        var a = await Bill(c, sup, "C-1"); var b = await Bill(c, sup, "C-2", "200.00"); // 121 + 242
        var item = (await Outgoing(c, "-363,00"))["id"]!.GetValue<string>();
        var body = new { bankItemId = item, payments = new[] { new { billId = a, amount = "121.00" }, new { billId = b, amount = "242.00" } } };
        var rs = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.Post("/bill-payments", body, "pay-two-bills-01")));
        Assert.All(rs, r => Assert.Equal(201, r.Code));
        Assert.Single(rs.Select(r => r.S("journalEntryId")).Distinct());
        Assert.Equal(("betaald", "betaald"), ((await c.Get($"/purchase-bills/{a}")).S("display_status"), (await c.Get($"/purchase-bills/{b}")).S("display_status")));
        Assert.Equal("0.00", await c.BalanceOf("1600"));
    }

    [Fact]
    public async Task Isolation_permissions_and_closed_periods_apply()
    {
        var a = await Client.NewOwner(f, "pa");
        var b = await Client.NewOwner(f, "pb");
        var bill = await Bill(a, await Supplier(a));
        var bItem = (await Outgoing(b, "-10,00"))["id"]!.GetValue<string>();
        Assert.Equal(404, (await b.Post("/bill-payments", Pay(bItem, bill, "1.00"))).Code);
        Assert.Equal(404, (await b.Get($"/purchase-bills/{bill}")).Code);
        Assert.Equal(404, (await b.As(a.WorkspaceId).Get($"/purchase-bills/{bill}")).Code);

        var viewer = await Client.NewOwner(f, "pv");
        await a.Post("/members", new { email = "eigenaar-pv@voorbeeld.test", role = "viewer" }, false);
        var aItem = (await Outgoing(a, "-121,00"))["id"]!.GetValue<string>();
        Assert.Equal(403, (await viewer.As(a.WorkspaceId).Post("/bill-payments", Pay(aItem, bill, "1.00"))).Code);

        var march = (await a.Get("/periods")).Body!.AsArray().First(p => p!["start_date"]!.GetValue<string>() == "2026-03-01")!["id"]!.GetValue<string>();
        await a.Post($"/periods/{march}/status", new { status = "locked" }, false);
        Assert.Equal("PERIOD_CLOSED", (await a.Post("/bill-payments", Pay(aItem, bill, "121.00"))).S("code"));
        var ok = await a.Post("/bill-payments", new { bankItemId = aItem, date = "2026-04-01", payments = new[] { new { billId = bill, amount = "121.00" } } });
        Assert.Equal(201, ok.Code);
    }

    [Fact]
    public async Task Database_refuses_changes_to_payments_and_allocations()
    {
        var c = await Client.NewOwner(f);
        var bill = await Bill(c, await Supplier(c));
        var item = (await Outgoing(c, "-121,00"))["id"]!.GetValue<string>();
        await c.Post("/bill-payments", Pay(item, bill, "121.00"));
        var inv = await c.IssuedInvoice(await c.Customer());
        var rec = (await c.Receipt("10,00"))["id"]!.GetValue<string>();
        await c.Post("/bank-allocations", new { bankItemId = rec, allocations = new[] { new { invoiceId = inv.Id, amount = "10.00" } } });
        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        foreach (var sql in new[] { "update bill_payment set amount = 1", "delete from bill_payment", "update allocation set amount = 1", "delete from allocation" })
        {
            var e = await Assert.ThrowsAsync<PostgresException>(() => Dapper.SqlMapper.ExecuteAsync(conn, sql));
            Assert.Contains("append-only", e.MessageText);
        }
    }
}
