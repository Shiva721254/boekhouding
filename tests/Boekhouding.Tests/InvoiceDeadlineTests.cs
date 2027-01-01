using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>R-INV-3 deadline warning, checked against tests/fixtures/invoice-deadline.expected.json.</summary>
public class InvoiceDeadlineRuleTests
{
    static readonly JsonNode X = Fixture.InvoiceDeadline;
    static DateOnly D(JsonNode? n) => DateOnly.ParseExact(n!.GetValue<string>(), "yyyy-MM-dd");

    [Fact]
    public void Deadline_is_the_15th_of_the_month_after_supply()
    {
        foreach (var c in X["deadlines"]!.AsArray())
            Assert.Equal(c![1]!.GetValue<string>(), InvoiceDeadline.For(D(c[0])).ToString("yyyy-MM-dd"));
    }

    [Fact]
    public void States_follow_the_fixture()
    {
        foreach (var c in X["states"]!.AsArray())
        {
            var issued = c!["status"]!.GetValue<string>() == "issued";
            var r = InvoiceDeadline.Evaluate(D(c["supplyDate"]), D(c["invoiceDate"]), D(issued ? c["issuedOn"] : c["asOf"]), issued);
            var expected = new DeadlineInfo(c["deadline"]!.GetValue<string>(), c["state"]!.GetValue<string>(), c["daysLeft"]!.GetValue<int>(), c["daysLate"]!.GetValue<int>());
            Assert.True(expected == r, $"{c["case"]}: expected {expected}, got {r}");
        }
    }

    [Fact]
    public void Dutch_date_is_used_around_midnight()
    {
        // 23:30 UTC on 31 March is already 1 April in Amsterdam (CEST, UTC+2).
        Assert.Equal(new DateOnly(2026, 4, 1), InvoiceDeadline.DutchDate(new DateTimeOffset(2026, 3, 31, 23, 30, 0, TimeSpan.Zero)));
        // 23:30 UTC on 15 January is 00:30 on 16 January in winter (CET, UTC+1).
        Assert.Equal(new DateOnly(2026, 1, 16), InvoiceDeadline.DutchDate(new DateTimeOffset(2026, 1, 15, 23, 30, 0, TimeSpan.Zero)));
    }
}

public class InvoiceDeadlineApiTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.InvoiceDeadline;
    static DateOnly Today => InvoiceDeadline.DutchToday();
    static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    static async Task<string> Draft(Client c, string customerId, DateOnly invoiceDate, DateOnly supplyDate)
    {
        var d = await c.Post("/sales-invoices", new { customerId, invoiceDate = Iso(invoiceDate), supplyDate = Iso(supplyDate),
            lines = new[] { new { description = "Advieswerk", quantity = "1", unitPrice = "100.00", vatCode = "NL_HIGH_21" } } }, false);
        Assert.True(d.Code == 201, d.Body?.ToJsonString());
        return d.S("id");
    }

    [Fact]
    public async Task Late_invoice_is_issued_with_a_warning_and_an_audit_trail()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        // Supply on the 1st of two months ago => deadline the 15th of last month, always before today.
        var supply = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-2);
        var deadline = InvoiceDeadline.For(supply);
        var expectedLate = Today.DayNumber - deadline.DayNumber;
        var id = await Draft(c, cust, supply, supply);

        var draft = await c.Get($"/sales-invoices/{id}");
        Assert.Equal(("late", Iso(deadline), expectedLate), (draft.S("deadline.state"), draft.S("deadline.deadline"), draft.Path("deadline.daysLate")!.GetValue<int>()));
        Assert.Contains(((await c.Get("/sales-invoices")).Body!.AsArray()), r => r!["id"]!.GetValue<string>() == id && r["deadline"]!["state"]!.GetValue<string>() == "late");

        var issued = await c.Post($"/sales-invoices/{id}/issue");
        Assert.Equal(200, issued.Code);
        Assert.Equal((X["apiScenario"]!["lateIssue"]!["warningCode"]!.GetValue<string>(), expectedLate), (issued.S("warnings.0.code"), issued.Path("warnings.0.daysLate")!.GetValue<int>()));
        Assert.Contains("verstuurd moeten zijn", issued.S("warnings.0.message"));
        var after = await c.Get($"/sales-invoices/{id}");
        Assert.Equal(("late", expectedLate), (after.S("deadline.state"), after.Path("deadline.daysLate")!.GetValue<int>()));

        var audit = (await c.Get("/audit-events")).Body!.AsArray().First(a => a!["action"]!.GetValue<string>() == "invoice.issued");
        var data = audit!["data"] is JsonValue v ? JsonNode.Parse(v.GetValue<string>()) : audit["data"];
        Assert.Equal(expectedLate, data!["daysLate"]!.GetValue<int>());
    }

    [Fact]
    public async Task On_time_invoice_has_no_warning_and_credit_notes_have_no_deadline()
    {
        var c = await Client.NewOwner(f, biz: new() { ["fiscalYear"] = Today.Year });
        var cust = await c.Customer();
        var id = await Draft(c, cust, Today, Today);
        var draft = await c.Get($"/sales-invoices/{id}");
        Assert.Equal((Iso(InvoiceDeadline.For(Today)), "ok"), (draft.S("deadline.deadline"), draft.S("deadline.state")));

        var issued = await c.Post($"/sales-invoices/{id}/issue");
        Assert.Empty(issued.Body!["warnings"]!.AsArray());
        Assert.Equal("on_time", (await c.Get($"/sales-invoices/{id}")).S("deadline.state"));
        // An idempotent replay returns the same response, warnings included.
        Assert.Empty((await c.Post($"/sales-invoices/{id}/issue")).Body!["warnings"]!.AsArray());

        var cn = await c.Post($"/sales-invoices/{id}/credit", new { date = Iso(Today), reason = "test" });
        Assert.True(cn.Code is 200 or 201, cn.Body?.ToJsonString());
        Assert.Null((await c.Get($"/sales-invoices/{cn.S("id")}")).Body!["deadline"]);
    }
}
