using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Copying an earlier sales invoice (draft or issued) into a clean new draft.</summary>
public class CopyInvoiceTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    [Fact]
    public async Task Copy_issued_invoice_creates_clean_draft_with_lines_cost_centres_and_fresh_dates()
    {
        var c = await Client.NewOwner(f, "copy");
        var custRes = await c.Post("/customers", new
        {
            name = "Herhaalklant B.V.", addressLine = "Kopieerstraat 5", postalCode = "1011 AB", city = "Amsterdam",
            vatNumber = "NL000012345B01", paymentTermsDays = 14,
        }, false);
        Assert.Equal(201, custRes.Code);
        var cust = custRes.S("id");

        var ccKeep = await c.Post("/cost-centres", new { code = "PROJ1", name = "Project Een" }, false);
        Assert.Equal(201, ccKeep.Code);
        var ccOld = await c.Post("/cost-centres", new { code = "OLD1", name = "Oud Project" }, false);
        Assert.Equal(201, ccOld.Code);
        var defaultCc = (await c.Get("/cost-centres")).Body!.AsArray().Single(x => x!["is_default"]!.GetValue<bool>())!["code"]!.GetValue<string>();

        var srcDraft = await c.Post("/sales-invoices", new
        {
            customerId = cust,
            invoiceDate = "2026-03-02",
            supplyDate = "2026-03-01",
            lines = new[]
            {
                new { description = "Maandelijks onderhoud", quantity = "2", unitPrice = "125.00", vatCode = "NL_HIGH_21", costCentre = "PROJ1" },
                new { description = "Supporturen", quantity = "1.5", unitPrice = "80.00", vatCode = "NL_LOW_9", costCentre = "OLD1" },
            },
        }, false);
        Assert.Equal(201, srcDraft.Code);
        var srcId = srcDraft.S("id");
        var issued = await c.Post($"/sales-invoices/{srcId}/issue");
        Assert.Equal(200, issued.Code);
        var srcNumber = issued.S("number");

        // Deactivate OLD1 so the copy must fall back to the workspace default cost centre for line 2.
        var deactivate = await c.Send(HttpMethod.Patch, $"/cost-centres/{ccOld.S("id")}", new { isActive = false });
        Assert.Equal(200, deactivate.Code);

        var trialBefore = (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!["rows"]!.ToJsonString();

        var key = "copy-issued-1";
        var copied = await c.Post($"/sales-invoices/{srcId}/copy", new { invoiceDate = "2026-06-01" }, key);
        Assert.True(copied.Code == 201, copied.Body?.ToJsonString());
        Assert.Equal("false", copied.Header("Idempotent-Replayed"));
        Assert.Equal(srcId, copied.S("copiedFromId"));
        var copyId = copied.S("id");
        Assert.NotEqual(srcId, copyId);

        // Same Idempotency-Key replays the same draft without creating a second one.
        var replay = await c.Post($"/sales-invoices/{srcId}/copy", new { invoiceDate = "2026-06-01" }, key);
        Assert.Equal(201, replay.Code);
        Assert.Equal("true", replay.Header("Idempotent-Replayed"));
        Assert.Equal(copyId, replay.S("id"));

        var detail = await c.Get($"/sales-invoices/{copyId}");
        Assert.Equal(200, detail.Code);
        Assert.Equal("draft", detail.S("status"));
        Assert.Equal("invoice", detail.S("kind"));
        Assert.Equal("concept", detail.S("display_status"));
        Assert.Null(detail.Path("number"));
        Assert.Null(detail.Path("issued_at"));
        Assert.Null(detail.Path("journal_entry_id"));
        Assert.Null(detail.Path("pdf_document_id"));
        Assert.Null(detail.Path("snapshot"));
        Assert.Equal("2026-06-01", detail.S("invoice_date"));
        Assert.Equal("2026-06-01", detail.S("supply_date"));
        Assert.Equal("2026-06-15", detail.S("due_date")); // 14-day customer payment terms
        Assert.Equal("370.00", detail.S("net_total"));
        Assert.Equal("63.30", detail.S("vat_total"));
        Assert.Equal("433.30", detail.S("gross_total"));

        var lines = detail.Path("lines")!.AsArray();
        Assert.Equal(2, lines.Count);
        Assert.Equal("Maandelijks onderhoud", lines[0]!["description"]!.GetValue<string>());
        Assert.Equal("PROJ1", lines[0]!["cost_centre"]!.GetValue<string>());
        Assert.Equal("Supporturen", lines[1]!["description"]!.GetValue<string>());
        Assert.Equal(defaultCc, lines[1]!["cost_centre"]!.GetValue<string>());

        // Copying a draft creates no ledger postings.
        var trialAfter = (await c.Get("/reports/trial-balance?from=2026-01-01&to=2026-12-31")).Body!["rows"]!.ToJsonString();
        Assert.Equal(trialBefore, trialAfter);

        // Audit log records the source invoice.
        var audit = (await c.Get("/audit-events")).Body!.AsArray().Single(e => e!["action"]!.GetValue<string>() == "invoice.draft_copied")!;
        Assert.Equal(srcId, audit["data"]!["sourceInvoiceId"]!.GetValue<string>());
        Assert.Equal(srcNumber, audit["data"]!["sourceNumber"]!.GetValue<string>());

        // Copying a draft invoice with an empty body also works, and the copy can be edited and issued.
        var copyOfDraft = await c.Send(HttpMethod.Post, $"/sales-invoices/{copyId}/copy", null, new() { ["Idempotency-Key"] = "copy-draft-empty-body" });
        Assert.True(copyOfDraft.Code == 201, copyOfDraft.Body?.ToJsonString());
        var copyOfDraftId = copyOfDraft.S("id");
        Assert.NotEqual(copyId, copyOfDraftId);

        var issuedCopy = await c.Post($"/sales-invoices/{copyId}/issue");
        Assert.True(issuedCopy.Code == 200, issuedCopy.Body?.ToJsonString());
        Assert.NotEqual(srcNumber, issuedCopy.S("number"));
    }

    [Fact]
    public async Task Copy_refuses_credit_notes_opening_items_erased_records_viewers_and_other_workspaces()
    {
        var c = await Client.NewOwner(f, "copyref");
        var cust = await c.Customer();
        var issued = await c.IssuedInvoice(cust);

        // Credit note cannot be copied.
        var cn = await c.Post($"/sales-invoices/{issued.Id}/credit", new { date = "2026-03-10", reason = "Geannuleerd" });
        Assert.Equal(200, cn.Code);
        var copyCn = await c.Post($"/sales-invoices/{cn.S("id")}/copy", new { });
        Assert.Equal(409, copyCn.Code);
        Assert.Equal("NOT_COPYABLE", copyCn.S("code"));

        // Opening item cannot be copied.
        var open = await c.Post("/opening-items/customers", new { customerId = cust, number = "OLD-001", invoiceDate = "2025-12-20", dueDate = "2026-01-19", amount = "100.00" });
        Assert.Equal(201, open.Code);
        var copyOpen = await c.Post($"/sales-invoices/{open.S("id")}/copy", new { });
        Assert.Equal(409, copyOpen.Code);
        Assert.Equal("NOT_COPYABLE", copyOpen.S("code"));

        // Invalid date and missing Idempotency-Key are refused.
        Assert.Equal(422, (await c.Post($"/sales-invoices/{issued.Id}/copy", new { invoiceDate = "01-06-2026" })).Code);
        Assert.Equal(422, (await c.Post($"/sales-invoices/{issued.Id}/copy", new { }, false)).Code);

        // Other workspace gets 404; viewer in the same workspace gets 403.
        var other = await Client.NewOwner(f, "copyother");
        Assert.Equal(404, (await other.Post($"/sales-invoices/{issued.Id}/copy", new { })).Code);
        Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-copyother@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(403, (await other.As(c.WorkspaceId).Post($"/sales-invoices/{issued.Id}/copy", new { })).Code);

        // Erased invoice and erased customer cannot be copied.
        var issued2 = await c.IssuedInvoice(cust, "2026-03-04");
        await using var conn = new NpgsqlConnection(TestDb.AdminConnString);
        await conn.OpenAsync();
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await conn.ExecuteAsync("select set_config('boekhouding.retention_erase', 'on', true)", transaction: tx);
            await conn.ExecuteAsync("update sales_invoice set erased_at=now() where id=@id::uuid", new { id = issued.Id }, tx);
            await tx.CommitAsync();
        }
        var copyErasedInv = await c.Post($"/sales-invoices/{issued.Id}/copy", new { });
        Assert.Equal(409, copyErasedInv.Code);
        Assert.Equal("INVOICE_ERASED", copyErasedInv.S("code"));

        await conn.ExecuteAsync("update party set erased_at=now() where id=@id::uuid", new { id = cust });
        var copyErasedCust = await c.Post($"/sales-invoices/{issued2.Id}/copy", new { });
        Assert.Equal(409, copyErasedCust.Code);
        Assert.Equal("PARTY_ERASED", copyErasedCust.S("code"));
    }
}
