using System.Text.Json.Nodes;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Own ledger accounts, checked against tests/fixtures/ledger-accounts.expected.json.</summary>
public class LedgerAccountTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.LedgerAccounts;
    static string F(string path) => Fixture.S(path, X);
    static string V(JsonNode n, string key) => n[key]!.GetValue<string>();
    static Task<Res> Create(Client c, JsonNode a) => c.Post("/accounts", new { code = V(a, "code"), name = V(a, "name"), type = V(a, "type") }, false);
    static Task<Res> Patch(Client c, string id, object body) => c.Send(HttpMethod.Patch, $"/accounts/{id}", body);
    static async Task<JsonNode> Account(Client c, string code) => (await c.Get("/accounts")).Body!.AsArray().Single(a => V(a!, "code") == code)!;

    static async Task<string> ImportRow(Client c, string row)
    {
        var reference = row.Split(';')[^1];
        Assert.Equal(200, (await c.Import(Client.Csv(row), $"{reference}.csv")).Commit!.Code);
        return V((await c.Get("/bank-items")).Body!.AsArray().Single(i => V(i!, "bank_reference") == reference)!, "id");
    }

    static async Task<Res> Bill(Client c, string account, string reference)
    {
        var sup = (await c.Post("/suppliers", new { name = $"Leverancier {reference}" }, false)).S("id");
        return await c.Post("/purchase-bills", new { supplierId = sup, supplierReference = reference, billDate = F("bill|date"), dueDate = F("bill|date"), description = "Advies", expenseAccountCode = account, vatCode = F("bill|vatCode"), net = F("bill|net") });
    }

    [Fact]
    public async Task Own_accounts_are_used_in_bookings_and_reports_as_in_the_fixture()
    {
        var c = await Client.NewOwner(f);
        foreach (var a in X["accounts"]!.AsArray())
        {
            var r = await Create(c, a!);
            Assert.True(r.Code == 201, r.Body?.ToJsonString());
        }
        foreach (var b in X["bank"]!.AsArray())
        {
            var item = await ImportRow(c, V(b!, "row"));
            var r = await c.Post("/bank-bookings", new { bankItemId = item, accountCode = V(b!, "account"), amount = V(b!, "amount") });
            Assert.True(r.Code == 201, r.Body?.ToJsonString());
            Assert.Equal(Fixture.Lines(V(b!, "lines"), X), await c.EntryLines(r.S("journalEntryId")));
        }
        Assert.Equal(201, (await Bill(c, F("bill|account"), "F-1")).Code);

        var pl = await c.Get("/reports/profit-and-loss?from=2026-03-01&to=2026-03-31");
        Assert.Equal((F("after|profitAndLoss|revenue"), F("after|profitAndLoss|expenses"), F("after|profitAndLoss|result")), (pl.S("revenue"), pl.S("expenses"), pl.S("result")));
        var bs = await c.Get("/reports/balance-sheet?asOf=2026-03-31");
        Assert.Equal((F("after|balanceSheet|assets"), F("after|balanceSheet|liabilities"), F("after|balanceSheet|equityIncludingResult")), (bs.S("totals.assets"), bs.S("totals.liabilities"), bs.S("totals.equityIncludingResult")));
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        Assert.Equal(X["after"]!["vatRubrics"]!.AsArray().Select(x => x!.GetValue<string>()), vat.Path("rubrics")!.AsArray().Select(r => V(r!, "rubric")));
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
    }

    [Fact]
    public async Task Refused_input_system_accounts_roles_and_other_workspaces()
    {
        var c = await Client.NewOwner(f, "la");
        var before = (await c.Get("/accounts")).Body!.AsArray().Count;
        foreach (var a in X["refused"]!.AsArray())
        {
            var r = await Create(c, a!);
            Assert.True(r.Code == 422, $"{a!.ToJsonString()}: {r.Code}");
        }
        Assert.Equal("ACCOUNT_EXISTS", (await c.Post("/accounts", new { code = "4900", name = "Dubbel", type = "expense" }, false)).S("code"));
        foreach (var body in new object[] { new { name = "Anders" }, new { isActive = false } })
            Assert.Equal("SYSTEM_ACCOUNT", (await Patch(c, V(await Account(c, "8000"), "id"), body)).S("code"));

        var id = V(await Account(c, "4900"), "id");
        var other = await Client.NewOwner(f, "laviewer");
        Assert.Equal(404, (await Patch(other, id, new { name = "Van een ander" })).Code);
        Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-laviewer@voorbeeld.test", role = "viewer" }, false)).Code);
        var viewer = other.As(c.WorkspaceId);
        Assert.Equal(403, (await Create(viewer, X["accounts"]![0]!)).Code);
        Assert.Equal(403, (await Patch(viewer, id, new { isActive = false })).Code);
        Assert.Equal(before, (await c.Get("/accounts")).Body!.AsArray().Count);
    }

    [Fact]
    public async Task Switched_off_account_takes_no_new_bookings_but_can_be_reversed_and_closed()
    {
        var c = await Client.NewOwner(f, "loff", new() { ["fiscalYear"] = 2025 });
        Assert.Equal(201, (await c.Post("/accounts", new { code = "4910", name = "Bankkosten", type = "expense" }, false)).Code);
        var id = V(await Account(c, "4910"), "id");
        var first = await ImportRow(c, "10-04-2025;-12,50;NL00TEST01;Bank;Kosten;REF-OFF-1");
        var second = await ImportRow(c, "11-04-2025;-3,00;NL00TEST01;Bank;Kosten;REF-OFF-2");
        var booking = await c.Post("/bank-bookings", new { bankItemId = first, accountCode = "4910", amount = "12.50" });
        Assert.Equal(201, (await c.Post("/bank-bookings", new { bankItemId = second, accountCode = "4910", amount = "3.00" })).Code);

        Assert.Equal(200, (await Patch(c, id, new { name = "Kosten bank", isActive = false })).Code);
        var off = await Account(c, "4910");
        Assert.Equal(("Kosten bank", false, false), (V(off, "name"), off["is_active"]!.GetValue<bool>(), off["bank_bookable"]!.GetValue<bool>()));
        Assert.Equal(200, (await c.Post($"/bank-bookings/{booking.S("bookingId")}/reverse", new { reason = "Verkeerde rekening", date = "2025-04-12" })).Code);
        Assert.Equal("ACCOUNT_NOT_ALLOWED", (await c.Post("/bank-bookings", new { bankItemId = first, accountCode = "4910", amount = "12.50" })).S("code"));
        Assert.Equal(422, (await Bill(c, "4910", "F-UIT")).Code);
        Assert.Equal(201, (await c.Post("/bank-bookings", new { bankItemId = first, accountCode = "4900", amount = "12.50" })).Code);
        var closed = await c.Post("/fiscal-years/2025/close"); // the balance on the switched-off account is closed too
        Assert.True(closed.Code == 201, closed.Body?.ToJsonString());
        Assert.Equal("-15.50", closed.S("result"));

        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        foreach (var sql in new[] { "update account set type='asset' where code='4910'", "update account set code='4911' where code='4910'", "update account set system_role='x' where code='4910'", "delete from account where code='4910'" })
            Assert.Equal("P0001", (await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync(sql))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync("update account set is_active=false where code='1000'"))).SqlState);
    }
}
