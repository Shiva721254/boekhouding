using System.Text.Json.Nodes;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>
/// Kostenplaatsen (migration 016): one ledger, results per project. Expected figures are derived by hand:
///  invoice  10 x 100.00 @21% on ASSIST + 2 x 250.00 @21% on WEB  -> net 1,500.00, VAT 315.00, gross 1,815.00
///           8000 C 1,000.00 [ASSIST], 8000 C 500.00 [WEB], 1810 C 315.00, 1300 D 1,815.00
///  bill     net 40.00 @21% on ASSIST                              -> 4700 D 40.00 [ASSIST], 1820 D 8.40, 1600 C 48.40
///  bill     net 10.00 @21%, no kostenplaats                       -> 4900 D 10.00 [ALG]
///  P&L per kostenplaats: ALG 0 - 10 = -10; ASSIST 1,000 - 40 = 960; WEB 500 - 0 = 500; total 1,450.
/// The VAT return does not depend on kostenplaatsen: 1a 1,500 / 315, 5b 50 / 10.50.
/// </summary>
public class CostCentreTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static async Task<string> NewCostCentre(Client c, string code, string name)
    {
        var r = await c.Post("/cost-centres", new { code, name }, false);
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return r.S("id");
    }

    static async Task<string> Supplier(Client c)
    {
        var r = await c.Post("/suppliers", new { name = "Leverancier Software B.V.", addressLine = "Webweg 1", city = "Utrecht" }, false);
        Assert.Equal(201, r.Code);
        return r.S("id");
    }

    static Task<Res> Bill(Client c, string supplierId, string reference, string net, string account, string? costCentre) =>
        c.Post("/purchase-bills", new
        {
            supplierId, supplierReference = reference, billDate = "2026-03-10", dueDate = "2026-04-09", description = "Abonnement",
            expenseAccountCode = account, vatCode = "NL_HIGH_21", net, costCentre,
        });

    /// <summary>[account code, debit, credit, kostenplaats] per line, sorted.</summary>
    static async Task<List<string>> Lines(Client c, string entryId) =>
        (await c.Get($"/journal-entries/{entryId}")).Body!["lines"]!.AsArray()
            .Select(l => $"{l!["code"]} D{l["debit"]} C{l["credit"]} {l["cost_centre"]?.GetValue<string>() ?? "-"}")
            .OrderBy(x => x, StringComparer.Ordinal).ToList();

    [Fact]
    public async Task Invoices_and_bills_post_results_per_cost_centre_without_changing_vat()
    {
        var c = await Client.NewOwner(f, "kp");
        var list = (await c.Get("/cost-centres")).Body!.AsArray();
        Assert.Single(list);
        Assert.Equal(("ALG", true), (list[0]!["code"]!.GetValue<string>(), list[0]!["is_default"]!.GetValue<bool>()));
        await NewCostCentre(c, "assist", "Shiva Assist"); // code is normalised to upper case
        await NewCostCentre(c, "WEB", "Websites");

        var d = await c.Post("/sales-invoices", new
        {
            customerId = await c.Customer(), invoiceDate = "2026-03-02", supplyDate = "2026-03-01",
            lines = new object[]
            {
                new { description = "Assist-licentie", quantity = "10", unitPrice = "100.00", vatCode = "NL_HIGH_21", costCentre = "ASSIST" },
                new { description = "Website-onderhoud", quantity = "2", unitPrice = "250.00", vatCode = "NL_HIGH_21", costCentre = "WEB" },
            },
        }, false);
        Assert.True(d.Code == 201, d.Body?.ToJsonString());
        var draft = await c.Get($"/sales-invoices/{d.S("id")}");
        Assert.Equal(("ASSIST", "WEB"), (draft.S("lines.0.cost_centre"), draft.S("lines.1.cost_centre")));
        var issued = await c.Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.Equal(200, issued.Code);
        Assert.Equal(
            new List<string> { "1300 D1815.00 C0.00 -", "1810 D0.00 C315.00 -", "8000 D0.00 C1000.00 ASSIST", "8000 D0.00 C500.00 WEB" },
            await Lines(c, issued.S("journalEntryId")));

        var sup = await Supplier(c);
        var b1 = await Bill(c, sup, "INV-1", "40.00", "4700", "ASSIST");
        Assert.True(b1.Code == 201, b1.Body?.ToJsonString());
        Assert.Equal(new List<string> { "1600 D0.00 C48.40 -", "1820 D8.40 C0.00 -", "4700 D40.00 C0.00 ASSIST" }, await Lines(c, b1.S("journalEntryId")));
        var b2 = await Bill(c, sup, "INV-2", "10.00", "4900", null);
        Assert.Contains("4900 D10.00 C0.00 ALG", await Lines(c, b2.S("journalEntryId")));
        Assert.Equal("ALG", (await c.Get("/purchase-bills")).Body!.AsArray().First(x => x!["supplier_reference"]!.GetValue<string>() == "INV-2")!["cost_centre"]!.GetValue<string>());

        var by = await c.Get("/reports/profit-and-loss-by-cost-centre?from=2026-01-01&to=2026-12-31");
        Assert.Equal(200, by.Code);
        var rows = by.Body!["rows"]!.AsArray().Select(r => $"{r!["code"]} {r["revenue"]} {r["expenses"]} {r["result"]}").ToList();
        Assert.Equal(new List<string> { "ALG 0.00 10.00 -10.00", "ASSIST 1000.00 40.00 960.00", "WEB 500.00 0.00 500.00" }, rows);
        var total = await c.Get("/reports/profit-and-loss?from=2026-01-01&to=2026-12-31");
        Assert.Equal(("1450.00", "1450.00"), (by.S("result"), total.S("result")));
        var assist = await c.Get("/reports/profit-and-loss?from=2026-01-01&to=2026-12-31&costCentre=assist");
        Assert.Equal(("ASSIST", "1000.00", "40.00", "960.00"), (assist.S("costCentre"), assist.S("revenue"), assist.S("expenses"), assist.S("result")));
        Assert.Equal(404, (await c.Get("/reports/profit-and-loss?from=2026-01-01&to=2026-12-31&costCentre=NOPE")).Code);

        // General ledger and accountant export carry the kostenplaats on result lines, empty on balance-sheet lines.
        var gl = (await c.Get("/reports/general-ledger?from=2026-01-01&to=2026-12-31&account=8000")).Body!["lines"]!.AsArray()
            .Select(l => $"{l!["credit"]} {l["cost_centre"]} {l["cost_centre_name"]}").OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(new List<string> { "1000.00 ASSIST Shiva Assist", "500.00 WEB Websites" }, gl);
        var exp = await c.Post("/exports", new { from = "2026-01-01", to = "2026-12-31" }, false);
        Assert.Equal(200, exp.Code);
        Assert.Equal("accountant-export-v4", exp.S("manifest.schemaVersion"));
        var csv = exp.Path("files")!["grootboek.csv"]!.GetValue<string>().Trim().Split("\r\n");
        Assert.Equal("boekingsnr;datum;omschrijving;bron;rekening;rekeningnaam;debet;credit;regelomschrijving;kostenplaats;kostenplaatsnaam;rgs", csv[0]);
        var cells = csv.Skip(1).Select(l => l.Split(';')).ToList();
        Assert.Equal(new List<string> { "8000 1000.00 ASSIST Shiva Assist", "8000 500.00 WEB Websites" },
            cells.Where(x => x[4] == "8000").Select(x => $"{x[4]} {x[7]} {x[9]} {x[10]}").OrderBy(x => x, StringComparer.Ordinal).ToList());
        Assert.All(cells.Where(x => x[4] is "1300" or "1600" or "1810" or "1820"), x => Assert.Equal(("", ""), (x[9], x[10])));
        Assert.Contains(cells, x => x[4] == "4900" && x[9] == "ALG");
        Assert.Equal(
            new[] { "kostenplaats;naam;opbrengsten;kosten;resultaat", "ALG;Algemeen;0.00;10.00;-10.00", "ASSIST;Shiva Assist;1000.00;40.00;960.00", "WEB;Websites;500.00;0.00;500.00" },
            exp.Path("files")!["kostenplaatsen.csv"]!.GetValue<string>().Trim().Split("\r\n"));

        var vat = (await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31")).Body!.ToJsonString();
        Assert.Contains("1500", vat);
        Assert.Contains("315", vat);
        Assert.True((await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Path("balanced")!.GetValue<bool>());
    }

    [Fact]
    public async Task Credit_note_mirrors_the_cost_centres_of_the_original()
    {
        var c = await Client.NewOwner(f, "kpcn");
        await NewCostCentre(c, "RESCUE", "Shiva Rescue OS");
        var d = await c.Post("/sales-invoices", new
        {
            customerId = await c.Customer(), invoiceDate = "2026-03-02", supplyDate = "2026-03-01",
            lines = new[] { new { description = "Rescue-stick", quantity = "1", unitPrice = "200.00", vatCode = "NL_HIGH_21", costCentre = "RESCUE" } },
        }, false);
        await c.Post($"/sales-invoices/{d.S("id")}/issue");
        var cn = await c.Post($"/sales-invoices/{d.S("id")}/credit", new { date = "2026-03-05", reason = "Retour" });
        Assert.True(cn.Code == 200, cn.Body?.ToJsonString());
        Assert.Contains("8000 D200.00 C0.00 RESCUE", await Lines(c, cn.S("journalEntryId")));
        var by = await c.Get("/reports/profit-and-loss-by-cost-centre?from=2026-01-01&to=2026-12-31");
        Assert.Equal("0.00", by.Body!["rows"]!.AsArray().First(r => r!["code"]?.GetValue<string>() == "RESCUE")!["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cost_centre_rules_are_enforced()
    {
        var c = await Client.NewOwner(f, "kprule");
        var web = await NewCostCentre(c, "WEB", "Websites");
        Assert.Equal(409, (await c.Post("/cost-centres", new { code = "web", name = "Dubbel" }, false)).Code);
        Assert.Equal(422, (await c.Post("/cost-centres", new { code = "Te lange code 123", name = "x" }, false)).Code);
        Assert.Equal(422, (await c.Post("/cost-centres", new { code = "OK", name = " " }, false)).Code);

        // Inactive or unknown kostenplaatsen cannot be chosen on new documents.
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/cost-centres/{web}", new { isActive = false })).Code);
        var sup = await Supplier(c);
        Assert.Equal(422, (await Bill(c, sup, "X-1", "10.00", "4700", "WEB")).Code);
        Assert.Equal(422, (await Bill(c, sup, "X-2", "10.00", "4700", "ONBEKEND")).Code);

        // The default cannot be deactivated; making another one default first allows it.
        var alg = (await c.Get("/cost-centres")).Body!.AsArray().First(x => x!["code"]!.GetValue<string>() == "ALG")!["id"]!.GetValue<string>();
        Assert.Equal(409, (await c.Send(HttpMethod.Patch, $"/cost-centres/{alg}", new { isActive = false })).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/cost-centres/{web}", new { isActive = true, makeDefault = true })).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/cost-centres/{alg}", new { isActive = false })).Code);
        var b = await Bill(c, sup, "X-3", "10.00", "4700", null);
        Assert.Contains("4700 D10.00 C0.00 WEB", await Lines(c, b.S("journalEntryId")));

        // Another workspace's kostenplaats is unknown here.
        var other = await Client.NewOwner(f, "kpother");
        await NewCostCentre(other, "GEHEIM", "Ander bedrijf");
        Assert.Equal(422, (await Bill(c, sup, "X-4", "10.00", "4700", "GEHEIM")).Code);

        // A workspace the user is not a member of answers 404.
        Assert.Equal(404, (await c.As(Guid.NewGuid().ToString()).Get("/cost-centres")).Code);
    }

    [Fact]
    public async Task Database_requires_a_cost_centre_on_result_lines_only()
    {
        var c = await Client.NewOwner(f, "kpdb");
        await c.IssuedInvoice(await c.Customer());
        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        async Task Refused(string accountCode, bool withCostCentre)
        {
            await using var tx = await conn.BeginTransactionAsync();
            var p = await Dapper.SqlMapper.ExecuteScalarAsync<Guid>(conn, "select id from fiscal_period where workspace_id=@ws::uuid and start_date='2026-03-01'", new { ws = c.WorkspaceId }, tx);
            var u = await Dapper.SqlMapper.ExecuteScalarAsync<Guid>(conn, "select user_id from membership where workspace_id=@ws::uuid", new { ws = c.WorkspaceId }, tx);
            var a = await Dapper.SqlMapper.ExecuteScalarAsync<Guid>(conn, "select id from account where workspace_id=@ws::uuid and code=@accountCode", new { ws = c.WorkspaceId, accountCode }, tx);
            var e = await Dapper.SqlMapper.ExecuteScalarAsync<Guid>(conn,
                "insert into journal_entry (workspace_id, posting_date, period_id, description, source_type, event_key, actor_id) values (@ws::uuid,'2026-03-05',@p,'hand','manual',@k,@u) returning id",
                new { ws = c.WorkspaceId, p, u, k = Guid.NewGuid().ToString() }, tx);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => Dapper.SqlMapper.ExecuteAsync(conn,
                "insert into journal_line (workspace_id, entry_id, line_no, account_id, debit, cost_centre_id) values (@ws::uuid,@e,1,@a,10, case when @cc then (select default_cost_centre_id from workspace where id=@ws::uuid) end)",
                new { ws = c.WorkspaceId, e, a, cc = withCostCentre }, tx));
            Assert.Equal("P0004", ex.SqlState);
            await tx.RollbackAsync();
        }
        await Refused("4700", withCostCentre: false); // expense without kostenplaats
        await Refused("8000", withCostCentre: false); // revenue without kostenplaats
        await Refused("1000", withCostCentre: true);  // bank with kostenplaats

        var ex2 = await Assert.ThrowsAsync<PostgresException>(() => Dapper.SqlMapper.ExecuteAsync(conn,
            "delete from cost_centre where workspace_id=@ws::uuid", new { ws = c.WorkspaceId }));
        Assert.Contains("append-only", ex2.MessageText);
    }

    /// <summary>
    /// Kostenplaatsen together with partial credit notes (005) and the year-end close (008), which were built on separate branches.
    ///  invoice  10 x 100.00 [ASSIST] + 2 x 250.00 [WEB], credit 1 x 250.00 of line 2 -> credit line on WEB
    ///  revenue 2025: ASSIST 1,000.00, WEB 250.00 -> close: 8000 D 1,000.00 [ASSIST], 8000 D 250.00 [WEB], 0900 C 1,250.00
    ///  reopen mirrors the close, kostenplaatsen included.
    /// </summary>
    [Fact]
    public async Task Partial_credit_and_year_end_close_keep_the_cost_centre()
    {
        var c = await Client.NewOwner(f, "kpye");
        Assert.True((await c.Post("/fiscal-years", new { year = 2025 }, false)).Code is 200 or 201);
        await NewCostCentre(c, "ASSIST", "Shiva Assist");
        await NewCostCentre(c, "WEB", "Websites");
        var d = await c.Post("/sales-invoices", new
        {
            customerId = await c.Customer(), invoiceDate = "2025-11-03", supplyDate = "2025-11-01",
            lines = new object[]
            {
                new { description = "Assist-licentie", quantity = "10", unitPrice = "100.00", vatCode = "NL_HIGH_21", costCentre = "ASSIST" },
                new { description = "Website-onderhoud", quantity = "2", unitPrice = "250.00", vatCode = "NL_HIGH_21", costCentre = "WEB" },
            },
        }, false);
        Assert.True(d.Code == 201, d.Body?.ToJsonString());
        Assert.Equal(200, (await c.Post($"/sales-invoices/{d.S("id")}/issue")).Code);

        var cn = await c.Post($"/sales-invoices/{d.S("id")}/credit", new { date = "2025-11-20", reason = "1 maand niet geleverd", lines = new[] { new { lineNo = 2, quantity = "1" } } });
        Assert.True(cn.Code == 200, cn.Body?.ToJsonString());
        Assert.Equal("WEB", (await c.Get($"/sales-invoices/{cn.S("id")}")).S("lines.0.cost_centre"));
        Assert.Equal(new List<string> { "1300 D0.00 C302.50 -", "1810 D52.50 C0.00 -", "8000 D250.00 C0.00 WEB" }, await Lines(c, cn.S("journalEntryId")));

        var closed = await c.Post("/fiscal-years/2025/close");
        Assert.True(closed.Code == 201, closed.Body?.ToJsonString());
        Assert.Equal(new List<string> { "0900 D0.00 C1250.00 -", "8000 D1000.00 C0.00 ASSIST", "8000 D250.00 C0.00 WEB" }, await Lines(c, closed.S("journalEntryId")));
        // The closing entry is not a result: the report per kostenplaats still shows the year's figures.
        var byCc = (await c.Get("/reports/profit-and-loss-by-cost-centre?from=2025-01-01&to=2025-12-31")).Body!.ToJsonString();
        Assert.Contains("1000.00", byCc);
        Assert.Contains("250.00", byCc);

        var reopened = await c.Post("/fiscal-years/2025/reopen", new { reason = "Correctie kostenplaats" }, false);
        Assert.True(reopened.Code == 200, reopened.Body?.ToJsonString());
        Assert.Equal(new List<string> { "0900 D1250.00 C0.00 -", "8000 D0.00 C1000.00 ASSIST", "8000 D0.00 C250.00 WEB" }, await Lines(c, reopened.S("reversalEntryId")));
    }
}
