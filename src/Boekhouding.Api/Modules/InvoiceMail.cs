using System.Globalization;
using System.Text;
using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using MimeKit;

namespace Boekhouding.Api.Modules;

public sealed record InvoiceEmailInput(string? To);
public sealed record InvoiceReplyToInput(string? ReplyTo);

/// <summary>
/// Sends an issued invoice or credit note to the customer as a PDF attachment (migration 021). A request queues the
/// message; the invoice_mail job sends it. A message is never sent twice by the system itself: when it is unknown
/// whether the mail server accepted it, the user decides.
/// </summary>
public static class InvoiceMail
{
    public const int MaxAttempts = 5, MaxPerDay = 100;

    /// <summary>Exactly one plain address, with a domain. Refuses lists and display names, so one request reaches one mailbox.</summary>
    static bool IsAddress(string s) =>
        s.Length is > 0 and <= 200 && s.All(ch => ch > ' ' && ch != 127) && MailboxAddress.TryParse(s, out var m) && m.Address == s && s.IndexOf('@') is > 0 and var at && at < s.Length - 1;

    /// <summary>Where customers' answers go. Owner only; an empty text switches invoice e-mail off.</summary>
    public static async Task<object> SetReplyTo(Ctx ctx, InvoiceReplyToInput input)
    {
        ctx.Require(Permission.ManageSettings);
        var to = (input.ReplyTo ?? "").Trim();
        if (to != "" && !IsAddress(to)) throw AppError.Invalid("Vul een geldig e-mailadres in, of laat het leeg.");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var old = await c.QuerySingleAsync<string>("select invoice_reply_to from workspace where id=@ws for update", new { ws = ctx.WorkspaceId }, tx);
            if (old != to)
            {
                await c.ExecuteAsync("update workspace set invoice_reply_to=@to where id=@ws", new { ws = ctx.WorkspaceId, to }, tx);
                await ctx.Audit(c, tx, "workspace.invoice_reply_to_set", "workspace", ctx.WorkspaceId, new { from = old, to });
            }
            return (object)new { replyTo = to };
        });
    }

    /// <summary>
    /// Queues the message to the customer's own address. <c>To</c> is the address the user saw on screen: if the customer
    /// was changed in the meantime, nothing is sent and the user checks again.
    /// </summary>
    public static async Task<Recorded> Send(Ctx ctx, Guid invoiceId, InvoiceEmailInput input, bool mailEnabled, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (!mailEnabled) throw AppError.Conflict("MAIL_NOT_CONFIGURED", "E-mail versturen is op deze server niet ingesteld. Download de PDF en verstuur hem zelf.");
        return await Idempotency.Run(ctx, idemKey, "invoice.email", new { invoiceId, input.To }, async (c, tx) =>
        {
            // The invoice row lock keeps two requests for the same invoice apart.
            var inv = await c.QuerySingleOrDefaultAsync(
                """
                select i.status, i.kind, i.number, i.erased_at, p.email, w.invoice_reply_to from sales_invoice i
                  join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id join workspace w on w.id=i.workspace_id
                 where i.workspace_id=@ws and i.id=@id for update of i
                """, new { ws = ctx.WorkspaceId, id = invoiceId }, tx);
            if (inv is null) throw AppError.NotFound("Factuur niet gevonden");
            if ((string)inv.status != "issued") throw AppError.Conflict("NOT_ISSUED", "Reik de factuur eerst uit; een concept kan niet worden verstuurd.");
            if (inv.erased_at is not null) throw new AppError(410, "ERASED", "De bewaartermijn van deze factuur is verstreken; de PDF is verwijderd.");
            if ((string)inv.kind == "opening_item") throw AppError.Conflict("NO_PDF", "Een openstaande post uit je vorige administratie heeft hier geen PDF; de factuur staat in je oude systeem.");
            string to = inv.email, replyTo = inv.invoice_reply_to;
            if (to == "") throw AppError.Conflict("CUSTOMER_EMAIL_MISSING", "Deze klant heeft nog geen e-mailadres. Vul het in bij Relaties.");
            if (!IsAddress(to)) throw AppError.Conflict("CUSTOMER_EMAIL_INVALID", "Het e-mailadres van deze klant is niet bruikbaar. Verbeter het bij Relaties.");
            if (to != (input.To ?? "").Trim()) throw AppError.Conflict("CUSTOMER_EMAIL_CHANGED", $"Het e-mailadres van deze klant is nu {to}. Controleer het en verstuur opnieuw.");
            if (replyTo == "") throw AppError.Conflict("REPLY_TO_MISSING", "Stel eerst bij Periodes en logboek in op welk e-mailadres klanten kunnen antwoorden.");
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from invoice_email where workspace_id=@ws and invoice_id=@id and status in ('queued','sending'))", new { ws = ctx.WorkspaceId, id = invoiceId }, tx))
                throw AppError.Conflict("EMAIL_PENDING", "Deze factuur wordt al verstuurd.");
            // Protects the sender's reputation if an account is misused. The workspace lock makes the count exact.
            await c.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended('invoice_email:' || @ws, 0))", new { ws = ctx.WorkspaceId.ToString() }, tx);
            if (await c.ExecuteScalarAsync<int>("select count(*)::int from invoice_email where workspace_id=@ws and requested_at > now() - interval '1 day'", new { ws = ctx.WorkspaceId }, tx) >= MaxPerDay)
                throw new AppError(429, "EMAIL_LIMIT", $"Je kunt per dag maximaal {MaxPerDay} facturen e-mailen. Probeer het morgen opnieuw.");
            var emailId = await c.QuerySingleAsync<Guid>(
                "insert into invoice_email (workspace_id, invoice_id, recipient, reply_to, requested_by) values (@ws,@id,@to,@replyTo,@actor) returning id",
                new { ws = ctx.WorkspaceId, id = invoiceId, to, replyTo, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, "invoice.email_queued", "sales_invoice", invoiceId, new { number = (string)inv.number, emailId, to });
            return (202, new { id = emailId, status = "queued", to });
        });
    }

    /// <summary>The message, from the issued snapshot only: it always says the same as the attached PDF.</summary>
    public static MailMessage Compose(JsonElement s, string to, string replyTo, byte[] pdf)
    {
        // Control characters would let a name add lines (or headers) to the message.
        static string Clean(string? v) => new([.. (v ?? "").Select(ch => char.IsControl(ch) ? ' ' : ch)]);
        string G(JsonElement e, string p) => Clean(e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "");
        string D(string iso) => string.Join('-', iso.Split('-').Reverse());
        var credit = G(s, "kind") == "credit_note";
        string number = G(s, "number"), supplier = G(s.GetProperty("supplier"), "name"), iban = G(s.GetProperty("supplier"), "iban");
        var b = new StringBuilder();
        b.Append($"Beste {G(s.GetProperty("customer"), "name")},\n\nHierbij ontvangt u {(credit ? "creditnota" : "factuur")} {number} als PDF-bijlage.\n\n");
        b.Append($"Factuurdatum: {D(G(s, "invoiceDate"))}\n");
        if (credit && G(s, "creditsInvoiceNumber") is { Length: > 0 } original) b.Append($"Correctie op factuur: {original}\n");
        b.Append($"Totaalbedrag: {Money.Euro(decimal.Parse(G(s.GetProperty("totals"), "gross"), CultureInfo.InvariantCulture))}\n");
        if (!credit)
        {
            b.Append($"Vervaldatum: {D(G(s, "dueDate"))}\n");
            if (iban != "") b.Append($"Rekeningnummer: {iban}\n");
            b.Append($"Vermeld bij uw betaling: {number}\n");
        }
        b.Append($"\nHebt u een vraag? Beantwoord dan deze e-mail.\n\nMet vriendelijke groet,\n{supplier}\n");
        return new MailMessage(to, $"{(credit ? "Creditnota" : "Factuur")} {number} van {supplier}", b.ToString())
            { FromName = supplier, ReplyTo = replyTo, Attachment = new MailAttachment($"{number}.pdf", pdf) };
    }

    // ------------------------------------------------------------------ job

    sealed record Due(Guid Ws, Guid Id, Guid InvoiceId, string Recipient, string ReplyTo, Guid RequestedBy, int Attempts);

    /// <summary>Anything to do? Lets the runner look every few seconds without logging an empty run each time.</summary>
    public static async Task<bool> HasWork(Db db)
    {
        foreach (var ws in await db.WorkspaceIdsAsync())
        {
            await using var c = await db.ForWorkspace(ws).OpenAsync();
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from invoice_email where workspace_id=@ws and (status='sending' or (status='queued' and next_try_at <= now())))", new { ws })) return true;
        }
        return false;
    }

    /// <summary>Sends what is due. Runs under the job's advisory lock (Jobs.RunOnce), so one instance at a time.</summary>
    public static async Task<JobResult> Run(Db db, IMailer mailer, CancellationToken ct = default)
    {
        int sent = 0, retry = 0, failed = 0;
        foreach (var ws in await db.WorkspaceIdsAsync())
        {
            if (ct.IsCancellationRequested) break;
            var wdb = db.ForWorkspace(ws);
            List<Due> interrupted, due;
            await using (var c = await wdb.OpenAsync())
            {
                const string cols = "select workspace_id as ws, id, invoice_id as InvoiceId, recipient, reply_to as ReplyTo, requested_by as RequestedBy, attempts from invoice_email";
                // We hold the lock, so a row still 'sending' belongs to a run that was cut off: it may have been delivered.
                interrupted = (await c.QueryAsync<Due>($"{cols} where workspace_id=@ws and status='sending'", new { ws })).ToList();
                due = (await c.QueryAsync<Due>($"{cols} where workspace_id=@ws and status='queued' and next_try_at <= now() order by requested_at limit 50", new { ws })).ToList();
            }
            foreach (var m in interrupted) { await Finish(wdb, m, "unknown"); failed++; }
            foreach (var m in due)
            {
                if (ct.IsCancellationRequested) break;
                await using (var c = await wdb.OpenAsync())
                    await c.ExecuteAsync("update invoice_email set status='sending', attempts=attempts+1 where workspace_id=@Ws and id=@Id", m);
                var failure = await BuildAndDeliver(wdb, mailer, m);
                if (failure == "temporary" && m.Attempts + 1 < MaxAttempts)
                {
                    await using var c = await wdb.OpenAsync();
                    await c.ExecuteAsync("update invoice_email set status='queued', next_try_at=now() + make_interval(mins => @mins) where workspace_id=@ws and id=@id",
                        new { ws, id = m.Id, mins = 1 << (m.Attempts + 1) });
                    retry++;
                    continue;
                }
                await Finish(wdb, m, failure);
                if (failure is null) sent++; else failed++;
            }
        }
        return new(Jobs.InvoiceMail, sent, failed, $"{sent} sent, {retry} to retry, {failed} failed");
    }

    static async Task<MailMessage> Build(Db db, Due m)
    {
        var ctx = new Ctx(db, m.RequestedBy, m.Ws, "owner", "job:invoice_mail");
        var pdf = await Sales.GetPdf(ctx, m.InvoiceId);
        await using var c = await db.OpenAsync();
        using var snap = JsonDocument.Parse(await c.QuerySingleAsync<string>("select snapshot::text from sales_invoice where workspace_id=@ws and id=@id", new { ws = m.Ws, id = m.InvoiceId }));
        return Compose(snap.RootElement, m.Recipient, m.ReplyTo, pdf.Content);
    }

    /// <summary>Null when accepted by the mail server, else why not.</summary>
    static async Task<string?> BuildAndDeliver(Db db, IMailer mailer, Due m)
    {
        MailMessage msg;
        try { msg = await Build(db, m); }
        catch (AppError) { return "refused"; } // for example: erased in the meantime
        catch (Exception) { return "temporary"; } // nothing was sent; one broken invoice must not hold up the others
        // Not cancelled on shutdown: half a delivery is worse than a shutdown that takes a moment longer.
        try { await mailer.SendAsync(msg, CancellationToken.None); return null; }
        catch (MailNotAcceptedException e) { return e.Temporary ? "temporary" : "refused"; }
        catch (Exception) { return "unknown"; }
    }

    static async Task Finish(Db db, Due m, string? failure)
    {
        var ctx = new Ctx(db, m.RequestedBy, m.Ws, "owner", "job:invoice_mail");
        await Ledger.Command(ctx, async (c, tx) =>
        {
            await c.ExecuteAsync("update invoice_email set status=@status, failure=@failure, finished_at=now() where workspace_id=@ws and id=@id and finished_at is null",
                new { ws = m.Ws, id = m.Id, status = failure is null ? "sent" : "failed", failure }, tx);
            await ctx.Audit(c, tx, failure is null ? "invoice.emailed" : "invoice.email_failed", "sales_invoice", m.InvoiceId, new { emailId = m.Id, to = m.Recipient, failure });
            return 0;
        });
    }
}
