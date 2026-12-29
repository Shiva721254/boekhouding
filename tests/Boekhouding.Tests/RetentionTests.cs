using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Retention and erasure (D-REC-1), checked against tests/fixtures/retention.expected.json.</summary>
public class RetentionTests : IAsyncLifetime
{
    AppFactory f = null!;
    NpgsqlDataSource source = null!;
    Db root = null!;   // the app's own login, as the job runner uses it
    NpgsqlDataSource adminSource = null!;
    Db admin = null!;  // the tests' look behind the app

    public async Task InitializeAsync()
    {
        await TestDb.ResetSchema();
        f = new AppFactory();
        source = new NpgsqlDataSourceBuilder(TestDb.ConnString).Build();
        root = new Db(source);
        adminSource = new NpgsqlDataSourceBuilder(TestDb.AdminConnString).Build();
        admin = new Db(adminSource);
    }
    public async Task DisposeAsync() { await f.DisposeAsync(); await source.DisposeAsync(); await adminSource.DisposeAsync(); }

    static readonly JsonNode X = Fixture.Retention;
    static string F(string path) => Fixture.S(path, X);
    static Dictionary<string, object?> Year2025 => new() { ["fiscalYear"] = 2025 };

    async Task<T> Scalar<T>(string sql, object? args = null) { await using var c = await admin.OpenAsync(); return (await c.ExecuteScalarAsync<T>(sql, args))!; }

    sealed record Ids(string InvoiceA, string InvoiceB, string BillC, string CustomerA, string CustomerB, string SupplierC, string BankA, string BankB, string BankC);

    async Task<string> BankItem(Client c, string reference) =>
        (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == reference)!["id"]!.GetValue<string>();

