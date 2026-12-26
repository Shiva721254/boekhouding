using System.Text.Json.Nodes;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Sending invoices by e-mail, checked against tests/fixtures/invoice-email.expected.json. No real mail is sent.</summary>
public class InvoiceEmailTests : IAsyncLifetime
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

    static readonly JsonNode X = Fixture.InvoiceEmail;
    static readonly string To = Fixture.S("customerEmail", X), ReplyTo = Fixture.S("replyTo", X);

    async Task Sql(string sql, object? args = null) { await using var c = await admin.OpenAsync(); await c.ExecuteAsync(sql, args); }
    async Task<T> Scalar<T>(string sql, object? args = null) { await using var c = await admin.OpenAsync(); return (await c.ExecuteScalarAsync<T>(sql, args))!; }
    async Task<JobResult> RunJob() => (await Jobs.RunOnce(root, Jobs.InvoiceMail, new JobOptions(), mailer: f.Mail))!;
    static Task<Res> Mail(Client c, string invoiceId, string? to = null, string? key = null) => c.Post($"/sales-invoices/{invoiceId}/email", new { to = to ?? To }, key);
    static async Task<JsonNode> LastMail(Client c, string invoiceId) => (await c.Get($"/sales-invoices/{invoiceId}")).Body!["emails"]!.AsArray().Last()!;

    async Task<(Client C, string Customer, string Invoice)> Ready()
    {
        var c = await Client.NewOwner(f);
        var cust = await c.Customer();
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/customers/{cust}", new { email = To })).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Put, "/invoice-reply-to", new { replyTo = ReplyTo })).Code);
        return (c, cust, (await c.IssuedInvoice(cust)).Id);
    }

    static Task<Res> Remind(Client c, string invoiceId, string amount, string? key = null) => c.Post($"/sales-invoices/{invoiceId}/reminder", new { to = To, amountDue = amount }, key);

    async Task Pay(Client c, string invoiceId, string amount)
    {
        var item = await c.Receipt(amount.Replace('.', ','));
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = item["id"]!.GetValue<string>(), allocations = new[] { new { invoiceId, amount } } })).Code);
    }

    [Fact]
    public async Task Reminder_states_what_is_still_owed_and_waits_a_week()
    {
        var x = Fixture.PaymentReminder;
        var (c, _, inv) = await Ready();
        await Pay(c, inv, Fixture.S("receipt", x));
        Assert.Equal("AMOUNT_CHANGED", (await Remind(c, inv, "1210.00")).S("code")); // the screen was open before the payment
        var r = await Remind(c, inv, Fixture.S("outstanding", x));
        Assert.True(r.Code == 202, r.Body?.ToJsonString());
        Assert.Equal("1 sent, 0 to retry, 0 failed", (await RunJob()).Detail);
        AssertMessage(Assert.Single(f.Mail.Sent), x, (await c.Get($"/sales-invoices/{inv}/pdf")).Raw);
        var m = await LastMail(c, inv);
        Assert.Equal(("reminder", "sent", Fixture.S("outstanding", x)), (m["kind"]!.GetValue<string>(), m["status"]!.GetValue<string>(), m["amount_due"]!.GetValue<string>()));
        Assert.Contains((await c.Get("/audit-events")).Body!.AsArray(), e => e!["action"]!.GetValue<string>() == "invoice.reminded");

        Assert.Equal("REMINDER_TOO_SOON", (await Remind(c, inv, "726.00")).S("code"));
        Assert.Equal(202, (await Mail(c, inv)).Code); // the invoice itself may still be sent again
        await RunJob();
        async Task Age(int days) => await Sql("alter table invoice_email disable trigger invoice_email_guard; update invoice_email set requested_at = now() - make_interval(days => @days) + interval '1 minute'; alter table invoice_email enable trigger invoice_email_guard", new { days });
        await Age(x["rules"]!["daysBetween"]!.GetValue<int>());
        Assert.Equal("REMINDER_TOO_SOON", (await Remind(c, inv, "726.00")).S("code"));
        await Age(x["rules"]!["daysBetween"]!.GetValue<int>() + 1);
        Assert.Equal(202, (await Remind(c, inv, "726.00")).Code);
    }

    [Fact]
    public async Task Reminder_is_not_sent_when_the_customer_paid_in_the_meantime()
    {
        var (c, _, inv) = await Ready();
        Assert.Equal(202, (await Remind(c, inv, "1210.00")).Code);
        await Pay(c, inv, "1210.00");
        Assert.Equal(1, (await RunJob()).Failed);
        Assert.Empty(f.Mail.Sent);
        Assert.Equal("changed", (await LastMail(c, inv))["failure"]!.GetValue<string>());
        Assert.Equal("NOTHING_DUE", (await Remind(c, inv, "0.00")).S("code"));
    }

    [Fact]
    public async Task Reminder_only_after_the_due_date_and_only_for_invoices()
    {
        var today = Sales.Today();
        var c = await Client.NewOwner(f, biz: new() { ["fiscalYear"] = int.Parse(today[..4]) });
        var cust = await c.Customer();
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/customers/{cust}", new { email = To, paymentTermsDays = 0 })).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Put, "/invoice-reply-to", new { replyTo = ReplyTo })).Code);
        var inv = (await c.IssuedInvoice(cust, today)).Id;
        Assert.Equal(today, (await c.Get($"/sales-invoices/{inv}")).S("due_date"));
        Assert.Equal("NOT_OVERDUE", (await Remind(c, inv, "1210.00")).S("code")); // due today is not late yet
        var credit = (await c.Post($"/sales-invoices/{inv}/credit", new { date = today, reason = "Niet geleverd" })).S("id");
        Assert.Equal("NOT_REMINDABLE", (await Remind(c, credit, "-1210.00")).S("code"));

        var other = await Client.NewOwner(f, "remother");
        Assert.Equal(404, (await Remind(other, inv, "1210.00")).Code);
        Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-remother@voorbeeld.test", role = "viewer" }, false)).Code);
        Assert.Equal(403, (await Remind(other.As(c.WorkspaceId), inv, "1210.00")).Code);
    }

    static void AssertMessage(MailMessage m, JsonNode expected, byte[] pdf)
    {
        Assert.Equal((To, ReplyTo, expected["subject"]!.GetValue<string>()), (m.To, m.ReplyTo, m.Subject));
        foreach (var line in expected["bodyContains"]!.AsArray()) Assert.Contains(line!.GetValue<string>() + "\n", m.Body);
        foreach (var text in expected["bodyExcludes"]?.AsArray() ?? []) Assert.DoesNotContain(text!.GetValue<string>(), m.Body);
        Assert.Equal(expected["attachment"]!.GetValue<string>(), m.Attachment!.FileName);
        Assert.Equal(pdf, m.Attachment.Pdf);
    }

    [Fact]
    public async Task Invoice_and_credit_note_are_sent_once_with_the_stored_pdf()
    {
        var (c, cust, inv) = await Ready();
        var key = $"t-{Guid.NewGuid()}";
        var r = await Mail(c, inv, key: key);
        Assert.True(r.Code == 202, r.Body?.ToJsonString());
        Assert.Equal("true", (await Mail(c, inv, key: key)).Header("Idempotent-Replayed")); // a network retry
        Assert.Equal("EMAIL_PENDING", (await Mail(c, inv)).S("code"));                       // a second click
        Assert.Empty(f.Mail.Sent); // the request only queues

        // The customer's name changes before the job runs: the message still follows the issued invoice.
        Assert.Equal(200, (await c.Send(HttpMethod.Patch, $"/customers/{cust}", new { name = "Nieuwe Naam B.V." })).Code);
        Assert.Equal((1, 0), ((await RunJob()).Processed, (await RunJob()).Processed));
        AssertMessage(Assert.Single(f.Mail.Sent), X["invoice"]!, (await c.Get($"/sales-invoices/{inv}/pdf")).Raw);
        Assert.Equal(("sent", To), ((await LastMail(c, inv))["status"]!.GetValue<string>(), (await LastMail(c, inv))["recipient"]!.GetValue<string>()));

        var credit = (await c.Post($"/sales-invoices/{inv}/credit", new { date = "2026-03-10", reason = "Niet geleverd" })).S("id");
        Assert.Equal(202, (await Mail(c, credit)).Code);
        await RunJob();
        Assert.Equal(2, f.Mail.Sent.Count);
        AssertMessage(f.Mail.Sent.Last(), X["creditNote"]!, (await c.Get($"/sales-invoices/{credit}/pdf")).Raw);

        var log = (await c.Get("/audit-events")).Body!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Equal((2, 2), (log.Count(a => a == "invoice.email_queued"), log.Count(a => a == "invoice.emailed")));
        // Sending again on purpose is allowed once the first message is finished.
        Assert.Equal(202, (await Mail(c, inv)).Code);
    }

    [Fact]
    public async Task Only_certain_temporary_failures_are_retried()
    {
        var (c, _, inv) = await Ready();
        f.Mail.Fail = new MailNotAcceptedException(true, new IOException("mail server down"));
        Assert.Equal(202, (await Mail(c, inv)).Code);
        foreach (var wait in X["retry"]!["waitMinutes"]!.AsArray())
        {
            Assert.Equal("0 sent, 1 to retry, 0 failed", (await RunJob()).Detail);
            Assert.InRange(await Scalar<double>("select extract(epoch from next_try_at - now()) from invoice_email"), wait!.GetValue<int>() * 60 - 20, wait.GetValue<int>() * 60);
            Assert.Equal("0 sent, 0 to retry, 0 failed", (await RunJob()).Detail); // not due yet
            await Sql("update invoice_email set next_try_at = now()");
        }
        Assert.Equal(1, (await RunJob()).Failed);
        var m = await LastMail(c, inv);
        Assert.Equal(("failed", "temporary", X["retry"]!["maxAttempts"]!.GetValue<int>()), (m["status"]!.GetValue<string>(), m["failure"]!.GetValue<string>(), m["attempts"]!.GetValue<int>()));

        foreach (var (error, failure) in new (Exception, string)[] { (new MailNotAcceptedException(false, new IOException("no such mailbox")), "refused"),
                     (new MailNotAcceptedException(true, new MailKit.Security.AuthenticationException("535: Authentication credentials invalid"), login: true), "login"), (new IOException("connection lost while sending"), "unknown") })
        {
            f.Mail.Fail = error;
            Assert.Equal(202, (await Mail(c, inv)).Code);
            Assert.Equal(1, (await RunJob()).Failed);
            Assert.Equal(failure, (await LastMail(c, inv))["failure"]!.GetValue<string>());
        }
        // A wrong mailbox password is not retried for half an hour, and the logbook says why it failed.
        var failed = (await c.Get("/audit-events")).Body!.AsArray().Where(e => e!["action"]!.GetValue<string>() == "invoice.email_failed").Select(e => e!.ToJsonString()).ToList();
        Assert.Contains(failed, e => e.Contains("Authentication credentials invalid") && e.Contains("\"login\""));

        // The app stopped while sending: never sent again by itself.
        f.Mail.Fail = null;
        Assert.Equal(202, (await Mail(c, inv)).Code);
        await Sql("update invoice_email set status='sending' where status='queued'");
        Assert.True(await InvoiceMail.HasWork(root));
        Assert.Equal(1, (await RunJob()).Failed);
        Assert.Equal("unknown", (await LastMail(c, inv))["failure"]!.GetValue<string>());
        Assert.Empty(f.Mail.Sent);
        Assert.False(await InvoiceMail.HasWork(root));
    }

    [Fact]
    public async Task Refuses_what_should_not_be_sent()
    {
        var c = await Client.NewOwner(f, "mail");
        var cust = await c.Customer();
        var inv = (await c.IssuedInvoice(cust)).Id;
        async Task Refused(string code, Task<Res> request) => Assert.Equal((409, code), ((await request).Code, (await request).S("code")));

        await Refused("CUSTOMER_EMAIL_MISSING", Mail(c, inv));
        // Two addresses in one field would send the invoice to a second mailbox.
        await c.Send(HttpMethod.Patch, $"/customers/{cust}", new { email = "a@klant.test,b@klant.test" });
        await Refused("CUSTOMER_EMAIL_INVALID", Mail(c, inv, "a@klant.test,b@klant.test"));
        await c.Send(HttpMethod.Patch, $"/customers/{cust}", new { email = To });
        await Refused("REPLY_TO_MISSING", Mail(c, inv));
        Assert.Equal(422, (await c.Send(HttpMethod.Put, "/invoice-reply-to", new { replyTo = "Naam <a@b.test>" })).Code);
        Assert.Equal(200, (await c.Send(HttpMethod.Put, "/invoice-reply-to", new { replyTo = ReplyTo })).Code);
        await Refused("CUSTOMER_EMAIL_CHANGED", Mail(c, inv, "oud@klant.test"));
        var draft = await c.Post("/sales-invoices", new { customerId = cust, invoiceDate = "2026-03-03", supplyDate = "2026-03-02", lines = new[] { new { description = "Advies", quantity = "1", unitPrice = "100.00", vatCode = "NL_HIGH_21" } } }, false);
        await Refused("NOT_ISSUED", Mail(c, draft.S("id")));

        // Roles: a viewer cannot send; a bookkeeper can, but cannot change where answers go. Another business sees nothing.
        var other = await Client.NewOwner(f, "mailother");
        Assert.Equal(404, (await Mail(other, inv)).Code);
        foreach (var (role, send) in new[] { ("viewer", 403), ("bookkeeper", 202) })
        {
            Assert.Equal(200, (await c.Post("/members", new { email = "eigenaar-mailother@voorbeeld.test", role }, false)).Code);
            Assert.Equal(send, (await Mail(other.As(c.WorkspaceId), inv)).Code);
            Assert.Equal(403, (await other.As(c.WorkspaceId).Send(HttpMethod.Put, "/invoice-reply-to", new { replyTo = "ander@voorbeeld.test" })).Code);
        }

        // The daily limit, and the record cannot be rewritten afterwards.
        await RunJob();
        await Sql("insert into invoice_email (workspace_id, invoice_id, recipient, reply_to, status, finished_at, requested_by) select workspace_id, invoice_id, recipient, reply_to, 'sent', now(), requested_by from invoice_email, generate_series(2, @n)",
            new { n = X["limits"]!["perWorkspacePerDay"]!.GetValue<int>() });
        Assert.Equal((429, "EMAIL_LIMIT"), ((await Mail(c, inv)).Code, (await Mail(c, inv)).S("code")));
        Assert.Equal("P0001", (await Assert.ThrowsAsync<PostgresException>(() => Sql("update invoice_email set recipient='ander@klant.test'"))).SqlState);
        Assert.Equal("P0001", (await Assert.ThrowsAsync<PostgresException>(() => Sql("delete from invoice_email"))).SqlState);
    }

    [Fact]
    public async Task Without_a_mail_server_the_app_says_so()
    {
        var ctx = new Ctx(root, Guid.NewGuid(), Guid.NewGuid(), "owner", "test");
        var mailer = new NullMailer(Microsoft.Extensions.Logging.Abstractions.NullLogger<NullMailer>.Instance);
        Assert.Equal("MAIL_NOT_CONFIGURED", (await Assert.ThrowsAsync<AppError>(() => InvoiceMail.Send(ctx, Guid.NewGuid(), new(To), mailer.Enabled, "t-no-mail-1"))).Code);
    }
}
