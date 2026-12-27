using System.Text.Json.Nodes;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Invariants under stress: retries, duplicates, concurrency, isolation, periods, immutability, uploads, VAT gates.</summary>
public class SafetyTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static object Alloc(string item, string invoice, string amount) => new { bankItemId = item, allocations = new[] { new { invoiceId = invoice, amount } } };
    static object Draft(string cust, string date = "2026-03-02", string code = "NL_HIGH_21", string price = "10") =>
        new { customerId = cust, invoiceDate = date, supplyDate = date, lines = new[] { new { description = "x", quantity = "1", unitPrice = price, vatCode = code } } };
    static async Task<int> Count(string sql, object? p = null)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnString); await c.OpenAsync();
        return (int)(long)(await Dapper.SqlMapper.ExecuteScalarAsync(c, sql, p))!;
    }

    // ------------------------------------------------------------ idempotency

    [Fact]
    public async Task Retried_issue_replays_and_does_not_post_twice()
    {
        var c = await Client.NewOwner(f);
        var d = await c.Post("/sales-invoices", Draft(await c.Customer()), false);
        var a = await c.Post($"/sales-invoices/{d.S("id")}/issue", null, "issue-key-0001");
        var b = await c.Post($"/sales-invoices/{d.S("id")}/issue", null, "issue-key-0001");
        Assert.Equal((200, 200), (a.Code, b.Code));
        Assert.Equal(a.Body!.ToJsonString(), b.Body!.ToJsonString());
        Assert.Equal("true", b.Header("Idempotent-Replayed"));
        Assert.Equal(1, await Count("select count(*) from journal_entry where workspace_id=@ws::uuid and source_type='sales_invoice'", new { ws = c.WorkspaceId }));
        var other = await c.Post($"/sales-invoices/{d.S("id")}/credit", new { date = "2026-03-05", reason = "test" }, "issue-key-0001");
        Assert.Equal((422, "IDEMPOTENCY_MISMATCH"), (other.Code, other.S("code")));
        Assert.Equal(422, (await c.Post("/bank-allocations", Alloc(d.S("id"), d.S("id"), "1.00"), false)).Code); // no key
    }

    [Fact]
    public async Task Concurrent_retries_with_one_key_allocate_once()
    {
        var c = await Client.NewOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer());
        var item = await c.Receipt("484,00");
        var rs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => c.Post("/bank-allocations", Alloc(item["id"]!.GetValue<string>(), inv.Id, "484.00"), "alloc-same-key-01")));
        Assert.All(rs, r => Assert.Equal(201, r.Code));
        Assert.Single(rs.Select(r => r.S("journalEntryId")).Distinct());
        Assert.Equal("726.00", (await c.Get($"/sales-invoices/{inv.Id}")).S("outstanding"));
    }

    // ------------------------------------------------------------ concurrency

    [Fact]
    public async Task Parallel_issuance_assigns_unique_gapless_numbers()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        var ids = new List<string>();
        for (var i = 0; i < 15; i++) ids.Add((await c.Post("/sales-invoices", Draft(cust), false)).S("id"));
        var rs = await Task.WhenAll(ids.Select(id => c.Post($"/sales-invoices/{id}/issue")));
        Assert.All(rs, r => Assert.Equal(200, r.Code));
        Assert.Equal(Enumerable.Range(1, 15).Select(i => $"2026-{i:D4}"), rs.Select(r => r.S("number")).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Competing_allocations_never_exceed_invoice_outstanding()
    {
        var c = await Client.NewOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer()); // 1210
        var items = new[] { await c.Receipt("1000,00"), await c.Receipt("1000,00"), await c.Receipt("1000,00") };
        var rs = await Task.WhenAll(items.Select(it => c.Post("/bank-allocations", Alloc(it["id"]!.GetValue<string>(), inv.Id, "1000.00"))));
        Assert.Single(rs, r => r.Code == 201);
        Assert.All(rs.Where(r => r.Code != 201), r => Assert.Equal("EXCEEDS_OUTSTANDING", r.S("code")));
        Assert.Equal("210.00", (await c.Get($"/sales-invoices/{inv.Id}")).S("outstanding"));
    }

    [Fact]
    public async Task Competing_allocations_never_exceed_bank_amount()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        var invs = new[] { await c.IssuedInvoice(cust), await c.IssuedInvoice(cust), await c.IssuedInvoice(cust) };
        var item = await c.Receipt("500,00");
        var id = item["id"]!.GetValue<string>();
        var rs = await Task.WhenAll(invs.Select(inv => c.Post("/bank-allocations", Alloc(id, inv.Id, "300.00"))));
        Assert.Single(rs, r => r.Code == 201);
        Assert.All(rs.Where(r => r.Code != 201), r => Assert.Equal("ALLOCATION_EXCEEDS", r.S("code")));
        var after = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["id"]!.GetValue<string>() == id)!;
        Assert.Equal(("300.00", "200.00"), (after["allocated_total"]!.GetValue<string>(), after["unallocated"]!.GetValue<string>()));
    }

    [Fact]
    public async Task One_payment_settles_several_invoices_and_overpayment_stays_in_clearing()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        var a = await c.IssuedInvoice(cust, unitPrice: "100"); // 121
        var b = await c.IssuedInvoice(cust, unitPrice: "200"); // 242
        var item = (await c.Receipt("400,00"))["id"]!.GetValue<string>();
        var r = await c.Post("/bank-allocations", new { bankItemId = item, allocations = new[] { new { invoiceId = a.Id, amount = "121.00" }, new { invoiceId = b.Id, amount = "242.00" } } });
        Assert.Equal((201, "37.00"), (r.Code, r.S("remaining")));
        Assert.Equal("betaald", (await c.Get($"/sales-invoices/{a.Id}")).S("display_status"));
        Assert.Equal("EXCEEDS_OUTSTANDING", (await c.Post("/bank-allocations", Alloc(item, a.Id, "1.00"))).S("code"));
        var rec = await c.Get($"/bank-accounts/{(await c.Get("/bank-accounts")).S("0.id")}/reconciliation");
        Assert.Equal(("-37.00", "0.00"), (rec.S("unresolvedClearing"), rec.S("difference")));
    }

    // ------------------------------------------------------------ bank import duplicates

    [Fact]
    public async Task Same_file_twice_is_rejected()
    {
        var c = await Client.NewOwner(f);
        var file = Client.Csv("16-03-2026;50,00;NL00TEST01;A;Betaling;R1");
        await c.Import(file);
        var again = await c.Import(file);
        Assert.Equal((409, "DUPLICATE_FILE"), (again.Preview.Code, again.Preview.S("code")));
    }

    [Fact]
    public async Task Identical_rows_are_kept_and_overlapping_rows_are_held_for_review()
    {
        var c = await Client.NewOwner(f);
        const string row = "17-03-2026;-25,00;NL00TEST02;Parkeren;Parkeergarage;";
        var first = await c.Import(Client.Csv(row, row));
        Assert.Equal((2, 0), (first.Commit!.Path("posted")!.GetValue<int>(), first.Commit.Path("heldForReview")!.GetValue<int>()));
        var second = await c.Import(Client.Csv(row, row, "18-03-2026;-25,00;NL00TEST02;Parkeren;Parkeergarage;"));
        Assert.Equal([true, true, false], second.Preview.Path("rows")!.AsArray().Select(r => r!["possibleDuplicate"]!.GetValue<bool>()));
        Assert.Equal((1, 2), (second.Commit!.Path("posted")!.GetValue<int>(), second.Commit.Path("heldForReview")!.GetValue<int>()));
        var held = (await c.Get("/bank-items")).Body!.AsArray().Where(i => i!["review_status"]!.GetValue<string>() == "possible_duplicate").ToList();
        Assert.Equal(2, held.Count);
        var inv = await c.IssuedInvoice(await c.Customer());
        Assert.Equal("ITEM_NOT_POSTED", (await c.Post("/bank-allocations", Alloc(held[0]!["id"]!.GetValue<string>(), inv.Id, "1.00"))).S("code"));
        Assert.Equal(200, (await c.Post($"/bank-items/{held[0]!["id"]}/resolve", new { decision = "discard" })).Code);
        Assert.Equal(200, (await c.Post($"/bank-items/{held[1]!["id"]}/resolve", new { decision = "distinct" })).Code);
        Assert.Equal(["discarded", "posted", "posted", "posted", "posted"],
            (await c.Get("/bank-items")).Body!.AsArray().Select(i => i!["review_status"]!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal));
        var actions = (await c.Get("/audit-events")).Body!.AsArray().Select(a => a!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("bank_item.duplicate_discard", actions);
        Assert.Contains("bank_item.duplicate_distinct", actions);
    }

    [Fact]
    public async Task Invalid_rows_are_reported_and_nothing_is_stored()
    {
        var c = await Client.NewOwner(f);
        var r = await c.Import(Client.Csv("16-03-2026;12.50;X;A;B;C", "99-99-2026;1,00;X;A;B;C"));
        Assert.Null(r.Preview.Path("importId"));
        Assert.Equal(2, r.Preview.Path("errors")!.AsArray().Count);
        Assert.Empty((await c.Get("/bank-items")).Body!.AsArray());
    }

    // ------------------------------------------------------------ isolation and permissions

    [Fact]
    public async Task Another_workspace_cannot_read_post_or_export()
    {
        var a = await Client.NewOwner(f);
        var b = await Client.NewOwner(f);
        var inv = await a.IssuedInvoice(await a.Customer());
        var doc = await a.Post("/documents", new { fileName = "bon.png", contentBase64 = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2 }) }, false);
        var bInA = b.As(a.WorkspaceId); // B's session addressing A's workspace
        foreach (var url in new[] { "/", $"/sales-invoices/{inv.Id}", $"/sales-invoices/{inv.Id}/pdf", $"/documents/{doc.S("id")}", "/reports/trial-balance?from=2026-01-01&to=2026-12-31", "/audit-events" })
            Assert.Equal(404, (await bInA.Get(url)).Code);
        Assert.Equal(404, (await bInA.Post("/exports", new { from = "2026-01-01", to = "2026-12-31" }, false)).Code);
        Assert.Equal(404, (await b.Get($"/sales-invoices/{inv.Id}")).Code); // A's id inside B's own workspace
        Assert.Equal(404, (await b.Get($"/documents/{doc.S("id")}")).Code);
        var item = (await b.Receipt("10,00"))["id"]!.GetValue<string>();
        Assert.Equal(404, (await b.Post("/bank-allocations", Alloc(item, inv.Id, "1.00"))).Code);
        var exp = await b.Post("/exports", new { from = "2026-01-01", to = "2026-12-31" }, false);
        Assert.DoesNotContain("Advieswerk", exp.Body!.ToJsonString());
    }

    [Fact]
    public async Task Viewer_reads_only_and_bookkeeper_cannot_reopen_or_manage_members()
    {
        var owner = await Client.NewOwner(f, "perm");
        var viewer = await Client.NewOwner(f, "viewer");
        var bk = await Client.NewOwner(f, "bk");
        Assert.Equal(200, (await owner.Post("/members", new { email = "eigenaar-viewer@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(200, (await owner.Post("/members", new { email = "eigenaar-bk@voorbeeld.test", role = "bookkeeper" }, false)).Code);
        var v = viewer.As(owner.WorkspaceId); var k = bk.As(owner.WorkspaceId);
        Assert.Equal(200, (await v.Get("/sales-invoices")).Code);
        Assert.Equal(403, (await v.Post("/customers", new { name = "X" }, false)).Code);
        Assert.Equal(403, (await v.Post("/exports", new { from = "2026-01-01", to = "2026-12-31" }, false)).Code);
        Assert.Equal(201, (await k.Post("/customers", new { name = "X" }, false)).Code);
        var march = (await k.Get("/periods")).Body!.AsArray().First(p => p!["start_date"]!.GetValue<string>() == "2026-03-01")!["id"]!.GetValue<string>();
        Assert.Equal(200, (await k.Post($"/periods/{march}/status", new { status = "locked" }, false)).Code);
        Assert.Equal(403, (await k.Post($"/periods/{march}/status", new { status = "open", reason = "correctie nodig" }, false)).Code);
        Assert.Equal(403, (await k.Post("/members", new { email = "x@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(2, (await owner.Get("/audit-events")).Body!.AsArray().Count(a => a!["action"]!.GetValue<string>() == "membership.granted"));
    }

    [Fact]
    public async Task Login_and_csrf_are_required()
    {
        var c = await Client.NewOwner(f);
        var anon = new Client(f.CreateClient(), c.WorkspaceId);
        Assert.Equal(401, (await anon.Get("/sales-invoices")).Code);
        var noCsrf = new Client(c.Http, c.WorkspaceId); // same cookie, no CSRF header
        Assert.Equal(403, (await noCsrf.Post("/customers", new { name = "X" }, false)).Code);
        var bad = await anon.Send(HttpMethod.Post, "/api/v1/auth/login", new { email = "nobody@voorbeeld.test", password = Client.Password });
        Assert.Equal(401, bad.Code);
    }

    // ------------------------------------------------------------ periods, immutability, posting rules

    [Fact]
    public async Task Closed_periods_block_postings_and_reopening_is_owner_only_with_reason()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        var inv = await c.IssuedInvoice(cust);
        var item = (await c.Receipt("100,00"))["id"]!.GetValue<string>();
        var alloc = await c.Post("/bank-allocations", Alloc(item, inv.Id, "100.00"));
        var march = (await c.Get("/periods")).Body!.AsArray().First(p => p!["start_date"]!.GetValue<string>() == "2026-03-01")!["id"]!.GetValue<string>();
        await c.Post($"/periods/{march}/status", new { status = "locked" }, false);

        var d = await c.Post("/sales-invoices", Draft(cust, "2026-03-15"), false);
        var issue = await c.Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.Equal((409, "PERIOD_CLOSED"), (issue.Code, issue.S("code")));
        Assert.Equal(2, await Count("select next_number::int8 from number_series where workspace_id=@ws::uuid", new { ws = c.WorkspaceId })); // number not consumed

        Assert.Equal("PERIOD_CLOSED", (await c.Post($"/bank-allocations/{alloc.S("allocationIds.0")}/reverse", new { reason = "test", date = "2026-03-31" })).S("code"));
        Assert.Equal(200, (await c.Post($"/bank-allocations/{alloc.S("allocationIds.0")}/reverse", new { reason = "test", date = "2026-04-01" })).Code);

        Assert.Equal(422, (await c.Post($"/periods/{march}/status", new { status = "open", reason = "" }, false)).Code);
        Assert.Equal(200, (await c.Post($"/periods/{march}/status", new { status = "open", reason = "Correctie na controle boekhouder" }, false)).Code);
        Assert.Equal(200, (await c.Post($"/sales-invoices/{d.S("id")}/issue")).Code);
        var ev = (await c.Get("/audit-events")).Body!.AsArray().First(a => a!["action"]!.GetValue<string>() == "period.open")!;
        Assert.Equal(("locked", "Correctie na controle boekhouder"), (ev["data"]!["from"]!.GetValue<string>(), ev["data"]!["reason"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Database_refuses_edits_to_posted_data_and_unbalanced_entries()
    {
        var c = await Client.NewOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer());
        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        async Task Refused(string sql, string pattern)
        {
            var e = await Assert.ThrowsAsync<PostgresException>(() => Dapper.SqlMapper.ExecuteAsync(conn, sql, new { ws = c.WorkspaceId, id = inv.Id }));
            Assert.Contains(pattern, e.MessageText);
        }
        await Refused("update journal_line set debit = debit + 1 where workspace_id=@ws::uuid", "append-only");
        await Refused("delete from journal_entry where workspace_id=@ws::uuid", "append-only");
        await Refused("update sales_invoice set gross_total = 1 where id=@id::uuid", "immutable");
        await Refused("update sales_invoice_line set net = 1 where invoice_id=@id::uuid", "immutable");
        await Refused("delete from audit_event where workspace_id=@ws::uuid", "append-only");

        await using var tx = await conn.BeginTransactionAsync();
        var p = await Dapper.SqlMapper.ExecuteScalarAsync<Guid>(conn, "select id from fiscal_period where workspace_id=@ws::uuid and start_date='2026-03-01'", new { ws = c.WorkspaceId }, tx);
        var u = await Dapper.SqlMapper.ExecuteScalarAsync<Guid>(conn, "select user_id from membership where workspace_id=@ws::uuid", new { ws = c.WorkspaceId }, tx);
        var acc = (await Dapper.SqlMapper.QueryAsync<Guid>(conn, "select id from account where workspace_id=@ws::uuid and code in ('1000','8000') order by code", new { ws = c.WorkspaceId }, tx)).ToList();
        var e = await Dapper.SqlMapper.ExecuteScalarAsync<Guid>(conn,
            "insert into journal_entry (workspace_id, posting_date, period_id, description, source_type, event_key, actor_id) values (@ws::uuid,'2026-03-05',@p,'hand','manual','hand-1',@u) returning id",
            new { ws = c.WorkspaceId, p, u }, tx);
        await Dapper.SqlMapper.ExecuteAsync(conn, "insert into journal_line (workspace_id, entry_id, line_no, account_id, debit) values (@ws::uuid,@e,1,@a,10)", new { ws = c.WorkspaceId, e, a = acc[0] }, tx);
        await Dapper.SqlMapper.ExecuteAsync(conn, "insert into journal_line (workspace_id, entry_id, line_no, account_id, credit, cost_centre_id) values (@ws::uuid,@e,2,@a,9.99,(select default_cost_centre_id from workspace where id=@ws::uuid))", new { ws = c.WorkspaceId, e, a = acc[1] }, tx);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync());
        Assert.Contains("UNBALANCED", ex.MessageText);
    }

    [Fact]
    public async Task Issued_invoices_are_frozen_and_drafts_use_optimistic_concurrency()
    {
        var c = await Client.NewOwner(f);
        var body = Draft(await c.Customer());
        var d = await c.Post("/sales-invoices", body, false);
        Assert.Equal(200, (await c.Send(HttpMethod.Put, $"/sales-invoices/{d.S("id")}", body, new() { ["If-Match"] = "1" })).Code);
        var stale = await c.Send(HttpMethod.Put, $"/sales-invoices/{d.S("id")}", body, new() { ["If-Match"] = "1" });
        Assert.Equal((409, "STALE_VERSION"), (stale.Code, stale.S("code")));
        await c.Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.Equal("IMMUTABLE", (await c.Send(HttpMethod.Put, $"/sales-invoices/{d.S("id")}", body, new() { ["If-Match"] = "2" })).S("code"));
    }

    [Fact]
    public async Task Credit_note_reverses_revenue_vat_and_receivable()
    {
        var c = await Client.NewOwner(f);
        var inv = await c.IssuedInvoice(await c.Customer(), unitPrice: "200");
        var cn = await c.Post($"/sales-invoices/{inv.Id}/credit", new { date = "2026-03-10", reason = "Dienst geannuleerd" });
        Assert.Equal((200, "2026-0002"), (cn.Code, cn.S("number")));
        var orig = await c.Get($"/sales-invoices/{inv.Id}");
        Assert.Equal(("0.00", "gecrediteerd"), (orig.S("outstanding"), orig.S("display_status")));
        var credit = await c.Get($"/sales-invoices/{cn.S("id")}");
        Assert.Equal(("-242.00", inv.Number), (credit.S("gross_total"), credit.S("snapshot.creditsInvoiceNumber")));
        var vat = await c.Get("/reports/vat?from=2026-03-01&to=2026-03-31");
        Assert.Equal("0.00", vat.S("outputVat"));
        Assert.True(vat.Path("reconciled")!.GetValue<bool>());
        Assert.Equal("NOTHING_TO_CREDIT", (await c.Post($"/sales-invoices/{inv.Id}/credit", new { date = "2026-03-10", reason = "nogmaals" })).S("code"));
    }

    // ------------------------------------------------------------ VAT gates, particulars, uploads, bills

    [Fact]
    public async Task Unsupported_vat_treatment_is_blocked_with_explanation()
    {
        var c = await Client.NewOwner(f);
        var r = await c.Post("/sales-invoices", Draft(await c.Customer(), code: "EXEMPT"), false);
        Assert.Equal((409, "VAT_TREATMENT_BLOCKED"), (r.Code, r.S("code")));
        Assert.Contains("boekhouder", r.S("title"));
    }

    [Fact]
    public async Task Issue_requires_mandatory_particulars()
    {
        var c = await Client.NewOwner(f, biz: new() { ["vatNumber"] = "", ["kvkNumber"] = "" });
        var d = await c.Post("/sales-invoices", Draft(await c.Customer()), false);
        var r = await c.Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.Equal(422, r.Code);
        var problems = r.Path("detail.problems")!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("Je btw-identificatienummer ontbreekt.", problems);
        Assert.Contains("Je KVK-nummer ontbreekt.", problems);
    }

    [Fact]
    public async Task Uploads_are_checked_by_content_and_size()
    {
        var c = await Client.NewOwner(f);
        Task<Res> Up(string name, byte[] b) => c.Post("/documents", new { fileName = name, contentBase64 = Convert.ToBase64String(b) }, false);
        Assert.Equal(201, (await Up("bon.pdf", "%PDF-1.4 test"u8.ToArray())).Code);
        Assert.Equal(201, (await Up("bon.jpg", [0xff, 0xd8, 0xff, 0xe0, 1])).Code);
        Assert.Equal(422, (await Up("bon.pdf", "<html>not a pdf</html>"u8.ToArray())).Code);
        Assert.Equal(422, (await Up("leeg.pdf", [])).Code);
        Assert.Equal(422, (await Up("groot.pdf", [.. "%PDF-"u8.ToArray(), .. new byte[10 * 1024 * 1024]])).Code);
    }

    [Fact]
    public async Task Duplicate_bill_and_mismatching_vat_are_rejected()
    {
        var c = await Client.NewOwner(f);
        var sup = (await c.Post("/suppliers", new { name = "Lev" }, false)).S("id");
        object Bill(string reference, string? vat = null) => new { supplierId = sup, supplierReference = reference, billDate = "2026-03-10", dueDate = "2026-04-09",
            description = "x", expenseAccountCode = "4500", vatCode = "NL_HIGH_21", net = "100.00", vat };
        Assert.Equal(201, (await c.Post("/purchase-bills", Bill("A-1"))).Code);
        Assert.Equal("DUPLICATE_BILL", (await c.Post("/purchase-bills", Bill("A-1"))).S("code"));
        Assert.Equal(422, (await c.Post("/purchase-bills", Bill("A-2", "25.00"))).Code);
        Assert.Equal(201, (await c.Post("/purchase-bills", Bill("A-3", "21.01"))).Code);
    }
}
