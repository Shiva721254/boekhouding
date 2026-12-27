namespace Boekhouding.Tests;

/// <summary>Products and services: a shortcut for lines. They never change a document that already exists.</summary>
public class ProductTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static object P(string name, string price = "75.00", string vat = "NL_HIGH_21") => new { name, unitPrice = price, vatCode = vat };

    [Fact]
    public async Task Add_change_and_delete()
    {
        var c = await Client.NewOwner(f, "prod");
        var made = await c.Post("/products", P(" Website onderhoud "), false);
        Assert.Equal((201, "Website onderhoud", "75.0000", "NL_HIGH_21"), (made.Code, made.S("name"), made.S("unit_price"), made.S("vat_code")));
        await c.Post("/products", P("Advies per uur", "95.50"), false);
        Assert.Equal((409, "DUPLICATE_PRODUCT"), ((await c.Post("/products", P("website ONDERHOUD"), false)).Code, (await c.Post("/products", P("website ONDERHOUD"), false)).S("code")));

        var changed = await c.Send(HttpMethod.Put, $"/products/{made.S("id")}", P("Website onderhoud", "80.00", "NL_LOW_9"));
        Assert.Equal((200, "80.0000", "NL_LOW_9"), (changed.Code, changed.S("unit_price"), changed.S("vat_code")));
        Assert.Equal(["Advies per uur", "Website onderhoud"], (await c.Get("/products")).Body!.AsArray().Select(p => p!["name"]!.GetValue<string>()));

        Assert.Equal(200, (await c.Send(HttpMethod.Delete, $"/products/{made.S("id")}")).Code);
        Assert.Equal(404, (await c.Send(HttpMethod.Delete, $"/products/{made.S("id")}")).Code);
        Assert.Single((await c.Get("/products")).Body!.AsArray());
    }

    [Fact]
    public async Task Invalid_blocked_and_foreign_products_are_refused()
    {
        var c = await Client.NewOwner(f, "prodval");
        Assert.Equal(422, (await c.Post("/products", P(" "), false)).Code);
        Assert.Equal(422, (await c.Post("/products", P("x", "1,2,3"), false)).Code);
        Assert.Equal("VAT_TREATMENT_BLOCKED", (await c.Post("/products", P("x", vat: "EXEMPT"), false)).S("code"));

        var id = (await c.Post("/products", P("Van mij"), false)).S("id");
        var other = await Client.NewOwner(f, "prodother");
        Assert.Empty((await other.Get("/products")).Body!.AsArray());
        Assert.Equal(404, (await other.Send(HttpMethod.Put, $"/products/{id}", P("Gekaapt"))).Code);
        Assert.Equal(404, (await other.Send(HttpMethod.Delete, $"/products/{id}")).Code);
        Assert.Equal(201, (await other.Post("/products", P("Van mij"), false)).Code); // names are unique per workspace only
    }
}
