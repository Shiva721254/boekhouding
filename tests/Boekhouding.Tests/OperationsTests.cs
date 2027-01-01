using System.Diagnostics;
using System.Security.Cryptography;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Migrations on existing data, and backup + restore with reconciliation afterwards.</summary>
public class OperationsTests
{
    [Fact]
    public async Task Migration_upgrades_a_database_that_already_holds_data()
    {
        await TestDb.ResetSchema();
        var db = TestDb.Open();
        Assert.Equal(["001_core.sql"], await db.MigrateAsync(upTo: "001_core.sql"));
        // The rows a signup wrote under schema 001, written as SQL so they do not depend on today's signup code.
        Guid ws;
        await using (var c = await db.OpenAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var user = await c.QuerySingleAsync<Guid>("insert into app_user (email, display_name, password_hash) values ('oud@voorbeeld.test','Oud',@pw) returning id",
                new { pw = Identity.HashPassword(Client.Password) }, tx);
            ws = await c.QuerySingleAsync<Guid>(
                "insert into workspace (name, legal_name, address_line, postal_code, city, kvk_number, vat_number) values ('Oud','Oud','Weg 1','1000 AA','Delft','11112222','NL000011112B01') returning id", transaction: tx);
            await c.ExecuteAsync("insert into membership (workspace_id, user_id, role) values (@ws,@user,'owner')", new { ws, user }, tx);
            foreach (var a in Ledger.DefaultChart.Where(a => a.Code is not ("1830" or "4990" or "0200" or "0290" or "4800" or "1815"))) // came with migrations 019, 030, 036 and 042
                await c.ExecuteAsync("insert into account (workspace_id, code, name, type, system_role) values (@ws,@Code,@Name,@Type,@Role)", new { ws, a.Code, a.Name, a.Type, a.Role }, tx);
            await c.ExecuteAsync("insert into account (workspace_id, code, name, type) values (@ws,'4990','Eigen rekening','expense')", new { ws }, tx);
            await Ledger.CreateFiscalYear(c, tx, ws, 2026);
            await c.ExecuteAsync("insert into number_series (workspace_id, kind, prefix) values (@ws,'sales','2026-')", new { ws }, tx);
            await c.ExecuteAsync("insert into party (workspace_id, kind, name, address_line, city) values (@ws,'customer','Oude Klant','Weg 1','Delft')", new { ws }, tx);
            await tx.CommitAsync();
        }
        Assert.Equal(["002_payment_terms.sql", "003_idempotency_exact_replay.sql", "004_bill_payment.sql", "005_partial_credit.sql", "006_refund.sql", "007_opening_items.sql", "008_year_end_close.sql", "009_mfa.sql", "010_login_throttle.sql", "011_row_level_security.sql", "012_background_jobs.sql", "013_retention.sql", "014_invitations.sql", "015_password_reset.sql", "016_cost_centres.sql", "017_invitation_token_policy.sql", "018_workspace_logo.sql", "019_bank_booking.sql", "020_ledger_accounts.sql", "021_invoice_email.sql", "022_payment_reminder.sql", "023_invoice_email_login_failure.sql", "024_quote.sql", "025_quote_to_invoice.sql", "026_quote_email.sql", "027_reverse_bill.sql", "028_recurring_invoice.sql", "029_product.sql", "030_vat_return.sql", "031_vat_correction.sql", "032_bill_supply_date.sql", "033_small_business_scheme.sql", "034_rent_ten_years.sql", "035_result_to_equity.sql", "036_fixed_asset.sql", "037_turnover_account.sql", "038_account_rgs_code.sql", "039_rent_seven_years.sql", "040_bill_retention.sql", "041_opening_asset.sql", "042_cash_basis.sql", "043_party_erasure.sql"], await db.MigrateAsync());
        Assert.Empty(await db.MigrateAsync()); // idempotent
        await using (var c = await TestDb.OpenAdmin().OpenAsync())
        {
            Assert.Equal(30, await c.ExecuteScalarAsync<int>("select payment_terms_days from party where workspace_id=@ws", new { ws }));
            Assert.Equal(["0200", "0290", "4800"], await c.QueryAsync<string>("select code from account where workspace_id=@ws and system_role in ('fixed_assets','accumulated_depreciation','depreciation') order by code", new { ws }));
            Assert.Equal("vat_settlement", await c.ExecuteScalarAsync<string>("select system_role from account where workspace_id=@ws and code='1830'", new { ws }));
            Assert.Equal("vat_deferred", await c.ExecuteScalarAsync<string>("select system_role from account where workspace_id=@ws and code='1815'", new { ws }));
            Assert.Empty(await c.QueryAsync<string>("select code from account where workspace_id=@ws and retention_years=10", new { ws }));
            // 030 leaves an own account 4990 alone and takes the next free number.
            Assert.Equal("4991", await c.ExecuteScalarAsync<string>("select code from account where workspace_id=@ws and system_role='vat_rounding'", new { ws }));
            Assert.True(await c.ExecuteScalarAsync<bool>("select relforcerowsecurity from pg_class where oid='account'::regclass")); // lifted for the insert only
        }
        await using var f = new AppFactory();
        var client = await Client.Login(f, "oud@voorbeeld.test", ws.ToString());
        var cust = (await client.Get("/customers")).S("0.id");
        var inv = await client.IssuedInvoice(cust);
        Assert.Equal("2026-04-01", (await client.Get($"/sales-invoices/{inv.Id}")).S("due_date"));
        // 016 gave the existing workspace a default kostenplaats ALG, used by the first invoice after the upgrade.
        Assert.Equal(("ALG", true), ((await client.Get("/cost-centres")).S("0.code"), (await client.Get("/cost-centres")).Path("0.is_default")!.GetValue<bool>()));
        var revenueLine = (await client.Get($"/journal-entries/{inv.EntryId}")).Body!["lines"]!.AsArray().First(l => l!["code"]!.GetValue<string>() == "8000")!;
        Assert.Equal("ALG", revenueLine["cost_centre"]!.GetValue<string>());
    }

