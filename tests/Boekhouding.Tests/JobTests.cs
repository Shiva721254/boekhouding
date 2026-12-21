using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Background jobs: PDF retry with backoff, cleanup of expired technical rows, one instance per job, and the hosted runner.</summary>
public class JobTests : IAsyncLifetime
{
    AppFactory f = null!;
    NpgsqlDataSource source = null!;
    Db root = null!;   // the app's own login, as the job runner uses it
    NpgsqlDataSource adminSource = null!;
    Db admin = null!;  // the tests' look behind the app
    static readonly JobOptions Options = new();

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

    async Task Sql(string sql, object? args = null) { await using var c = await admin.OpenAsync(); await c.ExecuteAsync(sql, args); }
    async Task<T> Scalar<T>(string sql, object? args = null) { await using var c = await admin.OpenAsync(); return (await c.ExecuteScalarAsync<T>(sql, args))!; }

    /// <summary>Simulates a PDF that failed at issue time (and optionally a broken snapshot), bypassing the freeze trigger as superuser.</summary>
    async Task BreakPdf(string invoiceId, bool breakSnapshot = false) => await Sql(
        $"""
        alter table sales_invoice disable trigger sales_invoice_protect;
        update sales_invoice set pdf_document_id = null{(breakSnapshot ? ", snapshot = '{}'::jsonb" : "")} where id = @id::uuid;
        alter table sales_invoice enable trigger sales_invoice_protect;
        """, new { id = invoiceId });

    [Fact]
    public async Task Missing_pdf_is_created_and_the_run_is_logged()
    {
        var c = await Client.NewOwner(f, "job");
        var inv = await c.IssuedInvoice(await c.Customer());
        await BreakPdf(inv.Id);
        Assert.Null(await Scalar<Guid?>("select pdf_document_id from sales_invoice where id=@id::uuid", new { id = inv.Id }));

        var r = await Jobs.RunOnce(root, Jobs.PdfRetry, Options);
        Assert.Equal((1, 0), (r!.Processed, r.Failed));
        Assert.NotNull(await Scalar<Guid?>("select pdf_document_id from sales_invoice where id=@id::uuid", new { id = inv.Id }));
        Assert.Equal(200, (await c.Get($"/sales-invoices/{inv.Id}/pdf")).Code);
        Assert.Equal((true, 1), (await Scalar<bool>("select ok from job_run where job='pdf_retry' order by id desc limit 1"),
            await Scalar<int>("select processed from job_run where job='pdf_retry' order by id desc limit 1")));
        // Audited as the user who issued the invoice.
        Assert.Contains((await c.Get("/audit-events")).Body!.AsArray(), a => a!["action"]!.GetValue<string>() == "invoice.pdf_stored");
        // Nothing left to do: idempotent.
        Assert.Equal(0, (await Jobs.RunOnce(root, Jobs.PdfRetry, Options))!.Processed);
    }

    [Fact]
    public async Task Failing_pdf_backs_off_and_stops_after_the_maximum()
    {
        var c = await Client.NewOwner(f, "jobfail");
        var inv = await c.IssuedInvoice(await c.Customer());
        await BreakPdf(inv.Id, breakSnapshot: true);

        var r1 = await Jobs.RunOnce(root, Jobs.PdfRetry, Options);
        Assert.Equal((0, 1), (r1!.Processed, r1.Failed));
        Assert.Equal(1, await Scalar<int>("select attempts from pdf_retry"));
        Assert.InRange(await Scalar<double>("select extract(epoch from next_try_at - now()) from pdf_retry"), 100, 130); // about 2 minutes
        Assert.False(await Scalar<bool>("select ok from job_run order by id desc limit 1"));
        Assert.NotEmpty(await Scalar<string>("select last_error from pdf_retry"));

        // Not due yet: skipped.
        Assert.Equal("0 due, 0 created, 0 failed", (await Jobs.RunOnce(root, Jobs.PdfRetry, Options))!.Detail);
        await Sql("update pdf_retry set next_try_at = now() - interval '1 second'");
        await Jobs.RunOnce(root, Jobs.PdfRetry, Options);
        Assert.Equal(2, await Scalar<int>("select attempts from pdf_retry"));
        Assert.InRange(await Scalar<double>("select extract(epoch from next_try_at - now()) from pdf_retry"), 220, 250); // about 4 minutes

        // At the maximum it is no longer picked up (left for an administrator, with the last error).
        await Sql("update pdf_retry set attempts = @max, next_try_at = now() - interval '1 second'", new { max = Options.PdfMaxAttempts });
        Assert.Equal("0 due, 0 created, 0 failed", (await Jobs.RunOnce(root, Jobs.PdfRetry, Options))!.Detail);
    }