    async Task<(Client C, Ids Ids)> Scenario(string tag)
    {
        var c = await Client.NewOwner(f, tag, Year2025);
        var custA = await c.Customer(F("scenario|caseA|customer"));
        var custB = await c.Customer(F("scenario|caseB|customer"));
        var a = await c.IssuedInvoice(custA, F("scenario|caseA|invoiceDate"), F("scenario|caseA|net"));
        var b = await c.IssuedInvoice(custB, F("scenario|caseB|invoiceDate"), F("scenario|caseB|net"));
        Assert.Equal(200, (await c.Get($"/sales-invoices/{a.Id}/pdf")).Code);
        // Invoice A was e-mailed once: the addresses on that record are personal data too.
        await using (var cn = await admin.OpenAsync())
            await cn.ExecuteAsync(
                """
                insert into invoice_email (workspace_id, invoice_id, recipient, reply_to, status, finished_at, requested_by)
                select workspace_id, id, 'klant-a@klant.test', 'zzp@voorbeeld.test', 'sent', now(), issued_by from sales_invoice where id=@id::uuid
                """, new { id = a.Id });

        // Case C: the owner marks 4100 as real estate; it starts at 7 years.
        Assert.Empty((await c.Get("/retention")).Path("realEstateAccounts")!.AsArray());
        Assert.Equal(200, (await c.Post("/accounts/4100/retention", new { years = 10 }, false)).Code);
        var sup = (await c.Post("/suppliers", new { name = F("scenario|caseC|supplier") }, false)).S("id");
        var bill = await c.Post("/purchase-bills", new { supplierId = sup, supplierReference = F("scenario|caseC|reference"), billDate = F("scenario|caseC|billDate"),
            dueDate = F("scenario|caseC|billDate"), description = "Huur bedrijfspand april", expenseAccountCode = F("scenario|caseC|account"), vatCode = "NL_HIGH_21", net = F("scenario|caseC|net") });
        Assert.True(bill.Code == 201, bill.Body?.ToJsonString());
        var billId = bill.S("id");

        await c.Import(Client.Csv(F("scenario|caseA|receipt"), F("scenario|caseC|payment")), "2025.csv");
        var bankA = await BankItem(c, "REF-RET-A");
        var bankC = await BankItem(c, "REF-RET-C");
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = bankA, allocations = new[] { new { invoiceId = a.Id, amount = F("scenario|caseA|gross") } } })).Code);
        Assert.Equal(201, (await c.Post("/bill-payments", new { bankItemId = bankC, payments = new[] { new { billId, amount = F("scenario|caseC|gross") } } })).Code);

        var closed = await c.Post("/fiscal-years/2025/close");
        Assert.True(closed.Code == 201, closed.Body?.ToJsonString());

        await c.Import(Client.Csv(F("scenario|caseB|receipt")), "2026.csv");
        var bankB = await BankItem(c, "REF-RET-B");
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = bankB, allocations = new[] { new { invoiceId = b.Id, amount = F("scenario|caseB|gross") } } })).Code);
        return (c, new Ids(a.Id, b.Id, billId, custA, custB, sup, bankA, bankB, bankC));
    }

    [Fact]
    public async Task Runs_follow_the_fixture_and_keep_every_amount()
    {
        var (c, ids) = await Scenario("ret");
        var tb2025 = (await c.Get("/reports/trial-balance?from=2025-01-01&to=2025-12-31")).Body!.ToJsonString();
        var tb2026 = (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!.ToJsonString();

        var ov = await c.Get("/retention");
        Assert.Equal((7, 10, false), (ov.Path("defaultYears")!.GetValue<int>(), ov.Path("realEstateYears")!.GetValue<int>(), ov.Path("hold")!.GetValue<bool>()));
        Assert.Equal("4100", ov.S("realEstateAccounts.0.code"));
        Assert.Equal(F("scenario|caseA|eraseFrom"), ov.S("nextEraseFrom"));
        Assert.Equal(1, ov.Path("invoices.yearNotClosed")!.GetValue<int>());

        foreach (var run in X["runs"]!.AsArray())
        {
            var today = DateOnly.ParseExact(run!["today"]!.GetValue<string>(), "yyyy-MM-dd");
            var hold = run["hold"]!.GetValue<bool>();
            Assert.Equal(200, (await c.Post("/retention/hold", new { hold, reason = hold ? "boekenonderzoek Belastingdienst" : null }, false)).Code);
            var r = await Jobs.RunOnce(root, Jobs.Retention, new JobOptions(), default, today);
            Assert.NotNull(r);
            var e = run["erased"]!;
            Assert.True(r!.Detail.Contains($"invoices {e["invoices"]}, bills {e["bills"]}, bank items {e["bankItems"]},"), $"{run["today"]} hold={hold}: {r.Detail}");
            Assert.True(r.Detail.Contains($"parties {e["parties"]},"), r.Detail);
        }

        // Case A: content gone, amounts kept.
        var ph = F("afterErasure|placeholder");
        Assert.True(await Scalar<bool>("select snapshot = jsonb_build_object('erased', true, 'number', number, 'kind', kind) from sales_invoice where id=@id::uuid", new { id = ids.InvoiceA }));
        Assert.Equal(ph, await Scalar<string>("select description from sales_invoice_line where invoice_id=@id::uuid", new { id = ids.InvoiceA }));
        Assert.Equal(0, await Scalar<int>("select count(*)::int from document d join sales_invoice i on i.workspace_id=d.workspace_id where i.id=@id::uuid and d.file_name = i.number || '.pdf'", new { id = ids.InvoiceA }));
        var pdf = await c.Get($"/sales-invoices/{ids.InvoiceA}/pdf");
        Assert.Equal((X["afterErasure"]!["pdf"]!["status"]!.GetValue<int>(), F("afterErasure|pdf|code")), (pdf.Code, pdf.S("code")));
        Assert.Equal(F("afterErasure|partyName"), await Scalar<string>("select name from party where id=@id::uuid", new { id = ids.CustomerA }));
        Assert.Equal(("", "", ph, ""), await Row4("select counterparty_name, counterparty_iban, description, bank_reference from bank_item where id=@id::uuid", ids.BankA));
        Assert.Equal(0, await Scalar<int>(
            """
            select count(*)::int from journal_entry e join sales_invoice i on i.workspace_id=e.workspace_id and i.id=@id::uuid
             where e.id in (i.journal_entry_id, (select journal_entry_id from allocation where invoice_id=i.id), (select journal_entry_id from bank_item where id=@bank::uuid))
               and e.description <> @ph
            """, new { id = ids.InvoiceA, bank = ids.BankA, ph }));
        Assert.Equal("sent||", await Scalar<string>("select status || '|' || recipient || '|' || reply_to from invoice_email where invoice_id=@id::uuid", new { id = ids.InvoiceA }));
        Assert.Equal(0, await Scalar<int>("select count(*)::int from audit_event where target_id=@id::uuid and data <> '{\"erased\":true}'::jsonb", new { id = ids.InvoiceA }));

        // Case B (paid in the open year 2026) and its customer are untouched.
        Assert.False(await Scalar<bool>("select erased_at is not null from sales_invoice where id=@id::uuid", new { id = ids.InvoiceB }));
        Assert.Equal(F("scenario|caseB|customer"), await Scalar<string>("select name from party where id=@id::uuid", new { id = ids.CustomerB }));
        Assert.Equal(200, (await c.Get($"/sales-invoices/{ids.InvoiceB}/pdf")).Code);

        // Case C (real estate, 10 years) is erased in the last run, together with its supplier and payment.
        Assert.Equal(ph, await Scalar<string>("select description from purchase_bill where id=@id::uuid", new { id = ids.BillC }));
        Assert.Equal(F("afterErasure|partyName"), await Scalar<string>("select name from party where id=@id::uuid", new { id = ids.SupplierC }));
        Assert.True(await Scalar<bool>("select erased_at is not null from bank_item where id=@id::uuid", new { id = ids.BankC }));

        // Every balance and report is the same as before erasure.
        Assert.Equal(tb2025, (await c.Get("/reports/trial-balance?from=2025-01-01&to=2025-12-31")).Body!.ToJsonString());
        Assert.Equal(tb2026, (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!.ToJsonString());

        var audit = await Scalar<int>("select count(*)::int from audit_event where workspace_id=@ws::uuid and action='retention.erased'", new { ws = c.WorkspaceId });
        Assert.Equal(2, audit);
    }

    async Task<string> PaidBill(Client c, string supplier, JsonNode b, bool keepTenYears)
    {
        string V(string key) => b[key]!.GetValue<string>();
        var bill = await c.Post("/purchase-bills", new { supplierId = supplier, supplierReference = V("reference"), billDate = F("markedBill|date"), dueDate = F("markedBill|date"),
            description = "Werk aan pand", expenseAccountCode = F("markedBill|account"), vatCode = "NL_HIGH_21", net = V("net"), keepTenYears });
        Assert.True(bill.Code == 201, bill.Body?.ToJsonString());
        var reference = V("payment").Split(';')[^1];
        await c.Import(Client.Csv(V("payment")), $"{reference}.csv");
        var paid = await c.Post("/bill-payments", new { bankItemId = await BankItem(c, reference), payments = new[] { new { billId = bill.S("id"), amount = V("gross") } } });
        Assert.True(paid.Code == 201, paid.Body?.ToJsonString());
        return bill.S("id");
    }

    [Fact]
    public async Task One_marked_bill_is_kept_ten_years_and_the_rest_of_its_account_seven()
    {
        var c = await Client.NewOwner(f, "retbill", Year2025);
        var supplier = (await c.Post("/suppliers", new { name = F("markedBill|supplier") }, false)).S("id");
        var marked = await PaidBill(c, supplier, X["markedBill"]!["marked"]!, true);
        var standard = await PaidBill(c, supplier, X["markedBill"]!["standard"]!, true);
        Assert.Equal(422, (await c.Post($"/purchase-bills/{standard}/retention", new { years = 8 }, false)).Code);
        Assert.Equal(200, (await c.Post($"/purchase-bills/{standard}/retention", new { years = 7 }, false)).Code);
        Assert.Equal((10, 7), ((await c.Get($"/purchase-bills/{marked}")).Path("retention_years")!.GetValue<int>(), (await c.Get($"/purchase-bills/{standard}")).Path("retention_years")!.GetValue<int>()));
        Assert.Equal(201, (await c.Post("/fiscal-years/2025/close")).Code);

        foreach (var run in X["markedBill"]!["runs"]!.AsArray())
        {
            var r = await Jobs.RunOnce(root, Jobs.Retention, new JobOptions(), default, DateOnly.ParseExact(run!["today"]!.GetValue<string>(), "yyyy-MM-dd"));
            Assert.True(r!.Detail.Contains($"bills {run["bills"]}, bank items {run["bankItems"]},") && r.Detail.Contains($"parties {run["parties"]},"), $"{run["today"]}: {r.Detail}");
        }
        Assert.Equal(409, (await c.Post($"/purchase-bills/{marked}/retention", new { years = 7 }, false)).Code);
    }

    [Fact]
    public async Task Parties_without_invoices_or_bills_are_erased_after_their_last_change()
    {
        var c = await Client.NewOwner(f, "retparty");
        var year = InvoiceDeadline.DutchToday().Year;
        var ids = new Dictionary<string, string>
        {
            ["P1"] = await OldParty(c, "customer", year - 3),
            ["P2"] = await OldParty(c, "supplier", year - 3),
            ["P3"] = await c.Customer("Klant met concept"),
        };
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/customers/{ids["P1"]}", new { city = "Zwolle" })).Code);
        var draft = await c.Post("/sales-invoices", new { customerId = ids["P3"], invoiceDate = $"{year + 2}-06-01", supplyDate = $"{year + 2}-06-01",
            lines = new[] { new { description = "Advies", quantity = "1", unitPrice = "100.00", vatCode = "NL_HIGH_21" } } }, false);
        Assert.True(draft.Code == 201, draft.Body?.ToJsonString());

        foreach (var run in X["unusedParties"]!["runs"]!.AsArray())
        {
            var today = DateOnly.ParseExact($"{year + run!["yearOffset"]!.GetValue<int>()}-{run["date"]!.GetValue<string>()}", "yyyy-MM-dd");
            Assert.NotNull(await Jobs.RunOnce(root, Jobs.Retention, new JobOptions(), default, today));
            var expected = run["erased"]!.AsArray().Select(p => p!.GetValue<string>()).Order();
            Assert.Equal(expected, await ErasedParties(ids));
        }
        Assert.Equal(0, await Scalar<int>("select count(*)::int from party where workspace_id=@ws::uuid and (name <> @name or city <> '' or email <> '')",
            new { ws = c.WorkspaceId, name = F("afterErasure|partyName") }));
        Assert.Equal(0, await Scalar<int>("select count(*)::int from audit_event where target_id=@id::uuid and data <> '{\"erased\":true}'::jsonb", new { id = ids["P1"] }));
    }

    async Task<string> OldParty(Client c, string kind, int year) => await Scalar<string>(
        """
        insert into party (workspace_id, kind, name, city, email, created_at)
        values (@ws::uuid, @kind, 'Nooit gebruikt', 'Assen', 'oud@voorbeeld.test', make_timestamptz(@year, 6, 1, 12, 0, 0)) returning id::text
        """, new { ws = c.WorkspaceId, kind, year });

    async Task<List<string>> ErasedParties(Dictionary<string, string> ids)
    {
        var erased = new List<string>();
        foreach (var (key, id) in ids)
            if (await Scalar<bool>("select erased_at is not null from party where id=@id::uuid", new { id })) erased.Add(key);
        return [.. erased.Order()];
    }

    async Task<(string, string, string, string)> Row4(string sql, string id)
    {
        await using var cn = await admin.OpenAsync();
        var r = await cn.QuerySingleAsync(sql, new { id });
        var v = ((IDictionary<string, object>)r).Values.Select(x => (string)x).ToArray();
        return (v[0], v[1], v[2], v[3]);
    }

    [Fact]
    public async Task Api_role_cannot_use_the_erasure_path()
    {
        var (c, ids) = await Scenario("retsec");
        await using var cn = await admin.OpenAsync();
        await using var tx = await cn.BeginTransactionAsync();
        // An API request runs as boekhouding_app; even with the flag set by hand, the triggers refuse.
        await cn.ExecuteAsync("set local role boekhouding_app; select set_config('app.workspace_id', @ws, true), set_config('boekhouding.retention_erase', 'on', true)", new { ws = c.WorkspaceId }, tx);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync("update journal_entry set description='x' where workspace_id=@ws::uuid", new { ws = c.WorkspaceId }, tx));
        Assert.Equal("P0001", ex.SqlState);
        await tx.RollbackAsync();

        // And in erasure mode only the listed columns may change: an amount never.
        await using var tx2 = await cn.BeginTransactionAsync();
        await cn.ExecuteAsync("select set_config('boekhouding.retention_erase', 'on', true)", transaction: tx2);
        var ex2 = await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync("update journal_line set debit = debit + 1 where workspace_id=@ws::uuid and debit > 0", new { ws = c.WorkspaceId }, tx2));
        Assert.Equal("P0001", ex2.SqlState);
        await tx2.RollbackAsync();

        // An erased party cannot be filled in again outside the job.
        await Jobs.RunOnce(root, Jobs.Retention, new JobOptions(), default, new DateOnly(2033, 1, 1));
        var ex3 = await Assert.ThrowsAsync<PostgresException>(() => cn.ExecuteAsync("update party set name='Terug' where id=@id::uuid", new { id = ids.CustomerA }));
        Assert.Equal("P0001", ex3.SqlState);
    }

    [Fact]
    public async Task Settings_are_owner_only_and_a_hold_needs_a_reason()
    {
        var owner = await Client.NewOwner(f, "retset");
        var bk = await Client.NewOwner(f, "retbk");
        Assert.Equal(200, (await owner.Post("/members", new { email = "eigenaar-retbk@voorbeeld.test", role = "bookkeeper" }, false)).Code);
        var k = bk.As(owner.WorkspaceId);
        var forbidden = X["settings"]!["bookkeeperCannotChange"]!["status"]!.GetValue<int>();
        Assert.Equal(forbidden, (await k.Post("/retention/hold", new { hold = true, reason = "boekenonderzoek" }, false)).Code);
        Assert.Equal(forbidden, (await k.Post("/accounts/4100/retention", new { years = 10 }, false)).Code);
        Assert.Equal(forbidden, (await k.Post($"/purchase-bills/{Guid.NewGuid()}/retention", new { years = 7 }, false)).Code);
        Assert.Equal(200, (await k.Get("/retention")).Code);

        Assert.Equal(X["settings"]!["holdNeedsReason"]!["status"]!.GetValue<int>(), (await owner.Post("/retention/hold", new { hold = true, reason = "ja" }, false)).Code);
        Assert.Equal(422, (await owner.Post("/accounts/4100/retention", new { years = 8 }, false)).Code);
        var set = await owner.Post("/retention/hold", new { hold = true, reason = "bezwaar loopt" }, false);
        Assert.Equal(200, set.Code);
        var ov = await owner.Get("/retention");
        Assert.Equal((true, "bezwaar loopt"), (ov.Path("hold")!.GetValue<bool>(), ov.S("holdReason")));
        Assert.Equal(200, (await owner.Post("/retention/hold", new { hold = false }, false)).Code);
        Assert.False((await owner.Get("/retention")).Path("hold")!.GetValue<bool>());
        Assert.Equal(2, await Scalar<int>("select count(*)::int from audit_event where workspace_id=@ws::uuid and action like 'retention.hold_%'", new { ws = owner.WorkspaceId }));
    }
}
