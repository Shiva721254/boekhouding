using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;
using Dapper;

namespace Boekhouding.Tests;

/// <summary>VAT on the cash basis, checked against tests/fixtures/cash-basis.expected.json.</summary>
public class CashBasisTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.CashBasis;
    static string F(string path) => Fixture.S(path, X);
    const string Q1 = "from=2026-01-01&to=2026-03-31", Q2 = "from=2026-04-01&to=2026-06-30";

    static async Task<Client> CashOwner(AppFactory f, string from = "2026-01-01")
    {
        var c = await Client.NewOwner(f);
        var r = await c.Post("/cash-basis", new { startsOn = from }, false);
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return c;
    }

    static async Task<(string Id, string EntryId)> Mixed(Client c)
    {
        var d = await c.Post("/sales-invoices", new
        {
            customerId = await c.Customer(), invoiceDate = "2026-03-20", supplyDate = "2026-03-20",
            lines = new[] { new { description = "Advies", quantity = "1", unitPrice = "1000.00", vatCode = "NL_HIGH_21" }, new { description = "Boeken", quantity = "1", unitPrice = "200.00", vatCode = "NL_LOW_9" } },
        }, false);
        return (d.S("id"), (await c.Post($"/sales-invoices/{d.S("id")}/issue")).S("journalEntryId"));
    }

    static async Task<string> Item(Client c, string amount, string date) => (await c.Receipt(amount, date))["id"]!.GetValue<string>();

    static async Task<Res> Pay(Client c, string invoice, string amount, string date, string? bookOn = null) =>
        await c.Post("/bank-allocations", new { bankItemId = await Item(c, amount.Replace('.', ','), date), date = bookOn, allocations = new[] { new { invoiceId = invoice, amount } } });

    static async Task<string> VatEntry(string date)
    {
        await using var db = await TestDb.OpenAdmin().OpenAsync();
        return (await db.QuerySingleAsync<Guid>("select id from journal_entry where source_type='vat_receipt' and posting_date=@date::date", new { date })).ToString();
    }

    static async Task<Res> Vat(Client c, string range)
    {
        var r = await c.Get($"/reports/vat?{range}");
        Assert.True(r.Path("reconciled")!.GetValue<bool>(), r.Body!.ToJsonString());
        return r;
    }

    static async Task ExpectQuarter(Client c, string range, string quarter)
    {
        var r = await Vat(c, range);
        foreach (var box in new[] { "1a", "1b" })
        {
            var fact = r.Body!["rubrics"]!.AsArray().Single(x => x!["rubric"]!.GetValue<string>() == box)!;
            Assert.Equal(X[quarter]![box]!.AsArray().Select(v => v!.GetValue<string>()), new[] { fact["base"]!.GetValue<string>(), fact["vat"]!.GetValue<string>() });
        }
        Assert.Equal((F($"{quarter}|outputVat"), F($"{quarter}|waiting")), (r.S("outputVat"), r.S("waitingVat")));
    }

    [Fact]
    public void Parts_add_up_to_the_whole_and_an_empty_invoice_has_no_share()
    {
        var parts = Enumerable.Range(0, 8).Select(n => new CashBasisShare(100m, 0, n * 100m / 7).Of(17.36m, 0)).ToList();
        Assert.Equal((0m, 17.36m), (parts[0], parts[7]));
        Assert.Equal(parts.Order(), parts);
        Assert.Equal(0m, new CashBasisShare(0, 0, 0).Of(0, 0));
        Assert.Equal(21m, new CashBasisShare(0, 121m, 121m).Of(0, 21m));
    }

    [Fact]
    public async Task Vat_is_due_in_the_period_of_each_payment()
    {
        var c = await CashOwner(f);
        var inv = await Mixed(c);
        Assert.Equal(Fixture.Lines("issue", X), await c.EntryLines(inv.EntryId));
        var waiting = await Vat(c, Q1);
        Assert.Equal(("0.00", F("waitingAll"), "kasstelsel"), (waiting.S("outputVat"), waiting.S("waitingVat"), waiting.S("basis")));

        var first = await Pay(c, inv.Id, "500.00", "31-03-2026");
        Assert.True(first.Code == 201, first.Body?.ToJsonString());
        Assert.Equal(201, (await Pay(c, inv.Id, "928.00", "10-04-2026")).Code);
        Assert.Equal(Fixture.Lines("firstReceipt", X), await c.EntryLines(await VatEntry("2026-03-31")));
        Assert.Equal(Fixture.Lines("secondReceipt", X), await c.EntryLines(await VatEntry("2026-04-10")));
        await ExpectQuarter(c, Q1, "q1");
        await ExpectQuarter(c, Q2, "q2");

        // Taken off the invoice: its VAT waits again, in the quarter where it was counted.
        Assert.Equal(200, (await c.Post($"/bank-allocations/{first.S("allocationIds.0")}/reverse", new { reason = "Verkeerde factuur", date = "2026-05-01" })).Code);
        Assert.Equal("0.00", (await Vat(c, "from=2026-01-01&to=2026-03-31")).S("outputVat"));
    }

    [Fact]
    public async Task Taking_back_the_only_payment_leaves_everything_waiting()
    {
        var c = await CashOwner(f);
        var inv = await Mixed(c);
        var first = await Pay(c, inv.Id, "500.00", "31-03-2026");
        await c.Post($"/bank-allocations/{first.S("allocationIds.0")}/reverse", new { reason = "Verkeerde factuur", date = "2026-05-01" });
        var r = await Vat(c, Q1);
        Assert.Equal(("0.00", F("waitingAll")), (r.S("outputVat"), r.S("waitingVat")));
    }

    [Fact]
    public async Task A_refund_takes_the_vat_back_when_the_money_goes_back()
    {
        var c = await CashOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer(), "2026-03-02", "100.00");
        await Pay(c, inv.Id, "121.00", "05-03-2026");
        Assert.Equal(200, (await c.Post($"/sales-invoices/{inv.Id}/credit", new { date = "2026-03-12", reason = "Geannuleerd", refund = true })).Code);
        var refund = await c.Post("/refunds", new { bankItemId = await Item(c, "-121,00", "02-04-2026"), invoiceId = inv.Id, amount = "121.00" });
        Assert.True(refund.Code == 201, refund.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("refunded", X), await c.EntryLines(await VatEntry("2026-04-02")));
        var q1 = await Vat(c, Q1);
        Assert.Equal((F("refund|q1"), F("refund|between")), (q1.S("outputVat"), q1.S("waitingVat")));
        Assert.Equal((F("refund|q2"), "0.00"), ((await Vat(c, Q2)).S("outputVat"), (await Vat(c, Q2)).S("waitingVat")));

        Assert.Equal(200, (await c.Post($"/refunds/{refund.S("refundId")}/reverse", new { reason = "Verkeerd gekoppeld", date = "2026-04-03" })).Code);
        Assert.Equal("0.00", (await Vat(c, Q2)).S("outputVat"));
    }

    [Fact]
    public async Task Crediting_the_unpaid_half_leaves_the_vat_on_the_paid_half()
    {
        var c = await CashOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer(), "2026-03-02", "100.00");
        await Pay(c, inv.Id, "60.50", "05-03-2026");
        Assert.Equal(200, (await c.Post($"/sales-invoices/{inv.Id}/credit", new { date = "2026-03-12", reason = "Halve levering", lines = new[] { new { lineNo = 1, quantity = "0.5" } } })).Code);
        var r = await Vat(c, Q1);
        Assert.Equal((F("partlyCredited|due"), F("partlyCredited|waiting")), (r.S("outputVat"), r.S("waitingVat")));
    }

    [Fact]
    public async Task A_payment_matched_after_filing_is_a_correction()
    {
        var c = await CashOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer(), "2026-03-02", "100.00");
        var item = await Item(c, "121,00", "30-03-2026");
        var preview = await c.Get($"/vat-returns/preview?{Q1}");
        Assert.Equal("RECEIPTS_NOT_MATCHED", preview.S("warnings.0.code"));
        Assert.Equal(201, (await c.Post("/vat-returns", new { from = "2026-01-01", to = "2026-03-31", filedOn = "2026-04-20" })).Code);
        var paid = await c.Post("/bank-allocations", new { bankItemId = item, date = "2026-05-06", allocations = new[] { new { invoiceId = inv.Id, amount = "121.00" } } });
        Assert.True(paid.Code == 201, paid.Body?.ToJsonString());
        Assert.Equal(("0.00", F("late")), ((await Vat(c, Q1)).S("outputVat"), (await Vat(c, Q2)).S("outputVat")));
        Assert.Equal(F("late"), (await c.Get("/vat-corrections")).S("open.0.net"));
    }

    [Fact]
    public async Task Purchases_follow_the_bill_date()
    {
        var c = await CashOwner(f);
        var supplierId = (await c.Post("/suppliers", new { name = "Leverancier" }, false)).S("id");
        Assert.Equal(201, (await c.Post("/purchase-bills", new { supplierId, supplierReference = "A-1", billDate = "2026-03-15", dueDate = "2026-04-15", description = "Papier", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net = "100.00" })).Code);
        Assert.Equal(F("inputVat"), (await Vat(c, Q1)).S("inputVat"));
    }

    [Fact]
    public async Task Every_invoice_keeps_the_basis_it_was_issued_on()
    {
        var c = await Client.NewOwner(f);
        var customer = await c.Customer();
        var before = await c.IssuedInvoice(customer, "2026-03-02", "100.00");
        Assert.Equal("INVOICES_EXIST", (await c.Post("/cash-basis", new { startsOn = "2026-01-01" }, false)).S("code"));
        Assert.Equal(422, (await c.Post("/cash-basis", new { startsOn = "2026-04-02" }, false)).Code);
        var id = (await c.Post("/cash-basis", new { startsOn = "2026-04-01" }, false)).S("id");
        Assert.Equal("CASH_BASIS_ACTIVE", (await c.Post("/cash-basis", new { startsOn = "2026-07-01" }, false)).S("code"));

        // Declared in Q1 already, so the payment in Q2 adds nothing.
        await Pay(c, before.Id, "121.00", "10-04-2026");
        Assert.Equal(("21.00", "0.00"), ((await Vat(c, Q1)).S("outputVat"), (await Vat(c, Q2)).S("outputVat")));

        var june = await c.IssuedInvoice(customer, "2026-06-10", "100.00");
        Assert.Equal("INVOICES_EXIST", (await c.Send(HttpMethod.Delete, $"/cash-basis/{id}")).S("code"));
        Assert.Equal(422, (await c.Send(HttpMethod.Put, $"/cash-basis/{id}", new { invoiceFrom = "2026-04-01" })).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Put, $"/cash-basis/{id}", new { invoiceFrom = "2026-07-01" })).Code);
        await c.IssuedInvoice(customer, "2026-07-02", "100.00");
        await Pay(c, june.Id, "121.00", "20-07-2026");
        Assert.Equal("42.00", (await Vat(c, "from=2026-07-01&to=2026-09-30")).S("outputVat"));
    }

    [Fact]
    public async Task Open_invoices_from_earlier_books_are_refused()
    {
        var c = await CashOwner(f);
        var r = await c.Post("/opening-items/customers", new { customerId = await c.Customer(), number = "OUD-1", invoiceDate = "2025-12-10", dueDate = "2026-01-10", amount = "121.00" });
        Assert.Equal("CASH_BASIS_OPENING_ITEM", r.S("code"));
        var csv = "Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag\r\ndebiteur;Klant;F-1;15-12-2025;14-01-2026;605,00\r\n";
        Assert.Equal("IMPORT_INVALID", (await c.Post("/opening-items/import", new { content = csv, fileName = "a.csv", createMissingParties = true })).S("code"));
    }

    [Fact]
    public async Task A_removed_setting_leaves_the_invoice_basis_and_others_cannot_see_it()
    {
        var c = await CashOwner(f);
        var id = (await c.Get("/cash-basis")).S("periods.0.id");
        Assert.Equal(404, (await (await Client.NewOwner(f)).As(c.WorkspaceId).Get("/cash-basis")).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Delete, $"/cash-basis/{id}")).Code);
        await c.IssuedInvoice(await c.Customer(), "2026-03-02", "100.00");
        var r = await Vat(c, Q1);
        Assert.Equal(("21.00", "factuurstelsel"), (r.S("outputVat"), r.S("basis")));
    }
}
