using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

public sealed record JobOptions(bool Enabled = true, int PollSeconds = 30, int CleanupMinutes = 60, int PdfRetryMinutes = 5, int PdfMaxAttempts = 10, int PdfBatch = 50, int RetentionMinutes = 1440, int RecurringMinutes = 60)
{
    public static JobOptions From(IConfiguration c) => new(
        c.GetValue("Jobs:Enabled", true), c.GetValue("Jobs:PollSeconds", 30), c.GetValue("Jobs:CleanupMinutes", 60),
        c.GetValue("Jobs:PdfRetryMinutes", 5), c.GetValue("Jobs:PdfMaxAttempts", 10), c.GetValue("Jobs:PdfBatch", 50), c.GetValue("Jobs:RetentionMinutes", 1440), c.GetValue("Jobs:RecurringMinutes", 60));
}

public sealed record JobResult(string Job, int Processed, int Failed, string Detail);

/// <summary>
/// Background jobs. Each job is idempotent and runs under a PostgreSQL advisory lock, so with several app instances
/// only one runs a given job at a time; the others skip that round. Every run is logged in job_run.
/// </summary>
public static class Jobs
{
    public const string Cleanup = "cleanup", PdfRetry = "pdf_retry", Retention = "retention", InvoiceMail = "invoice_mail", RecurringInvoice = "recurring_invoice", PartyErasure = "party_erasure";
    public static readonly string[] All = [PdfRetry, InvoiceMail, PartyErasure, RecurringInvoice, Cleanup, Retention];

    /// <summary>Runs one job now, or returns null if another instance holds its lock.</summary>
    /// <param name="today">Dutch date for the retention and recurring_invoice jobs; tests pass a date in the future.</param>
    /// <param name="mailer">Needed by the invoice_mail job only.</param>
    public static async Task<JobResult?> RunOnce(Db db, string job, JobOptions o, CancellationToken ct = default, DateOnly? today = null, IMailer? mailer = null)
    {
        await using var lockConn = await db.OpenAsync();
        if (!await lockConn.ExecuteScalarAsync<bool>("select pg_try_advisory_lock(hashtext('boekhouding.job.' || @job))", new { job })) return null;
        long runId = 0;
        try
        {
            runId = await lockConn.ExecuteScalarAsync<long>("insert into job_run (job) values (@job) returning id", new { job });
            var r = job switch
            {
                Cleanup => await RunCleanup(db),
                PdfRetry => await RunPdfRetry(db, o, ct),
                Retention => await Modules.Retention.Run(db, today ?? Domain.InvoiceDeadline.DutchToday(), ct),
                RecurringInvoice => await RecurringInvoices.Run(db, today ?? Domain.InvoiceDeadline.DutchToday(), ct),
                InvoiceMail => await Modules.InvoiceMail.Run(db, mailer ?? throw new ArgumentNullException(nameof(mailer)), ct),
                PartyErasure => await Modules.PartyErasure.Run(db, ct),
                _ => throw new ArgumentException($"Unknown job {job}"),
            };
            await lockConn.ExecuteAsync("update job_run set finished_at=now(), ok=@ok, processed=@p, failed=@f, detail=@d where id=@runId",
                new { runId, ok = r.Failed == 0, p = r.Processed, f = r.Failed, d = r.Detail });
            return r;
        }
        catch (Exception e)
        {
            if (runId != 0)
                await lockConn.ExecuteAsync("update job_run set finished_at=now(), ok=false, detail=@d where id=@runId", new { runId, d = Trim($"{e.GetType().Name}: {e.Message}") });
            throw;
        }
        finally
        {
            await lockConn.ExecuteAsync("select pg_advisory_unlock(hashtext('boekhouding.job.' || @job))", new { job });
        }
    }

    static string Trim(string s) => s.Length <= 500 ? s : s[..500];

    /// <summary>Removes expired technical rows. Financial records are never touched here; see the retention job.</summary>
    static async Task<JobResult> RunCleanup(Db db)
    {
        await using var c = await db.OpenAsync();
        var sessions = await c.ExecuteAsync("delete from user_session where expires_at < now()");
        var challenges = await c.ExecuteAsync("delete from mfa_challenge where expires_at < now()");
        var throttle = await c.ExecuteAsync("delete from auth_throttle where coalesce(locked_until, window_start) < now() - interval '1 day'");
        var setups = await c.ExecuteAsync("delete from user_mfa where enabled_at is null and created_at < now() - interval '1 day'");
        var runs = await c.ExecuteAsync("delete from job_run where started_at < now() - interval '30 days'");
        // Unused invitations hold an e-mail address: remove them 30 days after they expire.
        // invitation is workspace data (row-level security): one workspace at a time.
        foreach (var ws in await db.WorkspaceIdsAsync())
        {
            await using var wc = await db.ForWorkspace(ws).OpenAsync();
            await wc.ExecuteAsync("delete from invitation where workspace_id=@ws and accepted_at is null and expires_at < now() - interval '30 days'", new { ws });
        }
        await c.ExecuteAsync("delete from owner_invitation where accepted_at is null and expires_at < now() - interval '30 days'; delete from password_reset where expires_at < now() - interval '1 day'");
        var total = sessions + challenges + throttle + setups + runs;
        return new(Cleanup, total, 0, $"sessions {sessions}, mfa challenges {challenges}, login counters {throttle}, unfinished mfa setups {setups}, job runs {runs}");
    }

