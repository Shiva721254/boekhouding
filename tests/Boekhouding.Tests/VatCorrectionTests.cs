using System.Text.Json.Nodes;

namespace Boekhouding.Tests;

/// <summary>Correcting VAT of a filed return, checked against tests/fixtures/vat-correction.expected.json.</summary>
public class VatCorrectionTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.VatCorrection;
    static string F(string path) => Fixture.S(path, X);
    const string Q2 = "from=2026-04-01&to=2026-06-30";

    static async Task<Res> Bill(Client c, string net, string date = "2026-03-10", string? bookingDate = null)
    {
        var sup = await c.Post("/suppliers", new { name = $"Leverancier {Guid.NewGuid()}" }, false);
        return await c.Post("/purchase-bills", new { supplierId = sup.S("id"), supplierReference = "A-1", billDate = date, dueDate = date, description = "Test", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net, bookingDate });
    }

    static Task<Res> Reverse(Client c, string bill, string? date = null) => c.Post($"/purchase-bills/{bill}/reverse", new { reason = "Dubbel ingevoerd", date });
    static Task<Res> File(Client c, string from, string to, string filedOn) => c.Post("/vat-returns", new { from, to, filedOn });
    static Task<Res> FileQ2(Client c) => File(c, "2026-04-01", "2026-06-30", "2026-07-15");

    static async Task<(string Small, string Large, string Q1)> FiledQ1(Client c)
    {
        var small = await Bill(c, F("bills|small"));
        var large = await Bill(c, F("bills|large"));
        var q1 = await File(c, "2026-01-01", "2026-03-31", "2026-04-20");
        Assert.True(q1.Code == 201, q1.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("q1", X), await c.EntryLines(q1.S("journalEntryId")));
        return (small.S("id"), large.S("id"), q1.S("id"));
    }

    static async Task Reconciles(Client c)
    {
        foreach (var range in new[] { "from=2026-01-01&to=2026-03-31", Q2, "from=2026-01-01&to=2026-12-31" })
            Assert.True((await c.Get($"/reports/vat?{range}")).Path("reconciled")!.GetValue<bool>(), range);
    }

    [Fact]
    public async Task Small_corrections_go_in_the_next_return()
    {
        var c = await Client.NewOwner(f);
        var (small, _, q1) = await FiledQ1(c);

        Assert.Equal("VAT_RETURN_FILED", (await Reverse(c, small)).S("code"));
        Assert.Equal(422, (await Reverse(c, small, "2026-03-01")).Code);
        Assert.Equal("VAT_RETURN_FILED", (await Reverse(c, small, "2026-03-31")).S("code"));
        var reversed = await Reverse(c, small, "2026-05-06");
        Assert.True(reversed.Code == 200, reversed.Body?.ToJsonString());
        Assert.Equal(Fixture.Lines("smallReversed", X), await c.EntryLines(reversed.S("reversalEntryId")));

        // At the end of March the bill was still owed; the list of open bills must say so too.
        foreach (var asOf in new[] { "2026-03-31", "2026-05-31" }) Assert.True((await c.Get($"/reports/payables-ageing?asOf={asOf}")).Path("reconciled")!.GetValue<bool>(), asOf);

        Assert.Equal("VAT_RETURN_FILED", (await Bill(c, F("bills|late"), "2026-03-30")).S("code"));
        Assert.Equal(201, (await Bill(c, F("bills|late"), "2026-03-30", "2026-05-07")).Code);
        Assert.Equal(422, (await Bill(c, "10.00", "2026-05-01", "2026-05-07")).Code);

        var open = await c.Get("/vat-corrections");
        Assert.Equal((F("small|net"), "2", "false"), (open.S("open.0.net"), open.Path("open.0.count")!.ToJsonString(), open.Path("open.0.supplementRequired")!.ToJsonString()));
        Assert.Equal("CORRECTIONS_BOOKED", (await c.Post($"/vat-returns/{q1}/undo", new { reason = "Per ongeluk" })).S("code"));

        var q2 = await FileQ2(c);
        Assert.Equal(F("small|payable"), q2.S("payable"));
        Assert.Equal(Fixture.Lines("smallQ2", X), await c.EntryLines(q2.S("journalEntryId")));
        Assert.Empty((await c.Get("/vat-corrections")).Path("open")!.AsArray());
        Assert.Equal("0.00", await c.BalanceOf("1820"));
        await Reconciles(c);
    }

    [Fact]
    public async Task Large_correction_needs_a_supplement_and_stays_out_of_the_next_return()
    {
        var c = await Client.NewOwner(f, "vatcorr");
        var (_, large, q1) = await FiledQ1(c);
        Assert.Equal("NO_OPEN_CORRECTIONS", (await c.Post($"/vat-returns/{q1}/supplements", new { filedOn = "2026-05-20" })).S("code"));
        Assert.Equal(200, (await Reverse(c, large, "2026-05-06")).Code);

        var open = await c.Get("/vat-corrections");
        Assert.Equal((F("large|net"), "true", F("large|newPayable"), F("large|payable")),
            (open.S("open.0.net"), open.Path("open.0.supplementRequired")!.ToJsonString(), open.S("open.0.correctedPayable"), open.S("open.0.supplementPayable")));
        Assert.Equal("SUPPLEMENT_REQUIRED", (await FileQ2(c)).S("code"));

        Task<Res> Supplement(Client who, string filedOn) => who.Post($"/vat-returns/{q1}/supplements", new { filedOn });
        foreach (var date in new[] { "2026-05-05", "2099-01-01", "" }) Assert.Equal(422, (await Supplement(c, date)).Code);
        Assert.Equal(404, (await Supplement((await Client.NewOwner(f, "vatcorrother")).As(c.WorkspaceId), "2026-05-20")).Code);
        var filed = await Supplement(c, "2026-05-20");
        Assert.True(filed.Code == 201, filed.Body?.ToJsonString());
        Assert.Equal(F("large|payable"), filed.S("payable"));
        Assert.Equal(Fixture.Lines("supplement", X), await c.EntryLines(filed.S("journalEntryId")));
        await Reconciles(c);

        // Marked by mistake: the correction is open again. Then for real, after which Q2 is a nil return.
        var undone = await c.Post($"/vat-supplements/{filed.S("id")}/undo", new { reason = "Per ongeluk gemarkeerd" });
        Assert.Equal(Fixture.Lines("supplementUndone", X), await c.EntryLines(undone.S("reversalEntryId")));
        Assert.Equal("SUPPLEMENT_REQUIRED", (await FileQ2(c)).S("code"));
        await Reconciles(c);
        var again = await Supplement(c, "2026-05-20");
        Assert.Equal(F("large|payable"), again.S("payable"));
        Assert.Equal((F("large|after1830"), "0.00"), (await c.BalanceOf("1830"), await c.BalanceOf("1820")));
        var q2 = await FileQ2(c);
        Assert.True(q2.Code == 201 && q2.S("payable") == "0", q2.Body?.ToJsonString());
        Assert.Equal("LATER_RETURN_FILED", (await c.Post($"/vat-supplements/{again.S("id")}/undo", new { reason = "Per ongeluk gemarkeerd" })).S("code"));
        await Reconciles(c);
    }

    [Fact]
    public async Task Reversing_a_late_bill_corrects_the_same_return_even_after_a_supplement()
    {
        var c = await Client.NewOwner(f);
        var (_, _, q1) = await FiledQ1(c);
        var late = await Bill(c, F("bills|large"), "2026-03-30", "2026-05-07");
        Assert.Equal(201, (await c.Post($"/vat-returns/{q1}/supplements", new { filedOn = "2026-05-20" })).Code);
        Assert.Equal(201, (await FileQ2(c)).Code);

        Assert.Equal(200, (await Reverse(c, late.S("id"), "2026-08-01")).Code);
        var open = await c.Get("/vat-corrections");
        Assert.Equal((q1, F("large|net"), 1), (open.S("open.0.vatReturnId"), open.S("open.0.net"), open.Path("open")!.AsArray().Count));
        Assert.Equal(201, (await c.Post($"/vat-returns/{q1}/supplements", new { filedOn = "2026-08-02" })).Code);
        // Both supplements cancel out, so what is left on 1830 is the first return.
        Assert.Equal(("1282.00", "0.00"), (await c.BalanceOf("1830"), await c.BalanceOf("1820")));
        await Reconciles(c);
    }
}
