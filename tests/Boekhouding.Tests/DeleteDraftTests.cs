namespace Boekhouding.Tests;

/// <summary>Deleting a draft invoice: only a draft, only the version the user saw, and the ledger and number series stay as they were.</summary>
public class DeleteDraftTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static object Draft(string customerId, string price = "100.00") => new
    {
        customerId, invoiceDate = "2026-03-02", supplyDate = "2026-03-02",
        lines = new[] { new { description = "Advies", quantity = "1", unitPrice = price, vatCode = "NL_HIGH_21" } },
    };

    static Task<Res> Delete(Client c, string id, int? version = 1) =>
        c.Send(HttpMethod.Delete, $"/sales-invoices/{id}", headers: version is null ? null : new() { ["If-Match"] = $"\"{version}\"" });

    [Fact]
    public async Task Deletes_a_draft_and_leaves_no_gap_in_the_numbers()
    {
        var c = await Client.NewOwner(f, "deldraft");
        var customer = await c.Customer();
        var first = await c.IssuedInvoice(customer);
        var id = (await c.Post("/sales-invoices", Draft(customer), false)).S("id");
        var trial = (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!.ToJsonString();

        Assert.Equal(200, (await Delete(c, id)).Code);
        Assert.Equal(404, (await c.Get($"/sales-invoices/{id}")).Code);
        Assert.Equal(404, (await Delete(c, id)).Code);
        Assert.Equal(trial, (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!.ToJsonString());
        Assert.Contains((await c.Get("/audit-events")).Body!.AsArray(), a => a!["action"]!.GetValue<string>() == "invoice.draft_deleted" && a["target_id"]!.GetValue<string>() == id);

        var next = await c.IssuedInvoice(customer);
        Assert.Equal(int.Parse(first.Number[^4..]) + 1, int.Parse(next.Number[^4..]));
    }

    [Fact]
    public async Task Refuses_issued_invoices_changed_drafts_and_people_without_the_right()
    {
        var c = await Client.NewOwner(f, "delrefuse");
        var customer = await c.Customer();
        var issued = await c.IssuedInvoice(customer);
        var refused = await Delete(c, issued.Id, 2);
        Assert.Equal((409, "IMMUTABLE"), (refused.Code, refused.S("code")));

        var id = (await c.Post("/sales-invoices", Draft(customer), false)).S("id");
        Assert.Equal(428, (await Delete(c, id, null)).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Put, $"/sales-invoices/{id}", Draft(customer, "150.00"), new() { ["If-Match"] = "\"1\"" })).Code);
        Assert.Equal("STALE_VERSION", (await Delete(c, id)).S("code"));

        var other = await Client.NewOwner(f, "delother");
        Assert.Equal(404, (await Delete(other, id, 2)).Code);
        Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-delother@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(403, (await Delete(other.As(c.WorkspaceId), id, 2)).Code);
        Assert.Equal(200, (await c.Get($"/sales-invoices/{id}")).Code);
    }
}