    /// <summary>
    /// Creates PDFs that failed at issue time. A failing invoice is retried with exponential backoff (2^n minutes, at most a day)
    /// up to PdfMaxAttempts; after that it stays in pdf_retry with its last error for an administrator.
    /// </summary>
    static async Task<JobResult> RunPdfRetry(Db db, JobOptions o, CancellationToken ct)
    {
        // Row-level security shows one workspace at a time, so the due invoices are collected per workspace.
        var due = new List<(Guid Ws, Guid Id, Guid User, DateTime IssuedAt)>();
        foreach (var w in await db.WorkspaceIdsAsync())
        {
            if (ct.IsCancellationRequested) break;
            await using var c = await db.ForWorkspace(w).OpenAsync();
            due.AddRange(await c.QueryAsync<(Guid, Guid, Guid, DateTime)>(
                """
                select i.workspace_id, i.id, i.issued_by, i.issued_at from sales_invoice i
                  left join pdf_retry r on r.workspace_id = i.workspace_id and r.invoice_id = i.id
                 where i.workspace_id = @w and i.status = 'issued' and i.kind in ('invoice','credit_note') and i.pdf_document_id is null and i.erased_at is null and i.issued_by is not null
                   and coalesce(r.attempts, 0) < @max and coalesce(r.next_try_at, '-infinity') <= now()
                 order by i.issued_at limit @batch
                """, new { w, max = o.PdfMaxAttempts, batch = o.PdfBatch }));
        }
        due = due.OrderBy(d => d.IssuedAt).Take(o.PdfBatch).ToList();
        int ok = 0, failed = 0;
        foreach (var (ws, id, user, _) in due)
        {
            if (ct.IsCancellationRequested) break;
            // The invoice's workspace, as the user who issued it (audit trail), under row-level security.
            var ctx = new Ctx(db.ForWorkspace(ws), user, ws, "owner", "job:pdf_retry");
            try
            {
                await Sales.EnsurePdf(ctx, id);
                await using var c = await db.ForWorkspace(ws).OpenAsync();
                await c.ExecuteAsync("delete from pdf_retry where workspace_id=@ws and invoice_id=@id", new { ws, id });
                ok++;
            }
            catch (Exception e)
            {
                failed++;
                await using var c = await db.ForWorkspace(ws).OpenAsync();
                await c.ExecuteAsync(
                    """
                    insert into pdf_retry (workspace_id, invoice_id, attempts, next_try_at, last_error) values (@ws, @id, 1, now() + interval '2 minutes', @err)
                    on conflict (workspace_id, invoice_id) do update set attempts = pdf_retry.attempts + 1,
                      next_try_at = now() + make_interval(mins => least(power(2, pdf_retry.attempts + 1)::int, 1440)), last_error = excluded.last_error
                    """, new { ws, id, err = Trim($"{e.GetType().Name}: {e.Message}") });
            }
        }
        return new(PdfRetry, ok, failed, $"{due.Count} due, {ok} created, {failed} failed");
    }
}

/// <summary>Runs the jobs on their intervals inside the web process. Disabled with Jobs:Enabled=false (tests run jobs directly).</summary>
public sealed class JobRunner(Db db, JobOptions o, IMailer mailer, ILogger<JobRunner> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var last = new Dictionary<string, DateTime>();
        var every = new Dictionary<string, TimeSpan> { [Jobs.PdfRetry] = TimeSpan.FromMinutes(o.PdfRetryMinutes), [Jobs.Cleanup] = TimeSpan.FromMinutes(o.CleanupMinutes), [Jobs.Retention] = TimeSpan.FromMinutes(o.RetentionMinutes), [Jobs.RecurringInvoice] = TimeSpan.FromMinutes(o.RecurringMinutes), [Jobs.InvoiceMail] = TimeSpan.Zero, [Jobs.PartyErasure] = TimeSpan.Zero };
        while (!stop.IsCancellationRequested)
        {
            foreach (var job in Jobs.All)
            {
                if (last.TryGetValue(job, out var t) && DateTime.UtcNow - t < every[job]) continue;
                try
                {
                    // Every poll, but only a run with something to do is logged in job_run.
                    if (job == Jobs.PartyErasure && !await PartyErasure.HasWork(db)) continue;
                    if (job == Jobs.InvoiceMail && (!mailer.Enabled || !await InvoiceMail.HasWork(db))) continue;
                    var r = await Jobs.RunOnce(db, job, o, stop, mailer: mailer);
                    last[job] = DateTime.UtcNow;
                    if (r is { Failed: > 0 }) log.LogWarning("Job {Job}: {Detail}", r.Job, r.Detail);
                    else if (r is { Processed: > 0 }) log.LogInformation("Job {Job}: {Detail}", r.Job, r.Detail);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception e) { log.LogError("Job {Job} failed: {Type} {Message}", job, e.GetType().Name, e.Message); last[job] = DateTime.UtcNow; }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(o.PollSeconds), stop); } catch (OperationCanceledException) { return; }
        }
    }
}