    [Fact]
    public async Task Backup_and_restore_reproduce_every_report_and_document_hash()
    {
        await TestDb.ResetSchema();
        await using var f = new AppFactory();
        var c = await Client.NewOwner(f, "backup");
        var inv = await c.IssuedInvoice(await c.Customer());
        var item = (await c.Receipt("484,00"))["id"]!.GetValue<string>();
        var a = await c.Post("/bank-allocations", new { bankItemId = item, allocations = new[] { new { invoiceId = inv.Id, amount = "484.00" } } });
        await c.Post($"/bank-allocations/{a.S("allocationIds.0")}/reverse", new { reason = "test", date = "2026-03-20" });
        await c.Get($"/sales-invoices/{inv.Id}/pdf");

        async Task<string> Snapshot(Client cl) => string.Join("\n",
            (await cl.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!.ToJsonString(),
            (await cl.Get("/reports/vat?from=2026-03-01&to=2026-03-31")).Body!.ToJsonString(),
            (await cl.Get("/reports/receivables-ageing?asOf=2026-03-31")).Body!.ToJsonString(),
            (await cl.Get("/reports/balance-sheet?asOf=2026-12-31")).Body!.ToJsonString(),
            (await cl.Get($"/sales-invoices/{inv.Id}?asOf=2026-03-31")).Body!.ToJsonString(),
            (await cl.Get("/audit-events")).Body!.AsArray().Count.ToString(),
            (await cl.Get($"/sales-invoices/{inv.Id}/pdf")).Header("X-Content-Sha256"));
        var before = await Snapshot(c);

        // pg_dump (custom format) and pg_restore into an isolated database.
        // As in deploy/backup.sh: dump and restore as the superuser, which sees every workspace. The app's own login
        // cannot dump: without BYPASSRLS, pg_dump refuses tables with row-level security.
        var b = new NpgsqlConnectionStringBuilder(TestDb.AdminConnString);
        var dump = Path.Combine(Path.GetTempPath(), "boekhouding-backup-test.dump");
        Run("pg_dump", $"-h {b.Host} -p {b.Port} -U {b.Username} -Fc -f {dump} {b.Database}", b.Password);
        await using (var admin = new NpgsqlConnection(TestDb.AdminConnString))
        {
            await admin.OpenAsync();
            await admin.ExecuteAsync("drop database if exists boekhouding_restore with (force)");
            await admin.ExecuteAsync("create database boekhouding_restore");
        }
        Run("pg_restore", $"-h {b.Host} -p {b.Port} -U {b.Username} -d boekhouding_restore {dump}", b.Password);

        var restored = new NpgsqlConnectionStringBuilder(TestDb.ConnString) { Database = "boekhouding_restore" }.ConnectionString;
        await using var rf = new AppFactory(restored);
        var rc = await Client.Login(rf, "eigenaar-backup@voorbeeld.test", c.WorkspaceId);
        var after = await Snapshot(rc);
        Assert.Equal(before, after);
        Assert.Equal("1210.00", (await rc.Get($"/sales-invoices/{inv.Id}")).S("outstanding"));

        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(TestDb.AdminConnString) { Database = "boekhouding_restore" }.ConnectionString);
        await conn.OpenAsync();
        foreach (var d in await conn.QueryAsync<(string Sha, byte[] Content)>("select sha256, content from document"))
            Assert.Equal(d.Sha, Convert.ToHexStringLower(SHA256.HashData(d.Content)));
        var e = await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync("delete from journal_line"));
        Assert.Contains("append-only", e.MessageText);
    }

    static void Run(string exe, string args, string? password)
    {
        var psi = new ProcessStartInfo(exe, args) { RedirectStandardError = true, RedirectStandardOutput = true };
        if (password != null) psi.Environment["PGPASSWORD"] = password;
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"{exe} failed: {err}");
    }
}
