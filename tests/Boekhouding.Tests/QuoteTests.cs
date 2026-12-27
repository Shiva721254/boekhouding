using System.Text;
using System.Text.Json.Nodes;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Quotes (offertes), checked against tests/fixtures/quote.expected.json.</summary>
public class QuoteTests : IAsyncLifetime
{
    static readonly JsonNode X = Fixture.Quote;
    AppFactory f = null!;
    Db admin = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); admin = TestDb.OpenAdmin(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static Dictionary<string, object?> Input(string customerId, string? validUntil = null, string? date = null) => new()
    {
        ["customerId"] = customerId, ["quoteDate"] = date ?? X["input"]!["quoteDate"]!.GetValue<string>(), ["validUntil"] = validUntil, ["lines"] = X["input"]!["lines"],
    };
    static Dictionary<string, string> Match(int version) => new() { ["If-Match"] = $"\"{version}\"", ["Idempotency-Key"] = $"t-{Guid.NewGuid()}" };
    static Task<Res> Finalize(Client c, string id, int version = 1) => c.Send(HttpMethod.Post, $"/quotes/{id}/finalize", new { }, Match(version));

    async Task<string> New(Client c, string customer)
    {
        var r = await c.Post("/quotes", Input(customer), false);
        Assert.True(r.Code == 201, r.Body?.ToJsonString());
        return r.S("id");
    }

    [Fact]
    public async Task A_quote_is_calculated_numbered_and_books_nothing()
    {
        var c = await Client.NewOwner(f, "quote");
        var customer = await c.Customer();
        const string trial = "/reports/trial-balance?from=2026-01-01&to=2026-12-31";
        var before = (await c.Get(trial)).Body!.ToJsonString();

        var id = await New(c, customer);
        var draft = await c.Get($"/quotes/{id}");
        Assert.Equal(("concept", X["defaultValidUntil"]!.GetValue<string>()), (draft.S("display_status"), draft.S("valid_until")));
        foreach (var t in new[] { "net", "vat", "gross" }) Assert.Equal(X["totals"]![t]!.GetValue<string>(), draft.S($"{t}_total"));
        Assert.Equal(404, (await c.Get($"/quotes/{id}/pdf")).Code);

        var final = await Finalize(c, id);
        Assert.True(final.Code == 200, final.Body?.ToJsonString());
        Assert.Equal(X["numbers"]![0]!.GetValue<string>(), final.S("number"));
        Assert.Equal(X["numbers"]![1]!.GetValue<string>(), (await Finalize(c, await New(c, customer))).S("number"));
        // 2026-05-01 or later in the calendar: the quote has expired. Both are correct names for a final quote.
        Assert.Equal(string.CompareOrdinal(X["defaultValidUntil"]!.GetValue<string>(), Sales.Today()) < 0 ? "verlopen" : "definitief", (await c.Get($"/quotes/{id}")).S("display_status"));

        Assert.Equal(before, (await c.Get(trial)).Body!.ToJsonString());
        Assert.EndsWith("0001", (await c.IssuedInvoice(customer)).Number);
    }

    [Fact]
    public async Task The_pdf_keeps_what_the_customer_received()
    {
        var c = await Client.NewOwner(f, "quotepdf");
        var customer = await c.Customer();
        var id = await New(c, customer);
        await Finalize(c, id);
        var pdf = await c.Get($"/quotes/{id}/pdf");
        Assert.Equal(200, pdf.Code);
        var text = Encoding.Latin1.GetString(pdf.Raw);
        foreach (var t in X["pdfContains"]!.AsArray()) Assert.Contains(t!.GetValue<string>().Replace("\u20ac", "\\200"), text);
        foreach (var t in X["pdfNeverContains"]!.AsArray()) Assert.DoesNotContain(t!.GetValue<string>(), text);

        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/customers/{customer}", new { name = "Nieuwe Naam B.V." })).Code);
        Assert.Equal(pdf.Raw, (await c.Get($"/quotes/{id}/pdf")).Raw);
        Assert.Equal("Klant Testbedrijf B.V.", (await c.Get($"/quotes/{id}")).S("customer_name"));
    }

    [Fact]
    public async Task Only_a_draft_can_change_and_only_the_version_the_user_saw()
    {
        var c = await Client.NewOwner(f, "quoteedit");
        var customer = await c.Customer();
        var id = await New(c, customer);
        Assert.Equal(200, (await c.Send(HttpMethod.Put, $"/quotes/{id}", Input(customer, "2026-06-30"), Match(1))).Code);
        Assert.Equal("STALE_VERSION", (await c.Send(HttpMethod.Put, $"/quotes/{id}", Input(customer), Match(1))).S("code"));
        Assert.Equal("STALE_VERSION", (await Finalize(c, id, 1)).S("code"));
        Assert.Equal(422, (await c.Send(HttpMethod.Put, $"/quotes/{id}", Input(customer, "2026-03-31"), Match(2))).Code);
        Assert.Equal("2026-06-30", (await c.Get($"/quotes/{id}")).S("valid_until"));

        Assert.Equal(200, (await Finalize(c, id, 2)).Code);
        Assert.Equal("IMMUTABLE", (await c.Send(HttpMethod.Put, $"/quotes/{id}", Input(customer), Match(3))).S("code"));
        Assert.Equal("IMMUTABLE", (await c.Send(HttpMethod.Delete, $"/quotes/{id}", headers: Match(3))).S("code"));
        await using (var cn = await admin.OpenAsync())
            foreach (var sql in new[] { "update quote set gross_total=1", "delete from quote", "update quote_line set net=1", "delete from quote_line" })
                Assert.Equal("P0001", (await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync(sql))).SqlState);

        var draft = await New(c, customer);
        Assert.Equal(200, (await c.Send(HttpMethod.Delete, $"/quotes/{draft}", headers: Match(1))).Code);
        Assert.Equal(404, (await c.Get($"/quotes/{draft}")).Code);
    }

    static Task<Res> Do(Client c, string id, string action, int version) => c.Send(HttpMethod.Post, $"/quotes/{id}/{action}", new { }, Match(version));

    [Fact]
    public async Task An_accepted_quote_becomes_one_draft_invoice()
    {
        var c = await Client.NewOwner(f, "quoteinv");
        var customer = await c.Customer();
        const string trial = "/reports/trial-balance?from=2026-01-01&to=2030-12-31";
        var before = (await c.Get(trial)).Body!.ToJsonString();
        var id = await New(c, customer);
        Assert.Equal("QUOTE_NOT_FINAL", (await Do(c, id, "accept", 1)).S("code"));
        await Finalize(c, id);
        Assert.Equal("QUOTE_NOT_ACCEPTED", (await Do(c, id, "invoice", 2)).S("code"));
        // Declined by mistake: the answer can be corrected.
        Assert.Equal(200, (await Do(c, id, "decline", 2)).Code);
        Assert.Equal("afgewezen", (await c.Get($"/quotes/{id}")).S("display_status"));
        Assert.Equal("QUOTE_NOT_ACCEPTED", (await Do(c, id, "invoice", 3)).S("code"));
        Assert.Equal("STALE_VERSION", (await Do(c, id, "accept", 2)).S("code"));
        Assert.Equal(200, (await Do(c, id, "accept", 3)).Code);
        Assert.Equal("geaccepteerd", (await c.Get($"/quotes/{id}")).S("display_status"));

        var headers = Match(4);
        var first = await c.Send(HttpMethod.Post, $"/quotes/{id}/invoice", new { }, headers);
        Assert.True(first.Code == 201, first.Body?.ToJsonString());
        var invoice = first.S("invoiceId");
        Assert.Equal(invoice, (await c.Send(HttpMethod.Post, $"/quotes/{id}/invoice", new { }, headers)).S("invoiceId"));
        Assert.Equal("QUOTE_INVOICED", (await Do(c, id, "invoice", 5)).S("code"));
        Assert.Equal("QUOTE_INVOICED", (await Do(c, id, "decline", 5)).S("code"));

        var draft = await c.Get($"/sales-invoices/{invoice}");
        Assert.Equal(("draft", Sales.Today()), (draft.S("status"), draft.S("invoice_date")));
        Assert.Equal(DateOnly.Parse(Sales.Today()).AddDays(X["invoice"]!["paymentTermsDays"]!.GetValue<int>()).ToString("yyyy-MM-dd"), draft.S("due_date"));
        foreach (var t in new[] { "net", "vat", "gross" }) Assert.Equal(X["totals"]![t]!.GetValue<string>(), draft.S($"{t}_total"));
        Assert.Equal(["Website bouwen", "Handboek"], draft.Body!["lines"]!.AsArray().Select(l => l!["description"]!.GetValue<string>()));
        Assert.Equal(X["numbers"]![0]!.GetValue<string>(), draft.Body!["quote"]!["number"]!.GetValue<string>());
        Assert.Equal(before, (await c.Get(trial)).Body!.ToJsonString());

        // The link cannot be removed while the draft exists; deleting the draft frees the quote.
        await using (var cn = await admin.OpenAsync())
            Assert.Equal("P0001", (await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync("update quote set invoice_id=null"))).SqlState);
        Assert.Equal(200, (await c.Send(HttpMethod.Delete, $"/sales-invoices/{invoice}", headers: Match(1))).Code);
        Assert.Null((await c.Get($"/quotes/{id}")).Body!["invoice_id"]);
        var second = (await Do(c, id, "invoice", 5)).S("invoiceId");
        Assert.Equal(200, (await c.Post($"/sales-invoices/{second}/issue")).Code);
        Assert.EndsWith("0001", (await c.Get($"/quotes/{id}")).S("invoice_number"));
        Assert.NotEqual(before, (await c.Get(trial)).Body!.ToJsonString());
    }

    [Fact]
    public async Task Two_users_cannot_make_two_invoices_from_one_quote()
    {
        var c = await Client.NewOwner(f, "quoterace");
        var id = await New(c, await c.Customer());
        await Finalize(c, id);
        await Do(c, id, "accept", 2);
        var codes = (await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Do(c, id, "invoice", 3)))).Select(r => r.Code).Order();
        Assert.Equal([201, 409, 409, 409, 409], codes);
        Assert.Single((await c.Get("/sales-invoices")).Body!.AsArray());
    }

    [Fact]
    public async Task Retention_keeps_a_quote_as_long_as_its_invoice()
    {
        var c = await Client.NewOwner(f, "quotekeep");
        var id = await New(c, await c.Customer());
        await Finalize(c, id);
        await Do(c, id, "accept", 2);
        var invoice = (await Do(c, id, "invoice", 3)).S("invoiceId");
        Assert.Equal(200, (await c.Post($"/sales-invoices/{invoice}/issue")).Code);
        var year = DateOnly.Parse(Sales.Today()).Year;
        async Task<int> After(int y)
        {
            await Jobs.RunOnce(TestDb.Open(), Jobs.Retention, new JobOptions(), default, new DateOnly(y, 1, 1));
            await using var cn = await admin.OpenAsync();
            return await cn.ExecuteScalarAsync<int>("select count(*)::int from quote");
        }
        // Pretend the quote is from 2016, so only the invoice keeps it.
        await using (var cn = await admin.OpenAsync())
            await cn.ExecuteAsync("alter table quote disable trigger user; update quote set quote_date='2016-01-01'; alter table quote enable trigger user");
        // It is not paid and its year is not closed, so the job may never erase the invoice itself.
        Assert.Equal(1, await After(year + 8));
        await using (var cn = await admin.OpenAsync())
            await cn.ExecuteAsync("alter table sales_invoice disable trigger user; update sales_invoice set erased_at=now(); alter table sales_invoice enable trigger user");
        Assert.Equal(0, await After(year + 8));
    }

    [Fact]
    public async Task Refuses_other_businesses_viewers_and_blocked_vat()
    {
        var c = await Client.NewOwner(f, "quoteown");
        var customer = await c.Customer();
        var id = await New(c, customer);
        var other = await Client.NewOwner(f, "quoteother");
        Assert.Equal(404, (await other.Get($"/quotes/{id}")).Code);
        Assert.Equal(404, (await other.Post("/quotes", Input(customer), false)).Code);
        Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-quoteother@voorbeeld.test", role = "viewer" }, false)).Code);
        var viewer = other.As(c.WorkspaceId);
        Assert.Equal(200, (await viewer.Get($"/quotes/{id}")).Code);
        Assert.Equal(403, (await viewer.Post("/quotes", Input(customer), false)).Code);
        Assert.Equal(403, (await Finalize(viewer, id)).Code);
        foreach (var action in new[] { "accept", "decline", "invoice" })
        {
            Assert.Equal(403, (await Do(viewer, id, action, 1)).Code);
            Assert.Equal(404, (await Do(other, id, action, 1)).Code);
        }

        var blocked = Input(customer);
        blocked["lines"] = new[] { new { description = "x", quantity = "1", unitPrice = "1.00", vatCode = "KOR" } };
        Assert.Equal("VAT_TREATMENT_BLOCKED", (await c.Post("/quotes", blocked, false)).S("code"));
    }

    [Fact]
    public async Task Retention_removes_a_quote_and_then_its_unused_customer_after_seven_years()
    {
        var c = await Client.NewOwner(f, "quoteret");
        var customer = await c.Customer();
        var id = await New(c, customer);
        await Finalize(c, id);
        // The customer itself is old enough; only the quote keeps it.
        await using (var cn = await admin.OpenAsync())
            await cn.ExecuteAsync("update party set created_at='2020-01-01'; alter table audit_event disable trigger user; update audit_event set created_at='2020-01-01'; alter table audit_event enable trigger user");
        var root = TestDb.Open();
        async Task<(int Quotes, bool Erased)> After(string day)
        {
            await Jobs.RunOnce(root, Jobs.Retention, new JobOptions(), default, DateOnly.Parse(day));
            await using var cn = await admin.OpenAsync();
            return (await cn.ExecuteScalarAsync<int>("select count(*)::int from quote"), await cn.ExecuteScalarAsync<bool>("select erased_at is not null from party where id=@customer::uuid", new { customer }));
        }
        Assert.Equal((1, false), await After(X["retention"]!["keptOn"]!.GetValue<string>()));
        Assert.Equal((0, true), await After(X["retention"]!["erasedOn"]!.GetValue<string>()));
        await using var c2 = await admin.OpenAsync();
        Assert.Equal(0, await c2.ExecuteScalarAsync<int>("select count(*)::int from audit_event where target_id=@id::uuid and data <> '{\"erased\":true}'::jsonb", new { id }));
    }
}
