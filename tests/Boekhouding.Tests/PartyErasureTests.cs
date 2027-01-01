using System.Text.Json.Nodes;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Removing a customer or supplier on request, checked against tests/fixtures/party-erasure.expected.json.</summary>
public class PartyErasureTests : IAsyncLifetime
{
    static readonly JsonNode X = Fixture.PartyErasure;
    const string Secret = "Geheim Persoon", Mail = "geheim@klant.test";
    AppFactory f = null!;
    Db admin = null!;
    readonly Db root = TestDb.Open();
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); admin = TestDb.OpenAdmin(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static Dictionary<string, string> Match(int version) => new() { ["If-Match"] = $"\"{version}\"", ["Idempotency-Key"] = $"t-{Guid.NewGuid()}" };
    static readonly object[] Lines = [new { description = $"Advies voor {Secret}", quantity = "1", unitPrice = "100.00", vatCode = "NL_HIGH_21" }];

    static async Task<string> Ok(Task<Res> call)
    {
        var r = await call;
        Assert.True(r.Code is >= 200 and < 300, r.Body?.ToJsonString());
        return r.Body?["id"]?.GetValue<string>() ?? "";
    }

    static Task<string> Party(Client c, string kind) => Ok(c.Post($"/{kind}", new { name = Secret, addressLine = "Stille Weg 1", postalCode = "1000 AA", city = "Assen", email = Mail, kvkNumber = "00000000" }, false));

    static async Task<string> Quote(Client c, string customerId, string? answer, bool final = true, object[]? lines = null)
    {
        var id = await Ok(c.Post("/quotes", new { customerId, quoteDate = Sales.Today(), lines = lines ?? Lines }, false));
        if (final) await Ok(c.Send(HttpMethod.Post, $"/quotes/{id}/finalize", new { }, Match(1)));
        if (answer is not null) await Ok(c.Send(HttpMethod.Post, $"/quotes/{id}/{answer}", new { }, Match(2)));
        return id;
    }

    static Task<string> Draft(Client c, string customerId) =>
        Ok(c.Post("/sales-invoices", new { customerId, invoiceDate = "2026-03-02", supplyDate = "2026-03-01", lines = Lines }, false));

    static async Task Prepare(Client c, string name, string id)
    {
        switch (name)
        {
            case "draft invoice": await Draft(c, id); break;
            case "draft quote": await Quote(c, id, null, final: false); break;
            case "final quote": await Quote(c, id, null); break;
            case "declined quote": await Quote(c, id, "decline"); break;
            case "accepted quote": await Quote(c, id, "accept"); break;
            case "issued invoice": await c.IssuedInvoice(id); break;
            case "supplier with a bill":
                await Ok(c.Post("/purchase-bills", new { supplierId = id, supplierReference = "A-1", billDate = "2026-03-15", dueDate = "2026-04-15", description = "Papier", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net = "100.00" }));
                break;
        }
    }

    async Task<JobResult> RunJob() => (await Jobs.RunOnce(root, Jobs.PartyErasure, new JobOptions()))!;

    async Task<T> Scalar<T>(string sql, object p)
    {
        await using var cn = await admin.OpenAsync();
        return (await cn.ExecuteScalarAsync<T>(sql, p))!;
    }

    /// <summary>Rows in any workspace table that still hold the person's name or e-mail address.</summary>
    async Task<List<string>> Traces(string ws)
    {
        await using var cn = await admin.OpenAsync();
        var found = new List<string>();
        foreach (var t in await cn.QueryAsync<string>("select table_name from information_schema.columns where table_schema='public' and column_name='workspace_id' order by 1"))
            if (await cn.ExecuteScalarAsync<bool>($"select exists(select 1 from {t} x where workspace_id=@ws::uuid and (x::text like @name or x::text like @mail))", new { ws, name = $"%{Secret}%", mail = $"%{Mail}%" })) found.Add(t);
        return found;
    }

    [Fact]
    public async Task Each_case_is_erased_or_kept_as_in_the_fixture()
    {
        foreach (var x in X["cases"]!.AsArray())
        {
            var name = x!["case"]!.GetValue<string>();
            var kind = name.Contains("supplier") ? "suppliers" : "customers";
            var c = await Client.NewOwner(f, $"erase-{name.Replace(' ', '-')}");
            var id = await Party(c, kind);
            await Prepare(c, name, id);
            const string trial = "/reports/trial-balance?from=2026-01-01&to=2026-12-31";
            var before = (await c.Get(trial)).Body!.ToJsonString();

            var r = await c.Post($"/{kind}/{id}/erase", new { }, false);
            var erased = x["erased"]!.GetValue<bool>();
            Assert.True(r.Code == (erased ? 202 : 409), $"{name}: {r.Code} {r.Body?.ToJsonString()}");
            if (!erased) Assert.Equal(x["code"]!.GetValue<string>(), r.S("code"));
            Assert.Equal(erased ? 1 : 0, (await RunJob()).Processed);

            var p = (await c.Get($"/{kind}")).Body!.AsArray().Single()!;
            Assert.Equal(erased ? X["erasedName"]!.GetValue<string>() : Secret, p["name"]!.GetValue<string>());
            Assert.Equal(before, (await c.Get(trial)).Body!.ToJsonString());
            if (!erased) continue;
            Assert.Empty(await Traces(c.WorkspaceId));
            foreach (var field in new[] { "address_line", "postal_code", "city", "email", "kvk_number", "vat_number" }) Assert.Equal("", p[field]!.GetValue<string>());
            Assert.Equal($"{x["quotes"]}/{x["drafts"]}", await Scalar<string>("select (data->>'quotes') || '/' || (data->>'drafts') from audit_event where target_id=@id::uuid and action='party.erased'", new { id }));
            Assert.Equal(0, await Scalar<int>("select (select count(*) from quote where workspace_id=@ws::uuid)::int + (select count(*) from sales_invoice where workspace_id=@ws::uuid)::int", new { ws = c.WorkspaceId }));
            Assert.Equal("PARTY_ERASED", (await c.Post($"/{kind}/{id}/erase", new { }, false)).S("code"));
        }
    }

    [Fact]
    public async Task A_queued_quote_email_is_not_sent_and_another_customer_keeps_everything()
    {
        var c = await Client.NewOwner(f, "erase-mail");
        await c.Send(HttpMethod.Put, "/invoice-reply-to", new { replyTo = "administratie@testzzp.test" });
        var other = await c.Customer("Andere Klant");
        var otherQuote = await Quote(c, other, null, lines: [new { description = "Ander werk", quantity = "1", unitPrice = "50.00", vatCode = "NL_HIGH_21" }]);
        var id = await Party(c, "customers");
        var quote = await Quote(c, id, null);
        await Ok(c.Post($"/quotes/{quote}/email", new { to = Mail }));
        await Ok(c.Post($"/customers/{id}/erase", new { }, false));
        await Ok(c.Post($"/customers/{id}/erase", new { }, false)); // a double click is one request
        Assert.Equal(1, await Scalar<int>("select count(*)::int from audit_event where target_id=@id::uuid and action='party.erase_requested' and actor_id is not null", new { id }));

        Assert.True(await PartyErasure.HasWork(root));
        Assert.Equal("erased 1, kept after all 0", (await RunJob()).Detail);
        Assert.False(await PartyErasure.HasWork(root));
        await Jobs.RunOnce(root, Jobs.InvoiceMail, new JobOptions(), mailer: f.Mail);
        Assert.Empty(f.Mail.Sent);
        Assert.Empty(await Traces(c.WorkspaceId));
        Assert.Equal(200, (await c.Get($"/quotes/{otherQuote}")).Code);
        Assert.Contains((await c.Get("/customers")).Body!.AsArray(), p => p!["name"]!.GetValue<string>() == "Andere Klant");
        // Nothing new can be made for the erased customer.
        Assert.Equal(404, (await c.Post("/sales-invoices", new { customerId = id, invoiceDate = "2026-03-02", supplyDate = "2026-03-01", lines = Lines }, false)).Code);
    }

    [Fact]
    public async Task An_invoice_issued_after_the_request_keeps_the_customer()
    {
        var c = await Client.NewOwner(f, "erase-late");
        var id = await Party(c, "customers");
        await Ok(c.Post($"/customers/{id}/erase", new { }, false));
        await c.IssuedInvoice(id);
        Assert.Equal("erased 0, kept after all 1", (await RunJob()).Detail);
        Assert.Equal(0, (await RunJob()).Processed);
        var p = (await c.Get("/customers")).Body!.AsArray().Single()!;
        Assert.Equal((Secret, true), (p["name"]!.GetValue<string>(), p["erase_requested_at"] is null));
    }

    [Fact]
    public async Task Only_the_owner_of_the_workspace_asks_and_a_legal_hold_stops_it()
    {
        var c = await Client.NewOwner(f, "erase-owner");
        var id = await Party(c, "customers");
        var stranger = await Client.NewOwner(f, "erase-bk");
        Assert.Equal(404, (await stranger.Post($"/customers/{id}/erase", new { }, false)).Code);
        Assert.Equal(404, (await c.Post($"/suppliers/{id}/erase", new { }, false)).Code);
        await Ok(c.Post("/members", new { email = "eigenaar-erase-bk@voorbeeld.test", role = "bookkeeper" }, false));
        Assert.Equal(403, (await stranger.As(c.WorkspaceId).Post($"/customers/{id}/erase", new { }, false)).Code);

        await Ok(c.Post($"/customers/{id}/erase", new { }, false));
        await Ok(c.Post("/retention/hold", new { hold = true, reason = "boekenonderzoek" }, false));
        Assert.Equal("RETENTION_HOLD", (await c.Post($"/customers/{id}/erase", new { }, false)).S("code"));
        Assert.False(await PartyErasure.HasWork(root));
        Assert.Equal(0, (await RunJob()).Processed);
        await Ok(c.Post("/retention/hold", new { hold = false }, false));
        Assert.Equal(1, (await RunJob()).Processed);
    }

    [Fact]
    public async Task An_api_request_cannot_erase_by_itself()
    {
        var c = await Client.NewOwner(f, "erase-role");
        await Quote(c, await Party(c, "customers"), null);
        await using var cn = await admin.OpenAsync();
        await using var tx = await cn.BeginTransactionAsync();
        await cn.ExecuteAsync("set local role boekhouding_app; select set_config('app.workspace_id', @ws, true), set_config('boekhouding.retention_erase', 'on', true)", new { ws = c.WorkspaceId }, tx);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync("delete from quote where workspace_id=@ws::uuid", new { ws = c.WorkspaceId }, tx));
        Assert.Equal("P0001", ex.SqlState);
    }
}