    [Fact]
    public async Task Cleanup_removes_only_expired_technical_rows()
    {
        var c = await Client.NewOwner(f, "jobclean");
        var user = await Scalar<Guid>("select id from app_user where email='eigenaar-jobclean@voorbeeld.test'");
        await Sql(
            """
            insert into user_session (token_hash, user_id, csrf_token, expires_at) values ('verlopen', @user, 'x', now() - interval '1 minute');
            insert into mfa_challenge (token_hash, user_id, expires_at) values ('verlopen', @user, now() - interval '1 minute');
            insert into mfa_challenge (token_hash, user_id, expires_at) values ('geldig', @user, now() + interval '5 minutes');
            insert into auth_throttle (key, failures, window_start) values ('oud', 1, now() - interval '2 days'), ('recent', 1, now());
            insert into job_run (job, started_at) values ('cleanup', now() - interval '31 days');
            """, new { user });
        var journalBefore = await Scalar<long>("select count(*) from journal_entry");

        var r = await Jobs.RunOnce(root, Jobs.Cleanup, Options);
        Assert.Equal(4, r!.Processed);
        Assert.Equal(0, await Scalar<long>("select count(*) from user_session where token_hash='verlopen'"));
        Assert.Equal(new[] { "geldig" }, (await QueryList("select token_hash from mfa_challenge")));
        Assert.Equal(new[] { "recent" }, (await QueryList("select key from auth_throttle")));
        Assert.Equal(journalBefore, await Scalar<long>("select count(*) from journal_entry"));
        Assert.Equal(200, (await c.Get("/customers")).Code); // the live session still works
    }

    async Task<string[]> QueryList(string sql) { await using var c = await admin.OpenAsync(); return (await c.QueryAsync<string>(sql)).ToArray(); }

    [Fact]
    public async Task Only_one_instance_runs_a_job_at_a_time()
    {
        await Client.NewOwner(f, "joblock"); // migrations
        await using var other = await root.OpenAsync();
        Assert.True(await other.ExecuteScalarAsync<bool>("select pg_try_advisory_lock(hashtext('boekhouding.job.cleanup'))"));
        Assert.Null(await Jobs.RunOnce(root, Jobs.Cleanup, Options));
        Assert.NotNull(await Jobs.RunOnce(root, Jobs.PdfRetry, Options)); // other jobs are not blocked
        await other.ExecuteAsync("select pg_advisory_unlock(hashtext('boekhouding.job.cleanup'))");
        Assert.NotNull(await Jobs.RunOnce(root, Jobs.Cleanup, Options));
    }

    [Fact]
    public async Task Hosted_runner_creates_a_missing_pdf_on_its_own()
    {
        var c = await Client.NewOwner(f, "jobhost");
        var inv = await c.IssuedInvoice(await c.Customer());
        await BreakPdf(inv.Id);
        await using var running = new AppFactory(settings: new() { ["Jobs:Enabled"] = "true", ["Jobs:PollSeconds"] = "1" });
        running.CreateClient(); // starts the host and its background service
        for (var i = 0; i < 50 && await Scalar<Guid?>("select pdf_document_id from sales_invoice where id=@id::uuid", new { id = inv.Id }) is null; i++)
            await Task.Delay(200);
        Assert.NotNull(await Scalar<Guid?>("select pdf_document_id from sales_invoice where id=@id::uuid", new { id = inv.Id }));
    }
}
