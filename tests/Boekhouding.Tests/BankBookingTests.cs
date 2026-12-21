using System.Text.Json.Nodes;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Bank lines without an invoice or bill, checked against tests/fixtures/bank-booking.expected.json.</summary>
public class BankBookingTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.BankBooking;
    static string F(string path) => Fixture.S(path, X);
    static List<string[]> L(string name) => Fixture.Lines(name, X);

    static async Task<JsonNode> Item(Client c, string reference) =>
        (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == reference)!;
    static string Id(JsonNode n) => n["id"]!.GetValue<string>();
    static async Task<string> ImportRow(Client c, string row)
    {
        var reference = row.Split(';')[^1];
        Assert.Equal(200, (await c.Import(Client.Csv(row), $"{reference}.csv")).Commit!.Code);
        return Id(await Item(c, reference));
    }
    static async Task AssertBalances(Client c, JsonNode expected)
    {
        foreach (var (code, value) in expected.AsObject())
            Assert.Equal((code, value!.GetValue<string>()), (code, await c.BalanceOf(code, "2026-03-31")));
    }

    [Fact]
    public async Task Bookings_follow_the_fixture_and_leave_vat_untouched()
    {
        var c = await Client.NewOwner(f);
        await c.IssuedInvoice(await c.Customer(), quantity: F("invoice|quantity"), unitPrice: F("invoice|unitPrice"));
        var items = new Dictionary<string, string>();
        foreach (var (name, row) in X["rows"]!.AsObject()) items[name] = await ImportRow(c, row!.GetValue<string>());

        string feeBooking = "", feeEntry = "";
        foreach (var b in X["bookings"]!.AsArray())
        {
            var row = b!["row"]!.GetValue<string>();
            var r = await c.Post("/bank-bookings", new { bankItemId = items[row], accountCode = b["account"]!.GetValue<string>(), amount = b["amount"]!.GetValue<string>() });
            Assert.True(r.Code == 201, r.Body?.ToJsonString());
            Assert.Equal(b["remaining"]!.GetValue<string>(), r.S("remaining"));
            Assert.Equal(L(b["lines"]!.GetValue<string>()), await c.EntryLines(r.S("journalEntryId")));
            if (row == "fee") (feeBooking, feeEntry) = (r.S("bookingId"), r.S("journalEntryId"));
        }
        await AssertBalances(c, X["afterBookings"]!["balances"]!);
        Assert.All((await c.Get("/bank-items")).Body!.AsArray(), i => Assert.Equal("matched", i!["match_state"]!.GetValue<string>()));
        var bs = await c.Get("/reports/balance-sheet?asOf=2026-03-31");
        Assert.Equal((F("afterBookings|balanceSheet20260331|assets"), F("afterBookings|balanceSheet20260331|liabilities"), F("afterBookings|balanceSheet20260331|equityIncludingResult")),
            (bs.S("totals.assets"), bs.S("totals.liabilities"), bs.S("totals.equityIncludingResult")));
        // Paying the VAT does not disturb the VAT overview: it still agrees with 1810/1820.
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        var a = vat.Path("rubrics")!.AsArray().Single()!;
        Assert.Equal(("1a", F("afterBookings|vatMarch1a|base"), F("afterBookings|vatMarch1a|vat")), (a["rubric"]!.GetValue<string>(), a["base"]!.GetValue<string>(), a["vat"]!.GetValue<string>()));
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());

        // Reversal: a mirrored entry, the original stays, the bank row waits on 1090 again.
        Assert.Equal(422, (await c.Post($"/bank-bookings/{feeBooking}/reverse", new { reason = "" })).Code);
        var rev = await c.Post($"/bank-bookings/{feeBooking}/reverse", new { reason = "Verkeerde rekening", date = "2026-03-21" });
        Assert.True(rev.Code == 200, rev.Body?.ToJsonString());
        Assert.Equal(L("feeReversal"), await c.EntryLines(rev.S("reversalEntryId")));
        Assert.Equal(L("fee"), await c.EntryLines(feeEntry));
        await AssertBalances(c, X["afterFeeReversal"]!["balances"]!);
        var fee = await Item(c, "REF-B-FEE");
        Assert.Equal((F("afterFeeReversal|itemState"), "-12.50"), (fee["match_state"]!.GetValue<string>(), fee["amount"]!.GetValue<string>()));
        Assert.Equal("Verkeerde rekening", fee["bookings"]![0]!["reversal_reason"]!.GetValue<string>());
        Assert.Equal("ALREADY_REVERSED", (await c.Post($"/bank-bookings/{feeBooking}/reverse", new { reason = "Nog een keer" })).S("code"));
        var actions = (await c.Get("/audit-events")).Body!.AsArray().Select(x => x!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(6, actions.Count(x => x == "bank_booking.created"));
        Assert.Single(actions, x => x == "bank_booking.reversed");
    }

    [Fact]
    public async Task Refused_accounts_amounts_roles_and_other_workspaces()
    {
        var c = await Client.NewOwner(f, "bb");
        var item = await ImportRow(c, F("rows|fee"));
        Task<Res> Book(string account, string amount = "12.50", string? cc = null) => c.Post("/bank-bookings", new { bankItemId = item, accountCode = account, amount, costCentre = cc });
        foreach (var code in X["refusedAccounts"]!.AsArray().Select(x => x!.GetValue<string>()))
            Assert.Equal((code, 409, "ACCOUNT_NOT_ALLOWED"), (code, (await Book(code)) is var r ? r.Code : 0, r.S("code")));
        // The list the UI offers is exactly what the API accepts.
        var offered = (await c.Get("/accounts")).Body!.AsArray().Where(a => a!["bank_bookable"]!.GetValue<bool>()).Select(a => a!["code"]!.GetValue<string>());
        Assert.Equal(["0510", "1830", "4100", "4500", "4600", "4700", "4900"], offered);

        Assert.Equal(422, (await Book("9999")).Code);
        Assert.Equal(422, (await Book("4900", "0.00")).Code);
        Assert.Equal(422, (await Book("4900", "-1.00")).Code);
        Assert.Equal(422, (await Book("0510", cc: "ALG")).Code);
        Assert.Equal("ALLOCATION_EXCEEDS", (await Book("4900", "12.51")).S("code"));

        var viewer = await Client.NewOwner(f, "bbviewer");
        Assert.Equal(404, (await viewer.Post("/bank-bookings", new { bankItemId = item, accountCode = "4900", amount = "12.50" })).Code);
        Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-bbviewer@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(403, (await viewer.As(c.WorkspaceId).Post("/bank-bookings", new { bankItemId = item, accountCode = "4900", amount = "12.50" })).Code);
        Assert.Equal("12.50", await c.BalanceOf("1090")); // nothing was booked
    }

    [Fact]
    public async Task Competing_bookings_retries_kostenplaats_and_database_guard()
    {
        var c = await Client.NewOwner(f, "bc");
        var item = await ImportRow(c, F("rows|fee"));
        var body = new { bankItemId = item, accountCode = "4900", amount = "12.50", costCentre = "SITE" };
        Assert.Equal(201, (await c.Post("/cost-centres", new { code = "SITE", name = "Website" }, false)).Code);
        var same = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.Post("/bank-bookings", body, "bank-booking-retry-1")));
        Assert.All(same, r => Assert.Equal(201, r.Code));
        var id = Assert.Single(same.Select(r => r.S("bookingId")).Distinct());
        var different = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.Post("/bank-bookings", body)));
        Assert.All(different, r => Assert.Equal("ALLOCATION_EXCEEDS", r.S("code")));

        // The reversal lands on the same kostenplaats, so the project's result returns to zero.
        var rev = await c.Post($"/bank-bookings/{id}/reverse", new { reason = "Verkeerde kostenplaats", date = "2026-03-21" });
        Assert.Equal(200, rev.Code);
        var lines = (await c.Get($"/journal-entries/{rev.S("reversalEntryId")}")).Body!["lines"]!.AsArray();
        Assert.Equal("SITE", lines.Single(l => l!["code"]!.GetValue<string>() == "4900")!["cost_centre"]!.GetValue<string>());

        // After a reversal, competing bookings of the full amount: exactly one wins.
        var race = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.Post("/bank-bookings", body)));
        Assert.Single(race, r => r.Code == 201);

        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        foreach (var sql in new[] { "update bank_booking set amount = 1", "update bank_booking set description = 'x'", "update bank_booking set reversal_reason = 'x' where reversed_at is not null", "delete from bank_booking" })
            Assert.Contains("append-only", (await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync(sql))).MessageText);
    }

    [Fact]
    public async Task Year_can_be_closed_once_the_bank_fee_is_booked()
    {
        var c = await Client.NewOwner(f, "bye", new() { ["fiscalYear"] = 2025 });
        var item = await ImportRow(c, F("yearEnd2025|row"));
        Assert.Equal(F("yearEnd2025|blocker"), (await c.Post("/fiscal-years/2025/close")).S("code"));
        Assert.Equal(201, (await c.Post("/bank-bookings", new { bankItemId = item, accountCode = "4900", amount = "12.50" })).Code);
        var closed = await c.Post("/fiscal-years/2025/close");
        Assert.True(closed.Code == 201, closed.Body?.ToJsonString());
        Assert.Equal(F("yearEnd2025|result"), closed.S("result"));
    }

    [Fact]
    public async Task Retention_erases_booking_texts_after_the_account_s_own_term()
    {
        var c = await Client.NewOwner(f, "bret", new() { ["fiscalYear"] = 2025 });
        Assert.Equal(200, (await c.Post("/accounts/4100/retention", new { years = 10 }, false)).Code);
        var fee = await ImportRow(c, F("retention|standardRow"));
        var rent = await ImportRow(c, F("retention|realEstateRow"));
        Assert.Equal(201, (await c.Post("/bank-bookings", new { bankItemId = fee, accountCode = "4900", amount = "12.50" })).Code);
        Assert.Equal(201, (await c.Post("/bank-bookings", new { bankItemId = rent, accountCode = "4100", amount = "200.00" })).Code);
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);
        var before = (await c.Get("/reports/trial-balance?from=2025-01-01&to=2025-12-31")).Body!.ToJsonString();

        await using var source = new NpgsqlDataSourceBuilder(TestDb.ConnString).Build();
        foreach (var run in X["retention"]!["runs"]!.AsArray())
        {
            var r = await Jobs.RunOnce(new Db(source), Jobs.Retention, new JobOptions(), default, DateOnly.ParseExact(run!["today"]!.GetValue<string>(), "yyyy-MM-dd"));
            Assert.True(r!.Detail.Contains($"bank items {run["bankItems"]},"), $"{run["today"]}: {r.Detail}");
        }
        await using var admin = new NpgsqlConnection(TestDb.AdminConnString);
        await admin.OpenAsync();
        // No text of either line is left in the bookings, the journal or the audit trail; the amounts are.
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>(
            """
            select (select count(*) from bank_booking where description ~ 'zakelijke|Servicekosten')::int
                 + (select count(*) from journal_entry where description ~ 'zakelijke|Servicekosten')::int
                 + (select count(*) from journal_line where description ~ 'zakelijke|Servicekosten')::int
                 + (select count(*) from audit_event where action = 'bank_booking.created' and data <> '{"erased":true}'::jsonb)::int
            """));
        Assert.Equal(before, (await c.Get("/reports/trial-balance?from=2025-01-01&to=2025-12-31")).Body!.ToJsonString());
    }
}
