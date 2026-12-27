using System.Globalization;
using System.Text;
using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using MimeKit;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record InvoiceEmailInput(string? To);
public sealed record ReminderInput(string? To, string? AmountDue);
public sealed record InvoiceReplyToInput(string? ReplyTo);

/// <summary>
/// Sends an issued invoice or credit note, or a final quote (migration 026), to the customer as a PDF attachment (migration 021). A request queues the
/// message; the invoice_mail job sends it. A message is never sent twice by the system itself: when it is unknown
/// whether the mail server accepted it, the user decides.
/// </summary>
public static class InvoiceMail
{
    public const int MaxAttempts = 5, MaxPerDay = 100, ReminderDays = 7;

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
    public static Task<Recorded> Send(Ctx ctx, Guid invoiceId, InvoiceEmailInput input, bool mailEnabled, string? idemKey) =>
        Queue(ctx, invoiceId, input.To, null, mailEnabled, idemKey, "invoice.email", new { invoiceId, input.To });

    /// <summary>
    /// Queues a friendly reminder for an overdue invoice. It claims no costs or interest: those need the wording and
    /// terms the law prescribes. <c>AmountDue</c> is the amount the user saw; if it changed, nothing is sent.
    /// </summary>
    public static Task<Recorded> Remind(Ctx ctx, Guid invoiceId, ReminderInput input, bool mailEnabled, string? idemKey) =>
        Queue(ctx, invoiceId, input.To, input.AmountDue ?? "", mailEnabled, idemKey, "invoice.reminder", new { invoiceId, input.To, input.AmountDue });

    /// <param name="reminderAmount">Null for the invoice itself.</param>
    static async Task<Recorded> Queue(Ctx ctx, Guid invoiceId, string? seenTo, string? reminderAmount, bool mailEnabled, string? idemKey, string operation, object request)
    {
        ctx.Require(Permission.Post);
        if (!mailEnabled) throw AppError.Conflict("MAIL_NOT_CONFIGURED", MailNotConfigured);
        return await Idempotency.Run(ctx, idemKey, operation, request, async (c, tx) =>
        {
            // The invoice row lock keeps two requests for the same invoice apart.
            var inv = await c.QuerySingleOrDefaultAsync(
                """
                select i.status, i.kind, i.number, i.erased_at, i.due_date, p.email, w.invoice_reply_to from sales_invoice i
                  join party p on p.workspace_id=i.workspace_id and p.id=i.customer_id join workspace w on w.id=i.workspace_id
                 where i.workspace_id=@ws and i.id=@id for update of i
                """, new { ws = ctx.WorkspaceId, id = invoiceId }, tx);
            if (inv is null) throw AppError.NotFound("Factuur niet gevonden");
            if ((string)inv.status != "issued") throw AppError.Conflict("NOT_ISSUED", "Reik de factuur eerst uit; een concept kan niet worden verstuurd.");
            if (inv.erased_at is not null) throw new AppError(410, "ERASED", "De bewaartermijn van deze factuur is verstreken; de PDF is verwijderd.");
            if ((string)inv.kind == "opening_item") throw AppError.Conflict("NO_PDF", "Een openstaande post uit je vorige administratie heeft hier geen PDF; de factuur staat in je oude systeem.");
            string to = inv.email, replyTo = inv.invoice_reply_to;
            CheckAddresses(to, replyTo, seenTo);
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from invoice_email where workspace_id=@ws and invoice_id=@id and status in ('queued','sending'))", new { ws = ctx.WorkspaceId, id = invoiceId }, tx))
                throw AppError.Conflict("EMAIL_PENDING", "Deze factuur wordt al verstuurd.");
            var due = reminderAmount is null ? (decimal?)null : await CheckReminder(c, tx, ctx, invoiceId, inv, reminderAmount);
            await CheckDailyLimit(c, tx, ctx);
            var emailId = await c.QuerySingleAsync<Guid>(
                "insert into invoice_email (workspace_id, invoice_id, kind, amount_due, recipient, reply_to, requested_by) values (@ws,@id,@kind,@due,@to,@replyTo,@actor) returning id",
                new { ws = ctx.WorkspaceId, id = invoiceId, kind = due is null ? "invoice" : "reminder", due, to, replyTo, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, due is null ? "invoice.email_queued" : "invoice.reminder_queued", "sales_invoice", invoiceId,
                new { number = (string)inv.number, emailId, to, amountDue = due is { } a ? Money.Str(a) : null });
            return (202, new { id = emailId, status = "queued", to });
        });
    }

