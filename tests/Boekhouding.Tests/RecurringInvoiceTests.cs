using System.Text.Json.Nodes;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Recurring invoices, checked against tests/fixtures/recurring-invoice.expected.json.</summary>
public class RecurringInvoiceTests : IAsyncLifetime
{
    AppFactory f = null!;
    NpgsqlDataSource source = null!;
    Db root = null!;
    public async Task InitializeAsync()
    {
        await TestDb.ResetSchema();
        f = new AppFactory();
        source = new NpgsqlDataSourceBuilder(TestDb.ConnString).Build();
        root = new Db(source);
    }
    public async Task DisposeAsync() { await f.DisposeAsync(); await source.DisposeAsync(); }

    static readonly JsonNode X = Fixture.RecurringInvoice;
    static string F(string path) => Fixture.S(path, X);
    static DateOnly Day(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd");
    static string[] Texts(JsonNode? a) => [.. a!.AsArray().Select(x => x!.GetValue<string>())];

    async Task<int> RunJob(string today)
    {
        var r = await Jobs.RunOnce(root, Jobs.RecurringInvoice, new JobOptions(), default, Day(today));
        Assert.Equal(0, r!.Failed);
        return r.Processed;
    }

    async Task<Guid> UserOf(Guid ws)
    {
        await using var cn = await source.OpenConnectionAsync();
        return await cn.QuerySingleAsync<Guid>("select user_id from membership where workspace_id=@ws", new { ws });
    }

    static async Task<string[]> Drafts(Client c) =>
        [.. (await c.Get("/sales-invoices")).Body!.AsArray().Where(i => i!["status"]!.GetValue<string>() == "draft")
            .Select(i => $"{i!["invoice_date"]} {i["due_date"]} {i["gross_total"]}").Order()];

    static Task<Res> Start(Client c, string invoice, string start, string? end = null, int months = 1) =>
        c.Post("/recurring-invoices", new { invoiceId = invoice, intervalMonths = months, startDate = start, endDate = end });

    [Fact]
    public void Dates_are_counted_from_the_first_one()
    {
        foreach (var (months, dates) in X["dates"]!.AsObject())
        {
            var expected = Texts(dates);
            Assert.Equal(expected, expected.Select((_, n) => RecurringInvoices.DateOf(Day(expected[0]), int.Parse(months), n).ToString("yyyy-MM-dd")));
        }
    }

    [Fact]
    public async Task The_job_makes_each_draft_once_and_stops_after_the_end_date()
    {
        var c = await Client.NewOwner(f, "recur");
        var inv = await c.IssuedInvoice(await c.Customer());
        var before = (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!.ToJsonString();
        var made = await Start(c, inv.Id, F("run|startDate"), F("run|endDate"));
        Assert.True(made.Code == 201, made.Body?.ToJsonString());
        Assert.Equal((409, "ALREADY_RECURRING"), ((await Start(c, inv.Id, F("run|startDate"))).Code, (await Start(c, inv.Id, F("run|startDate"))).S("code")));

        Assert.Equal(0, await RunJob("2040-01-30"));
        Assert.Equal(2, await RunJob(F("run|today")));
        Assert.Equal(0, await RunJob(F("run|today")));
        Assert.Equal(Texts(X["run"]!["drafts"]), await Drafts(c));
        var list = await c.Get("/recurring-invoices");
        Assert.Equal((F("run|nextDate"), "active", inv.Number), (list.S("0.next_date"), list.S("0.status"), list.S("0.number")));
        Assert.Equal(2, list.Path("0.drafts_made")!.GetValue<int>());

        Assert.Equal(1, await RunJob(F("run|lastToday")));
        Assert.Equal(F("run|lastDraft"), (await Drafts(c)).Last());
        Assert.Equal(0, await RunJob("2041-01-01"));
        Assert.Empty((await c.Get("/recurring-invoices")).Body!.AsArray());
        Assert.Equal(before, (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!.ToJsonString());
    }

    [Fact]
    public async Task Pause_skips_dates_and_stop_is_final()
    {
        var c = await Client.NewOwner(f, "recpause");
        var inv = await c.IssuedInvoice(await c.Customer());
        var id = (await Start(c, inv.Id, F("pause|startDate"))).S("id");
        Assert.Equal(200, (await c.Post($"/recurring-invoices/{id}/pause", new { }, false)).Code);
        Assert.Equal(0, await RunJob(F("pause|resumedOn")));

        var ws = Guid.Parse(c.WorkspaceId);
        var user = await UserOf(ws);
        await RecurringInvoices.SetStatus(new Ctx(root.ForWorkspace(ws), user, ws, "owner", "test"), Guid.Parse(id), "active", Day(F("pause|resumedOn")));
        Assert.Equal(0, await RunJob(F("pause|resumedOn")));
        Assert.Equal(F("pause|nextDate"), (await c.Get("/recurring-invoices")).S("0.next_date"));

        Assert.Equal(200, (await c.Post($"/recurring-invoices/{id}/stop", new { }, false)).Code);
        Assert.Equal("RECURRING_STOPPED", (await c.Post($"/recurring-invoices/{id}/resume", new { }, false)).S("code"));
        Assert.Equal(0, await RunJob("2041-01-01"));
        Assert.Empty(await Drafts(c));
        Assert.Equal(201, (await Start(c, inv.Id, "2040-05-01")).Code); // after stopping, it may start again
    }

    [Fact]
    public async Task Only_a_valid_schedule_on_your_own_issued_invoice_is_accepted()
    {
        var c = await Client.NewOwner(f, "recval");
        var cust = await c.Customer();
        var inv = await c.IssuedInvoice(cust);
        Assert.Equal(422, (await Start(c, inv.Id, "2020-01-01")).Code);
        Assert.Equal(422, (await Start(c, inv.Id, "2040-02-01", "2040-01-01")).Code);
        Assert.Equal(422, (await Start(c, inv.Id, "2040-02-01", months: 2)).Code);
        var draft = await c.Post("/sales-invoices", new { customerId = cust, invoiceDate = "2026-03-02", supplyDate = "2026-03-02", lines = new[] { new { description = "x", quantity = "1", unitPrice = "1.00", vatCode = "NL_HIGH_21" } } }, false);
        Assert.Equal("NOT_REPEATABLE", (await Start(c, draft.S("id"), "2040-02-01")).S("code"));
        var other = await Client.NewOwner(f, "recother");
        Assert.Equal(404, (await Start(other, inv.Id, "2040-02-01")).Code);
        var id = (await Start(c, inv.Id, "2040-02-01")).S("id");
        Assert.Equal(404, (await other.Post($"/recurring-invoices/{id}/stop", new { }, false)).Code);
        Assert.Empty((await other.Get("/recurring-invoices")).Body!.AsArray());
    }
}
