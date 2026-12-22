using System.Text.Json.Nodes;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Editing customers and suppliers, checked against tests/fixtures/edit-party.expected.json.</summary>
public class EditPartyTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.EditParty;
    static Task<Res> Patch(Client c, string kind, string id, object body) => c.Send(HttpMethod.Patch, $"/{kind}/{id}", body);

    static async Task AssertDocument(Client c, string invoiceId, string document)
    {
        var expected = X[X["documents"]![document]!.GetValue<string>()]!;
        var inv = await c.Get($"/sales-invoices/{invoiceId}");
        foreach (var (field, value) in expected.AsObject())
            Assert.Equal((document, field, value!.GetValue<string>()), (document, field, inv.S($"snapshot.customer.{field}")));
        Assert.Equal(expected["name"]!.GetValue<string>(), inv.S("customer_name"));
        var listed = (await c.Get("/sales-invoices")).Body!.AsArray().Single(i => i!["id"]!.GetValue<string>() == invoiceId)!;
        Assert.Equal(expected["name"]!.GetValue<string>(), listed["customer_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Issued_invoices_keep_the_old_details_and_later_documents_get_the_new_ones()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        var issued = await c.IssuedInvoice(cust);
        var draft = await c.Post("/sales-invoices", new { customerId = cust, invoiceDate = "2026-03-03", supplyDate = "2026-03-02", lines = new[] { new { description = "Advies", quantity = "1", unitPrice = "100.00", vatCode = "NL_HIGH_21" } } }, false);
        var pdf = (await c.Get($"/sales-invoices/{issued.Id}/pdf")).Raw;
        var trial = (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!["rows"]!.ToJsonString();

        var r = await Patch(c, "customers", cust, X["change"]!);
        Assert.True(r.Code == 200, r.Body?.ToJsonString());
        Assert.Equal("facturen@klant.test", r.S("email"));

        await AssertDocument(c, issued.Id, "issuedBefore");
        Assert.Equal(pdf, (await c.Get($"/sales-invoices/{issued.Id}/pdf")).Raw);
        Assert.Equal(trial, (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!["rows"]!.ToJsonString());

        Assert.Equal(X["after"]!["name"]!.GetValue<string>(), (await c.Get($"/sales-invoices/{draft.S("id")}")).S("customer_name"));
        Assert.Equal(200, (await c.Post($"/sales-invoices/{draft.S("id")}/issue")).Code);
        await AssertDocument(c, draft.S("id"), "draftIssuedAfter");
        var credit = await c.Post($"/sales-invoices/{issued.Id}/credit", new { date = "2026-03-10", reason = "Niet geleverd" });
        Assert.True(credit.Code == 200, credit.Body?.ToJsonString());
        await AssertDocument(c, credit.S("id"), "creditNoteAfter");

        // The log says what changed; saving the same details again adds nothing.
        Assert.Equal(200, (await Patch(c, "customers", cust, X["change"]!)).Code);
        var log = (await c.Get("/audit-events")).Body!.AsArray().Single(e => e!["action"]!.GetValue<string>() == "customer.updated")!;
        Assert.Equal(X["auditedFields"]!.AsArray().Select(x => x!.GetValue<string>()), log["data"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("Klant Testbedrijf B.V.", log["data"]!["name"]!["from"]!.GetValue<string>());
    }

    [Fact]
    public async Task Refused_input_roles_other_workspaces_and_erased_relations()
    {
        var c = await Client.NewOwner(f, "ep");
        var cust = await c.Customer();
        async Task<string> Current() => (await c.Get("/customers")).Body!.ToJsonString();
        var before = await Current();
        foreach (var body in X["refused"]!.AsArray())
            Assert.Equal((body!.ToJsonString(), 422), (body.ToJsonString(), (await Patch(c, "customers", cust, body)).Code));
        Assert.Equal(404, (await Patch(c, "suppliers", cust, new { name = "Verkeerde soort" })).Code);

        var other = await Client.NewOwner(f, "epviewer");
        Assert.Equal(404, (await Patch(other, "customers", cust, new { name = "Van een ander" })).Code);
        Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-epviewer@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(403, (await Patch(other.As(c.WorkspaceId), "customers", cust, new { name = "Meekijker" })).Code);
        Assert.Equal(before, await Current());

        // An empty text clears a field; a field left out stays.
        var sup = (await c.Post("/suppliers", new { name = "Leverancier Test", city = "Utrecht", email = "info@leverancier.test" }, false)).S("id");
        var cleared = await Patch(c, "suppliers", sup, new { email = "" });
        Assert.Equal(("", "Utrecht", "Leverancier Test"), (cleared.S("email"), cleared.S("city"), cleared.S("name")));

        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("update party set erased_at=now() where id=@id::uuid", new { id = sup });
        Assert.Equal("PARTY_ERASED", (await Patch(c, "suppliers", sup, new { name = "Terug" })).S("code"));
    }
}