    /// <summary>
    /// Queues a final quote that is still open, with the same checks as an invoice. An answered or expired quote is not
    /// sent: the customer would be asked about something that no longer applies.
    /// </summary>
    public static Task<Recorded> SendQuote(Ctx ctx, Guid quoteId, InvoiceEmailInput input, bool mailEnabled, string? idemKey)
    {
        ctx.Require(Permission.Post);
        if (!mailEnabled) throw AppError.Conflict("MAIL_NOT_CONFIGURED", MailNotConfigured);
        return Idempotency.Run(ctx, idemKey, "quote.email", new { quoteId, input.To }, async (c, tx) =>
        {
            var q = await c.QuerySingleOrDefaultAsync(
                """
                select q.status, q.number, q.valid_until, p.email, w.invoice_reply_to from quote q
                  join party p on p.workspace_id=q.workspace_id and p.id=q.customer_id join workspace w on w.id=q.workspace_id
                 where q.workspace_id=@ws and q.id=@id for update of q
                """, new { ws = ctx.WorkspaceId, id = quoteId }, tx) ?? throw AppError.NotFound("Offerte niet gevonden");
            if ((string)q.status == "draft") throw AppError.Conflict("QUOTE_NOT_FINAL", "Maak de offerte eerst definitief.");
            if ((string)q.status != "final") throw AppError.Conflict("QUOTE_ANSWERED", "De klant heeft deze offerte al beantwoord.");
            if (string.CompareOrdinal((string)Rows.Date(q.valid_until), Sales.Today()) < 0) throw AppError.Conflict("QUOTE_EXPIRED", "Deze offerte is verlopen. Maak een nieuwe offerte.");
            string to = q.email, replyTo = q.invoice_reply_to;
            CheckAddresses(to, replyTo, input.To);
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from invoice_email where workspace_id=@ws and quote_id=@id and status in ('queued','sending'))", new { ws = ctx.WorkspaceId, id = quoteId }, tx))
                throw AppError.Conflict("EMAIL_PENDING", "Deze offerte wordt al verstuurd.");
            await CheckDailyLimit(c, tx, ctx);
            var emailId = await c.QuerySingleAsync<Guid>(
                "insert into invoice_email (workspace_id, quote_id, kind, recipient, reply_to, requested_by) values (@ws,@id,'quote',@to,@replyTo,@actor) returning id",
                new { ws = ctx.WorkspaceId, id = quoteId, to, replyTo, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, "quote.email_queued", "quote", quoteId, new { number = (string)q.number, emailId, to });
            return (202, new { id = emailId, status = "queued", to });
        });
    }

    const string MailNotConfigured = "E-mail versturen is op deze server niet ingesteld. Download de PDF en verstuur hem zelf.";

    static void CheckAddresses(string to, string replyTo, string? seenTo)
    {
        if (to == "") throw AppError.Conflict("CUSTOMER_EMAIL_MISSING", "Deze klant heeft nog geen e-mailadres. Vul het in bij Relaties.");
        if (!IsAddress(to)) throw AppError.Conflict("CUSTOMER_EMAIL_INVALID", "Het e-mailadres van deze klant is niet bruikbaar. Verbeter het bij Relaties.");
        if (to != (seenTo ?? "").Trim()) throw AppError.Conflict("CUSTOMER_EMAIL_CHANGED", $"Het e-mailadres van deze klant is nu {to}. Controleer het en verstuur opnieuw.");
        if (replyTo == "") throw AppError.Conflict("REPLY_TO_MISSING", "Stel eerst bij Periodes en logboek in op welk e-mailadres klanten kunnen antwoorden.");
    }

