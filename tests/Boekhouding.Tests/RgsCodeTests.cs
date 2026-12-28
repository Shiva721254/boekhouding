using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Optional RGS code per account, checked against tests/fixtures/rgs-code.expected.json.</summary>
public class RgsCodeTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.RgsCode;
    static string V(JsonNode? n, string key) => n![key]!.GetValue<string>();
    static Task<Res> Set(Client c, string account, string? rgs) => c.Post($"/accounts/{account}/rgs", new { rgsCode = rgs });
    static async Task<string?> Stored(Client c, string account) =>
        (await c.Get("/accounts")).Body!.AsArray().Single(a => V(a, "code") == account)!["rgs_code"]?.GetValue<string>();

    [Fact]
    public async Task The_code_is_stored_and_goes_along_in_the_accountant_export()
    {
        var c = await Client.NewOwner(f, "rgs");
        foreach (var s in X["set"]!.AsArray())
        {
            Assert.Equal(200, (await Set(c, V(s, "account"), V(s, "rgs"))).Code);
            Assert.Equal(V(s, "stored"), await Stored(c, V(s, "account")));
        }
        await c.IssuedInvoice(await c.Customer(), "2026-03-02", V(X, "invoiceNet"));
        var export = await c.Post("/exports", new { from = "2026-01-01", to = "2026-12-31" }, false);
        Assert.Equal(V(X, "schemaVersion"), export.S("manifest.schemaVersion"));
        foreach (var (file, header) in X["headers"]!.AsObject()) ExpectFile(export.Path("files")![file]!.GetValue<string>(), header!.GetValue<string>());
    }

    static void ExpectFile(string csv, string header)
    {
        var rows = csv.Trim().Split("\r\n").Select(l => l.Split(';')).ToList();
        Assert.Equal(header, string.Join(';', rows[0]));
        var account = Array.IndexOf(rows[0], "rekening");
        Assert.Equal(X["lastColumn"]!.AsObject().Select(p => (p.Key, p.Value!.GetValue<string>())).Order(), rows.Skip(1).Select(r => (r[account], r[^1])).Order());
    }

    [Fact]
    public async Task A_wrong_format_is_refused_and_empty_removes_the_code()
    {
        var c = await Client.NewOwner(f, "rgsf");
        foreach (var bad in X["refused"]!.AsArray()) Assert.Equal(422, (await Set(c, "1300", bad!.GetValue<string>())).Code);
        Assert.Null(await Stored(c, "1300"));
        Assert.Equal(200, (await Set(c, "1300", "BVorDebHad")).Code);
        Assert.Equal(200, (await Set(c, "1300", "")).Code);
        Assert.Null(await Stored(c, "1300"));
        Assert.Equal(404, (await Set(c, "9876", "BVorDebHad")).Code);
    }
}
