using System.Text.Json.Nodes;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Reversing a wrongly booked purchase bill, checked against tests/fixtures/reverse-bill.expected.json.</summary>
public class ReverseBillTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.ReverseBill;
    static string F(string path) => Fixture.S(path, X);

    static async Task<string> Supplier(Client c) => (await c.Post("/suppliers", new { name = "Kantoorartikelen Test" }, false)).S("id");

    static Task<Res> Book(Client c, string supplierId, string net, string date = "2026-03-10") =>
        c.Post("/purchase-bills", new { supplierId, supplierReference = "A-1", billDate = date, dueDate = date, description = "Printerpapier", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net });

    static Task<Res> Reverse(Client c, string bill, string reason = "Verkeerd bedrag ingevoerd") => c.Post($"/purchase-bills/{bill}/reverse", new { reason });

    static async Task AssertBalances(Client c, string state)
    {
        foreach (var code in new[] { "1600", "1820", "4500" }) Assert.Equal((code, F($"{state}|{code}")), (code, await c.BalanceOf(code)));
        var ageing = await c.Get("/reports/payables-ageing?asOf=2026-03-31");
        Assert.Equal(F($"{state}|payables"), ageing.S("total"));
        Assert.True(ageing.Path("reconciled")!.GetValue<bool>());
        Assert.True((await c.Get("/reports/vat?from=2026-01-01&to=2026-03-31")).Path("reconciled")!.GetValue<bool>());
    }

    [Fact]
    public async Task Reversal_mirrors_the_bill_and_the_number_can_be_booked_again()
    {
        var c = await Client.NewOwner(f);
        var sup = await Supplier(c);
        var booked = await Book(c, sup, "100.00");
        var bill = booked.S("id");
        Assert.Equal(Fixture.Lines("booked", X), await c.EntryLines(booked.S("journalEntryId")));

        Assert.Equal(422, (await Reverse(c, bill, "x")).Code);
        var rev = await Reverse(c, bill);
        Assert.True(rev.Code == 200, rev.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("reversed", X), await c.EntryLines(rev.S("reversalEntryId")));
        Assert.Equal(Fixture.Lines("booked", X), await c.EntryLines(booked.S("journalEntryId")));
        Assert.Equal(F("postingDate"), (await c.Get($"/journal-entries/{rev.S("reversalEntryId")}")).S("posting_date"));
        var after = await c.Get($"/purchase-bills/{bill}");
        Assert.Equal((F("afterReversal|outstanding"), F("afterReversal|status"), "Verkeerd bedrag ingevoerd"), (after.S("outstanding"), after.S("display_status"), after.S("reversal_reason")));
        await AssertBalances(c, "afterReversal");
        var vat = (await c.Get("/reports/vat?from=2026-01-01&to=2026-03-31")).Body!.ToJsonString();
        Assert.Contains($"\"base\":\"{F("afterReversal|vatBase")}\",\"vat\":\"{F("afterReversal|vat")}\"", vat);
        Assert.Equal((409, "ALREADY_REVERSED"), ((await Reverse(c, bill)).Code, (await Reverse(c, bill)).S("code")));

        // The same supplier number again, now correct; and still only once.
        var again = await Book(c, sup, "10.00");
        Assert.True(again.Code == 201, again.Body?.ToJsonString());
        Assert.Equal(F("afterRebooking|outstanding"), (await c.Get($"/purchase-bills/{again.S("id")}")).S("outstanding"));
        await AssertBalances(c, "afterRebooking");
        Assert.Equal(409, (await Book(c, sup, "10.00")).Code);
    }

    [Fact]
    public async Task Paid_closed_opening_and_foreign_bills_are_refused()
    {
        var c = await Client.NewOwner(f, "revbill");
        var sup = await Supplier(c);
        var bill = (await Book(c, sup, "100.00")).S("id");

        // Another workspace and a read-only call see nothing to reverse.
        Assert.Equal(404, (await (await Client.NewOwner(f, "revbillother")).As(c.WorkspaceId).Post($"/purchase-bills/{bill}/reverse", new { reason = "niet van mij" })).Code);

        // A payment must be taken back first; the reversed bill then takes no payment any more.
        await c.Import(Client.Csv("20-03-2026;-121,00;NL00TEST04;Kantoorartikelen Test;Betaling;REF-RB"));
        var item = (await c.Get("/bank-items")).S("0.id");
        var pay = new { bankItemId = item, payments = new[] { new { billId = bill, amount = "121.00" } } };
        var paid = await c.Post("/bill-payments", pay);
        Assert.Equal("BILL_HAS_PAYMENTS", (await Reverse(c, bill)).S("code"));
        Assert.Equal(200, (await c.Post($"/bill-payments/{paid.S("paymentIds.0")}/reverse", new { reason = "verkeerd gekoppeld", date = "2026-03-20" })).Code);

        // An open item from the old system was never booked here as a bill with VAT.
        var opening = await c.Post("/opening-items/suppliers", new { supplierId = sup, reference = "OUD-1", billDate = "2025-12-01", dueDate = "2025-12-31", amount = "50.00" });
        Assert.True(opening.Code == 201, opening.Body?.ToJsonString());
        Assert.Equal("NOT_REVERSIBLE", (await Reverse(c, opening.S("id"))).S("code"));

        // A closed month is refused, and nothing is changed.
        var march = (await c.Get("/periods")).Body!.AsArray().First(p => p!["start_date"]!.GetValue<string>() == "2026-03-01")!["id"]!.GetValue<string>();
        Assert.Equal(200, (await c.Post($"/periods/{march}/status", new { status = "locked", reason = "btw aangegeven" }, false)).Code);
        Assert.Equal((409, "PERIOD_CLOSED"), ((await Reverse(c, bill)).Code, (await Reverse(c, bill)).S("code")));
        Assert.Equal("121.00", (await c.Get($"/purchase-bills/{bill}")).S("outstanding"));
        Assert.Equal(200, (await c.Post($"/periods/{march}/status", new { status = "open", reason = "correctie" }, false)).Code);

        Assert.Equal(200, (await Reverse(c, bill)).Code);
        Assert.Equal("EXCEEDS_OUTSTANDING", (await c.Post("/bill-payments", pay)).S("code"));
    }

    [Fact]
    public async Task Database_keeps_a_bill_fixed_and_retention_blanks_the_reason()
    {
        var c = await Client.NewOwner(f, "revret", new() { ["fiscalYear"] = 2025 });
        var bill = (await Book(c, await Supplier(c), "100.00", "2025-03-10")).S("id");
        await using var admin = new NpgsqlDataSourceBuilder(TestDb.AdminConnString).Build();
        await using var cn = await admin.OpenConnectionAsync();
        async Task Refused(string change) => Assert.Equal("P0001",
            (await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync($"update purchase_bill set {change} where id=@id::uuid", new { id = bill }))).SqlState);
        await Refused("gross = gross + 1");
        var rev = await Reverse(c, bill);
        Assert.True(rev.Code == 200, rev.Body?.ToJsonString());
        await Refused("reversal_reason = 'anders'");
        await Refused("reversal_entry_id = null, reversed_at = null, reversed_by = null, reversal_reason = null");

        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        await using var login = new NpgsqlDataSourceBuilder(TestDb.ConnString).Build();
        await Jobs.RunOnce(new Db(login), Jobs.Retention, new JobOptions(), default, new DateOnly(2033, 1, 1));
        Assert.Equal(0, await cn.ExecuteScalarAsync<int>(
            """
            select (select count(*) from purchase_bill where id=@id::uuid and (erased_at is null or reversal_reason like 'Verkeerd%'))::int
                 + (select count(*) from journal_entry where id=@rev::uuid and description like '%Verkeerd%')::int
            """, new { id = bill, rev = rev.S("reversalEntryId") }));
    }
}