    /// <summary>Protects the sender's reputation if an account is misused. The workspace lock makes the count exact.</summary>
    static async Task CheckDailyLimit(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx)
    {
        await c.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended('invoice_email:' || @ws, 0))", new { ws = ctx.WorkspaceId.ToString() }, tx);
        if (await c.ExecuteScalarAsync<int>("select count(*)::int from invoice_email where workspace_id=@ws and requested_at > now() - interval '1 day'", new { ws = ctx.WorkspaceId }, tx) >= MaxPerDay)
            throw new AppError(429, "EMAIL_LIMIT", $"Je kunt per dag maximaal {MaxPerDay} facturen en offertes e-mailen. Probeer het morgen opnieuw.");
    }

    static Task<decimal> Outstanding(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, Guid invoiceId) =>
        c.QuerySingleAsync<decimal>($"select outstanding from ({Sales.OutstandingSql}) o where o.id=@id", new { ws, id = invoiceId }, tx);

    static async Task<decimal> CheckReminder(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, Guid invoiceId, dynamic inv, string seenAmount)
    {
        if ((string)inv.kind != "invoice") throw AppError.Conflict("NOT_REMINDABLE", "Alleen voor een factuur kun je een herinnering sturen.");
        decimal due = await Outstanding(c, tx, ctx.WorkspaceId, invoiceId);
        if (due <= 0) throw AppError.Conflict("NOTHING_DUE", "Op deze factuur staat niets meer open.");
        if (string.CompareOrdinal((string)Rows.Date(inv.due_date), Sales.Today()) >= 0) throw AppError.Conflict("NOT_OVERDUE", "De vervaldatum van deze factuur is nog niet voorbij.");
        if (Money.Str(due) != seenAmount) throw AppError.Conflict("AMOUNT_CHANGED", $"Er staat nu {Money.Euro(due)} open. Controleer het bedrag en verstuur opnieuw.");
        // A reminder that certainly did not arrive does not count.
        if (await c.ExecuteScalarAsync<bool>(
            """
            select exists(select 1 from invoice_email where workspace_id=@ws and invoice_id=@id and kind='reminder'
              and (status='sent' or failure='unknown') and requested_at > now() - make_interval(days => @days))
            """, new { ws = ctx.WorkspaceId, id = invoiceId, days = ReminderDays }, tx))
            throw AppError.Conflict("REMINDER_TOO_SOON", $"Je hebt voor deze factuur de afgelopen {ReminderDays} dagen al een herinnering verstuurd. Geef je klant even de tijd.");
        return due;
    }

    /// <summary>One text from the snapshot. Control characters would let a name add lines (or headers) to the message.</summary>
    static string G(JsonElement e, string p) =>
        new([.. ((e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "") ?? "").Select(ch => char.IsControl(ch) ? ' ' : ch)]);
    static string D(string iso) => string.Join('-', iso.Split('-').Reverse());
    static string Gross(JsonElement s) => Money.Euro(decimal.Parse(G(s.GetProperty("totals"), "gross"), CultureInfo.InvariantCulture));

    /// <summary>The message for a quote, from its snapshot only.</summary>
    public static MailMessage ComposeQuote(JsonElement s, string to, string replyTo, byte[] pdf)
    {
        string number = G(s, "number"), supplier = G(s.GetProperty("supplier"), "name");
        var body = $"Beste {G(s.GetProperty("customer"), "name")},\n\nHierbij ontvangt u offerte {number} als PDF-bijlage.\n\n"
            + $"Offertedatum: {D(G(s, "quoteDate"))}\nTotaalbedrag inclusief btw: {Gross(s)}\nGeldig tot en met: {D(G(s, "validUntil"))}\n\n"
            + $"Gaat u akkoord of hebt u een vraag? Beantwoord dan deze e-mail.\n\nMet vriendelijke groet,\n{supplier}\n";
        return new MailMessage(to, $"Offerte {number} van {supplier}", body) { FromName = supplier, ReplyTo = replyTo, Attachment = new MailAttachment($"{number}.pdf", pdf) };
    }

    /// <summary>The message, from the issued snapshot only: it always says the same as the attached PDF.</summary>
    /// <param name="amountDue">Set for a reminder: what is still owed today.</param>
    public static MailMessage Compose(JsonElement s, string to, string replyTo, byte[] pdf, decimal? amountDue = null)
    {
        var credit = G(s, "kind") == "credit_note";
        string number = G(s, "number"), supplier = G(s.GetProperty("supplier"), "name"), iban = G(s.GetProperty("supplier"), "iban");
        var attachment = new MailAttachment($"{number}.pdf", pdf);
        var gross = Gross(s);
        var b = new StringBuilder();
        if (amountDue is { } due)
        {
            b.Append($"Beste {G(s.GetProperty("customer"), "name")},\n\nVolgens onze administratie is factuur {number} van {D(G(s, "invoiceDate"))} nog niet volledig betaald. De vervaldatum was {D(G(s, "dueDate"))}.\n\n");
            b.Append($"Factuurbedrag: {gross}\nNog te betalen: {Money.Euro(due)}\n");
            if (iban != "") b.Append($"Rekeningnummer: {iban}\n");
            b.Append($"Vermeld bij uw betaling: {number}\n\nWilt u dit bedrag binnen 7 dagen overmaken? De factuur zit nog een keer bij deze e-mail.\n");
            b.Append($"Hebt u al betaald? Dan kunt u deze e-mail als niet verzonden beschouwen.\n\nHebt u een vraag? Beantwoord dan deze e-mail.\n\nMet vriendelijke groet,\n{supplier}\n");
            return new MailMessage(to, $"Betalingsherinnering factuur {number} van {supplier}", b.ToString()) { FromName = supplier, ReplyTo = replyTo, Attachment = attachment };
        }
        b.Append($"Beste {G(s.GetProperty("customer"), "name")},\n\nHierbij ontvangt u {(credit ? "creditnota" : "factuur")} {number} als PDF-bijlage.\n\n");
        b.Append($"Factuurdatum: {D(G(s, "invoiceDate"))}\n");
        if (credit && G(s, "creditsInvoiceNumber") is { Length: > 0 } original) b.Append($"Correctie op factuur: {original}\n");
        b.Append($"Totaalbedrag: {gross}\n");
        if (!credit)
        {
            b.Append($"Vervaldatum: {D(G(s, "dueDate"))}\n");
            if (iban != "") b.Append($"Rekeningnummer: {iban}\n");
            b.Append($"Vermeld bij uw betaling: {number}\n");
        }
        b.Append($"\nHebt u een vraag? Beantwoord dan deze e-mail.\n\nMet vriendelijke groet,\n{supplier}\n");
        return new MailMessage(to, $"{(credit ? "Creditnota" : "Factuur")} {number} van {supplier}", b.ToString())
            { FromName = supplier, ReplyTo = replyTo, Attachment = attachment };
    }

    // ------------------------------------------------------------------ job

    /// <summary>About an invoice or a quote, never both (migration 026).</summary>
    sealed record Due(Guid Ws, Guid Id, Guid? InvoiceId, Guid? QuoteId, string Recipient, string ReplyTo, Guid RequestedBy, int Attempts, decimal? AmountDue);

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
                const string cols = "select workspace_id as ws, id, invoice_id as InvoiceId, quote_id as QuoteId, recipient, reply_to as ReplyTo, requested_by as RequestedBy, attempts, amount_due as AmountDue from invoice_email";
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
                var (failure, reason) = await BuildAndDeliver(wdb, mailer, m);
                if (failure == "temporary" && m.Attempts + 1 < MaxAttempts)
                {
                    await using var c = await wdb.OpenAsync();
                    await c.ExecuteAsync("update invoice_email set status='queued', next_try_at=now() + make_interval(mins => @mins) where workspace_id=@ws and id=@id",
                        new { ws, id = m.Id, mins = 1 << (m.Attempts + 1) });
                    retry++;
                    continue;
                }
                await Finish(wdb, m, failure, reason);
                if (failure is null) sent++; else failed++;
            }
        }
        return new(Jobs.InvoiceMail, sent, failed, $"{sent} sent, {retry} to retry, {failed} failed");
    }

    static async Task<MailMessage> Build(Db db, Due m)
    {
        var ctx = new Ctx(db, m.RequestedBy, m.Ws, "owner", "job:invoice_mail");
        if (m.QuoteId is { } quoteId)
        {
            var file = await Quotes.GetPdf(ctx, quoteId);
            await using var qc = await db.OpenAsync();
            using var quote = JsonDocument.Parse(await qc.QuerySingleAsync<string>("select snapshot::text from quote where workspace_id=@ws and id=@quoteId", new { ws = m.Ws, quoteId }));
            return ComposeQuote(quote.RootElement, m.Recipient, m.ReplyTo, file.Content);
        }
        var pdf = await Sales.GetPdf(ctx, m.InvoiceId!.Value);
        await using var c = await db.OpenAsync();
        using var snap = JsonDocument.Parse(await c.QuerySingleAsync<string>("select snapshot::text from sales_invoice where workspace_id=@ws and id=@id", new { ws = m.Ws, id = m.InvoiceId }));
        return Compose(snap.RootElement, m.Recipient, m.ReplyTo, pdf.Content, m.AmountDue);
    }

    /// <summary>Failure is null when accepted by the mail server, else why not. Reason is the error text for the logbook,
    /// so a failure can be traced without server access. It is the exception's own message: mail libraries do not put
    /// the password in it, and the body (which could hold a link) is never part of it.</summary>
    static async Task<(string? Failure, string? Reason)> BuildAndDeliver(Db db, IMailer mailer, Due m)
    {
        MailMessage msg;
        try
        {
            // Paid or credited after the user confirmed: a reminder with the wrong amount is worse than none.
            if (m.AmountDue is { } due)
            {
                await using var c = await db.OpenAsync();
                if (await Outstanding(c, null, m.Ws, m.InvoiceId!.Value) != due) return ("changed", null);
            }
            msg = await Build(db, m);
        }
        catch (AppError e) { return ("refused", Reason(e)); } // for example: erased in the meantime
        catch (Exception e) { return ("temporary", Reason(e)); } // nothing was sent; one broken invoice must not hold up the others
        // Not cancelled on shutdown: half a delivery is worse than a shutdown that takes a moment longer.
        try { await mailer.SendAsync(msg, CancellationToken.None); return (null, null); }
        catch (MailNotAcceptedException e) { return (e.Login ? "login" : e.Temporary ? "temporary" : "refused", Reason(e.InnerException ?? e)); }
        catch (Exception e) { return ("unknown", Reason(e)); }
    }

    static string Reason(Exception e)
    {
        var text = $"{e.GetType().Name}: {e.Message}".ReplaceLineEndings(" ");
        return text.Length <= 300 ? text : text[..300];
    }

    static async Task Finish(Db db, Due m, string? failure, string? reason = null)
    {
        var ctx = new Ctx(db, m.RequestedBy, m.Ws, "owner", "job:invoice_mail");
        await Ledger.Command(ctx, async (c, tx) =>
        {
            await c.ExecuteAsync("update invoice_email set status=@status, failure=@failure, finished_at=now() where workspace_id=@ws and id=@id and finished_at is null",
                new { ws = m.Ws, id = m.Id, status = failure is null ? "sent" : "failed", failure }, tx);
            var data = new { emailId = m.Id, to = m.Recipient, failure, reason };
            if (m.QuoteId is { } quoteId)
            {
                await ctx.Audit(c, tx, failure is null ? "quote.emailed" : "quote.email_failed", "quote", quoteId, data);
                return 0;
            }
            await ctx.Audit(c, tx, (m.AmountDue, failure) switch
            {
                (null, null) => "invoice.emailed", (null, _) => "invoice.email_failed",
                (_, null) => "invoice.reminded", _ => "invoice.reminder_failed",
            }, "sales_invoice", m.InvoiceId!.Value, data);
            return 0;
        });
    }
}
