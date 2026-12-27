using System.Text.Json.Nodes;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Marking a VAT return as filed, checked against tests/fixtures/vat-return.expected.json.</summary>
public class VatReturnTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.VatReturn;
    static string F(string path) => Fixture.S(path, X);

    static async Task<Res> Bill(Client c, string date, string net, string code = "NL_HIGH_21", string reference = "A-1")
    {
        var sup = await c.Post("/suppliers", new { name = $"Leverancier {Guid.NewGuid()}" }, false);
        return await c.Post("/purchase-bills", new { supplierId = sup.S("id"), supplierReference = reference, billDate = date, dueDate = date, description = "Test", expenseAccountCode = "4500", vatCode = code, net });
    }

    /// <summary>The first quarter of vat-rounding.expected.json.</summary>
    static async Task<string> FirstQuarter(Client c)
    {
        var customer = await c.Customer();
        foreach (var s in Fixture.VatRounding["sales"]!.AsArray()) await c.IssuedInvoice(customer, "2026-03-02", s![0]!.GetValue<string>(), "1", s[1]!.GetValue<string>());
        foreach (var b in Fixture.VatRounding["bills"]!.AsArray()) Assert.Equal(201, (await Bill(c, "2026-03-10", b![0]!.GetValue<string>(), b[1]!.GetValue<string>())).Code);
        return customer;
    }

    static Task<Res> File(Client c, string from = "2026-01-01", string to = "2026-03-31", string filedOn = "2026-04-20") => c.Post("/vat-returns", new { from, to, filedOn });

    [Fact]
    public async Task Filing_clears_the_vat_accounts_and_paying_empties_1830()
    {
        var c = await Client.NewOwner(f);
        await FirstQuarter(c);
        var before = (await c.Get("/reports/vat?from=2026-01-01&to=2026-03-31")).Path("boxes")!.ToJsonString();
        var filed = await File(c);
        Assert.True(filed.Code == 201, filed.Body?.ToJsonString());
        Assert.Equal(F("q1|payable"), filed.S("payable"));
        Assert.Equal(Fixture.Lines("q1", X), await c.EntryLines(filed.S("journalEntryId")));
        foreach (var code in new[] { "1810", "1820" }) Assert.Equal((code, "0.00"), (code, await c.BalanceOf(code)));

        // The overview of the filed quarter and of the quarter with the clearing entry both still agree with the ledger.
        var after = await c.Get("/reports/vat?from=2026-01-01&to=2026-03-31");
        Assert.Equal((before, true), (after.Path("boxes")!.ToJsonString(), after.Path("reconciled")!.GetValue<bool>()));
        Assert.True((await c.Get("/reports/vat?from=2026-04-01&to=2026-06-30")).Path("reconciled")!.GetValue<bool>());

        await c.Import(Client.Csv($"28-04-2026;{F("q1|paid")};NL00TEST09;Belastingdienst;Btw Q1;BTW-Q1"));
        var item = (await c.Get("/bank-items")).S("0.id");
        var paid = await c.Post("/bank-bookings", new { bankItemId = item, accountCode = "1830", amount = "403.00", description = "Btw Q1" });
        Assert.True(paid.Code is 200 or 201, paid.Body?.ToJsonString());
        Assert.Equal("0.00", await c.BalanceOf("1830"));

        // A quarter with only deductible VAT is a claim.
        Assert.Equal(201, (await Bill(c, "2026-05-10", F("q2|net"))).Code);
        var q2 = await File(c, "2026-04-01", "2026-06-30", "2026-07-15");
        Assert.Equal(F("q2|payable"), q2.S("payable"));
        Assert.Equal(Fixture.Lines("q2", X), await c.EntryLines(q2.S("journalEntryId")));
    }

    [Fact]
    public async Task Filed_period_takes_no_vat_but_stays_open_for_other_entries()
    {
        var c = await Client.NewOwner(f);
        var customer = await FirstQuarter(c);
        Assert.Equal(201, (await File(c)).Code);

        Assert.Equal((409, "VAT_RETURN_FILED"), ((await Bill(c, "2026-03-31", "10.00")).Code, (await Bill(c, "2026-03-31", "10.00")).S("code")));
        var draft = await c.Post("/sales-invoices", new { customerId = customer, invoiceDate = "2026-03-20", supplyDate = "2026-03-20", lines = new[] { new { description = "Te laat", quantity = "1", unitPrice = "10.00", vatCode = "NL_HIGH_21" } } }, false);
        Assert.Equal("VAT_RETURN_FILED", (await c.Post($"/sales-invoices/{draft.S("id")}/issue")).S("code"));
        Assert.Equal("0.00", await c.BalanceOf("1820"));

        await c.Import(Client.Csv("30-03-2026;-5,00;;Bank;Kosten;KOSTEN-1"));
        var fee = await c.Post("/bank-bookings", new { bankItemId = (await c.Get("/bank-items")).S("0.id"), accountCode = "4900", amount = "5.00", description = "Bankkosten" });
        Assert.True(fee.Code is 200 or 201, fee.Body?.ToJsonString());
        Assert.Equal(201, (await Bill(c, "2026-04-01", "10.00")).Code);
    }

    [Fact]
    public async Task Undo_mirrors_the_entry_and_only_the_latest_return_can_be_undone()
    {
        var c = await Client.NewOwner(f);
        await FirstQuarter(c);
        var q1 = await File(c);
        var q2 = await File(c, "2026-04-01", "2026-06-30", "2026-07-15");
        Assert.True(q2.Code == 201 && q2.Path("journalEntryId") is null, "a nil return is filed without an entry");
        Task<Res> Undo(string id, string reason = "Per ongeluk gemarkeerd") => c.Post($"/vat-returns/{id}/undo", new { reason });

        Assert.Equal("LATER_RETURN_FILED", (await Undo(q1.S("id"))).S("code"));
        Assert.Equal(422, (await Undo(q2.S("id"), "x")).Code);
        Assert.Equal(200, (await Undo(q2.S("id"))).Code);
        var undone = await Undo(q1.S("id"));
        Assert.Equal(Fixture.Lines("q1Undone", X), await c.EntryLines(undone.S("reversalEntryId")));
        Assert.Equal("ALREADY_UNDONE", (await Undo(q1.S("id"))).S("code"));
        Assert.Equal(201, (await Bill(c, "2026-03-31", "10.00")).Code);
        Assert.Equal(201, (await File(c)).Code);
    }

    [Fact]
    public async Task Refuses_wrong_ranges_dates_overlap_and_strangers()
    {
        var c = await Client.NewOwner(f, "vatreturn");
        await FirstQuarter(c);
        foreach (var (from, to) in new[] { ("2026-01-02", "2026-03-31"), ("2026-02-01", "2026-04-30"), ("2026-01-01", "2026-02-28") }) Assert.Equal(422, (await File(c, from, to)).Code);
        foreach (var filedOn in new[] { "2026-03-31", "2099-01-01", "" }) Assert.Equal(422, (await File(c, filedOn: filedOn)).Code);
        Assert.Equal("PERIOD_NOT_ENDED", (await File(c, "2098-01-01", "2098-12-31", "2099-01-01")).S("code"));
        Assert.Equal(422, (await c.Post("/vat-returns", new { from = "2026-01-01", to = "2026-03-31", filedOn = "2026-04-20" }, false)).Code);

        var other = await Client.NewOwner(f, "vatreturnother");
        Assert.Equal(404, (await File(other.As(c.WorkspaceId))).Code);

        var filed = await File(c, "2026-03-01", "2026-03-31");
        Assert.Equal(201, filed.Code);
        Assert.Equal("VAT_RETURN_FILED", (await File(c)).S("code"));

        // The database itself keeps the filed return as it is.
        await using var admin = new NpgsqlDataSourceBuilder(TestDb.AdminConnString).Build();
        await using var cn = await admin.OpenConnectionAsync();
        foreach (var sql in new[] { "update vat_return set payable = payable + 1", "delete from vat_return" })
            Assert.Equal("P0001", (await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync(sql))).SqlState);
    }

    [Fact]
    public async Task Unfiled_earlier_vat_gives_a_warning_and_an_opening_balance_does_not_disturb_the_check()
    {
        var c = await Client.NewOwner(f);
        var opening = await c.Post("/opening-balance", new { date = "2026-01-01", lines = new object[] { new { accountCode = "0500", debit = "100.00" }, new { accountCode = "1810", credit = "100.00" } } });
        Assert.True(opening.Code is 200 or 201, $"{opening.Code} {opening.Body?.ToJsonString()}");
        await FirstQuarter(c);
        Assert.Contains("EARLIER_NOT_FILED", (await c.Get("/vat-returns/preview?from=2026-04-01&to=2026-06-30")).Body!.ToJsonString());
        Assert.Equal(201, (await File(c)).Code);
        Assert.DoesNotContain("EARLIER_NOT_FILED", (await c.Get("/vat-returns/preview?from=2026-04-01&to=2026-06-30")).Body!.ToJsonString());
        Assert.Equal("-100.00", await c.BalanceOf("1810"));
    }
}
