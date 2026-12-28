using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Own turnover accounts on invoice lines, checked against tests/fixtures/turnover-accounts.expected.json.</summary>
public class TurnoverAccountTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.TurnoverAccounts;
    static string F(string path) => Fixture.S(path, X);
    static string V(JsonNode? n, string key) => n![key]!.GetValue<string>();
    static IEnumerable<string> Sorted(IEnumerable<string[]> lines) => lines.Select(l => string.Join(' ', l)).Order(StringComparer.Ordinal);
    static object Line(string? account) => new { description = "Laptop", quantity = "1", unitPrice = "250.00", vatCode = "NL_HIGH_21", revenueAccount = account };

    static async Task<Client> OwnerWithAccount(AppFactory f, string tag)
    {
        var c = await Client.NewOwner(f, tag);
        var r = await c.Post("/accounts", X["account"]!, false);
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return c;
    }

    static async Task<string> Draft(Client c, object lines, string? customer = null)
    {
        var r = await c.Post("/sales-invoices", new { customerId = customer ?? await c.Customer(), invoiceDate = F("invoice|date"), supplyDate = F("invoice|date"), lines }, false);
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return r.S("id");
    }

    static async Task<string?> AccountOfLine(Client c, string invoice) => (await c.Get($"/sales-invoices/{invoice}")).Path("lines.0.revenue_account")?.GetValue<string>();

    static async Task SwitchOff(Client c, string code)
    {
        var id = V((await c.Get("/accounts")).Body!.AsArray().Single(a => V(a, "code") == code), "id");
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/accounts/{id}", new { isActive = false })).Code);
    }

    [Fact]
    public async Task Turnover_and_its_credit_note_go_to_the_chosen_account_and_the_vat_stays_the_same()
    {
        var c = await OwnerWithAccount(f, "ta");
        var id = await Draft(c, X["invoice"]!["lines"]!);
        var issued = await c.Post($"/sales-invoices/{id}/issue");
        Assert.Equal(Sorted(Fixture.Lines("invoice", X)), Sorted(await c.EntryLines(issued.S("journalEntryId"))));

        await SwitchOff(c, F("account|code")); // a correction still goes to the account the turnover was booked on
        var credit = await c.Post($"/sales-invoices/{id}/credit", new { date = F("credit|date"), reason = "Een laptop retour", lines = new[] { new { lineNo = X["credit"]!["line"]!.GetValue<int>(), quantity = F("credit|quantity") } } });
        Assert.True(credit.Code is 200 or 201, credit.Body?.ToJsonString());
        Assert.Equal(Sorted(Fixture.Lines("credit", X)), Sorted(await c.EntryLines(credit.S("journalEntryId"))));

        var pl = await c.Get("/reports/profit-and-loss?from=2026-03-01&to=2026-03-31");
        Assert.Equal(X["after"]!["revenue"]!.AsObject().Select(a => $"{a.Key} {a.Value}"), pl.Path("rows")!.AsArray().Select(r => $"{V(r, "code")} {V(r, "amount")}"));
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
        Assert.Equal(X["after"]!["vat"]!.AsObject().Select(b => $"{b.Key} {b.Value![0]} {b.Value[1]}"),
            vat.Path("rubrics")!.AsArray().Select(r => $"{V(r, "rubric")} {V(r, "base")} {V(r, "vat")}"));
    }

    [Fact]
    public async Task Choice_travels_along_from_product_to_quote_to_invoice_to_copy()
    {
        var c = await OwnerWithAccount(f, "tatravel");
        var product = await c.Post("/products", new { name = "Laptop", unitPrice = "250.00", vatCode = "NL_HIGH_21", revenueAccount = "8100" }, false);
        Assert.Equal("8100", product.S("revenue_account"));

        var quote = (await c.Post("/quotes", new { customerId = await c.Customer(), quoteDate = Today, lines = new[] { Line("8100") } }, false)).S("id");
        Dictionary<string, string> Version(int v) => new() { ["If-Match"] = $"\"{v}\"", ["Idempotency-Key"] = $"t-{Guid.NewGuid()}" };
        async Task<Res> Step(string step)
        {
            var version = (await c.Get($"/quotes/{quote}")).Path("version")!.GetValue<int>();
            var r = await c.Send(HttpMethod.Post, $"/quotes/{quote}/{step}", new { }, Version(version));
            Assert.True(r.Code is 200 or 201, $"{step}: {r.Body?.ToJsonString()}");
            return r;
        }
        await Step("finalize");
        await Step("accept");
        var invoice = (await Step("invoice")).S("invoiceId");
        Assert.Equal("8100", await AccountOfLine(c, invoice));
        Assert.Equal("8100", await AccountOfLine(c, (await c.Post($"/sales-invoices/{invoice}/copy")).S("id")));

        await SwitchOff(c, "8100"); // a new draft falls back to 8000
        Assert.Null(await AccountOfLine(c, (await c.Post($"/sales-invoices/{invoice}/copy")).S("id")));
    }

    static string Today => DateTime.UtcNow.ToString("yyyy-MM-dd");

    [Fact]
    public async Task Turnover_accounts_are_only_for_invoices_and_invoices_only_for_turnover_accounts()
    {
        var c = await OwnerWithAccount(f, "taref");
        Assert.Equal(201, (await c.Post("/accounts", new { code = "9100", name = "Rentebaten", type = "revenue" }, false)).Code);
        var customer = await c.Customer();
        foreach (var code in new[] { "9100", "4500", "8999" }) // other income, a cost account, unknown
        {
            var body = new { customerId = customer, invoiceDate = F("invoice|date"), supplyDate = F("invoice|date"), lines = new[] { Line(code) } };
            Assert.Equal(422, (await c.Post("/sales-invoices", body, false)).Code);
            Assert.Equal(422, (await c.Post("/products", new { name = "X", unitPrice = "1.00", vatCode = "NL_HIGH_21", revenueAccount = code }, false)).Code);
        }
        // Turnover without an invoice would never reach the VAT overview.
        var item = V(await c.Receipt("121,00"), "id");
        Assert.Equal("ACCOUNT_NOT_ALLOWED", (await c.Post("/bank-bookings", new { bankItemId = item, accountCode = "8100", amount = "121.00" })).S("code"));
        await Draft(c, new[] { Line("8000") }, customer); // the default may be named too
    }
}
