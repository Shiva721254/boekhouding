using System.Text.Json;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

/// <summary>
/// Removes a customer or supplier on request (GDPR, right to erasure), without waiting for the retention period. Only
/// for a relation outside the records: with an issued invoice, a purchase bill or an accepted quote the details stay
/// until the retention job removes them. Drafts and quotes that were not accepted go together with the relation.
/// The API only records the request. The job erases, as the retention job does, because an API request runs as
/// boekhouding_app and can never use the erasure path (migration 013).
/// </summary>
public static class PartyErasure
{
    public const string PartyName = "Verwijderd (op verzoek)";

    // A quote that is being sent at this moment is left alone until the next run.
    const string PendingSql = """
        select p.id from party p
         where p.workspace_id=@ws and p.erase_requested_at is not null and p.erased_at is null
           and not exists (select 1 from invoice_email m join quote q on q.workspace_id=m.workspace_id and q.id=m.quote_id
                            where m.workspace_id=@ws and m.status='sending' and q.customer_id=p.id)
         order by p.erase_requested_at, p.id
        """;

    /// <summary>Owner only, like the other retention settings. Asking twice changes nothing.</summary>
    public static async Task<object> Request(Ctx ctx, string kind, Guid id)
    {
        ctx.Require(Permission.ManageRetention);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var p = await c.QuerySingleOrDefaultAsync(
                """
                select p.erased_at, p.erase_requested_at, w.retention_hold from party p join workspace w on w.id=p.workspace_id
                 where p.workspace_id=@ws and p.id=@id and p.kind=@kind for update of p
                """, new { ws = ctx.WorkspaceId, id, kind }, tx)
                ?? throw AppError.NotFound(kind == "customer" ? "Klant niet gevonden" : "Leverancier niet gevonden");
            if (p.erased_at is not null) throw AppError.Conflict("PARTY_ERASED", "De gegevens van deze relatie zijn al verwijderd.");
            if ((bool)p.retention_hold) throw AppError.Conflict("RETENTION_HOLD", "Er staat een bewaarstop aan, dus er wordt nu niets verwijderd. Je kunt die opheffen op de pagina Periodes en logboek.");
            if (await KeepReason(c, tx, ctx.WorkspaceId, id) is { } keep) throw keep;
            if (p.erase_requested_at is null)
            {
                await c.ExecuteAsync("update party set erase_requested_at=now() where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id }, tx);
                await ctx.Audit(c, tx, "party.erase_requested", "party", id);
            }
            return (object)new { id, status = "requested" };
        });
    }

    /// <summary>Why the details must stay, or null when the relation is not part of the records.</summary>
    static async Task<AppError?> KeepReason(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, Guid id)
    {
        var k = await c.QuerySingleAsync(
            """
            select exists(select 1 from sales_invoice where workspace_id=@ws and customer_id=@id and status='issued' and erased_at is null)
                or exists(select 1 from purchase_bill where workspace_id=@ws and supplier_id=@id and erased_at is null) as records,
                   exists(select 1 from quote where workspace_id=@ws and customer_id=@id and status='accepted') as accepted
            """, new { ws, id }, tx);
        if ((bool)k.records)
            return AppError.Conflict("PARTY_IN_RECORDS", "Deze relatie heeft een factuur in je boekhouding. Die moet je van de wet bewaren. De app verwijdert de gegevens vanzelf na de bewaartermijn.");
        if ((bool)k.accepted)
            return AppError.Conflict("PARTY_QUOTE_ACCEPTED", "Deze klant heeft een geaccepteerde offerte. Dat is een afspraak, dus die blijft bewaard. Klopt dat niet, zet de offerte dan eerst op afgewezen.");
        return null;
    }

    static async Task<List<(Guid Ws, Guid Id)>> Pending(Db db)
    {
        await using var c = await db.OpenAsync();
        var found = new List<(Guid, Guid)>();
        foreach (var ws in (await c.QueryAsync<Guid>("select id from workspace where not retention_hold order by created_at, id")).ToList())
        {
            await using var wc = await db.ForWorkspace(ws).OpenAsync();
            found.AddRange((await wc.QueryAsync<Guid>(PendingSql, new { ws })).Select(id => (ws, id)));
        }
        return found;
    }

    public static async Task<bool> HasWork(Db db) => (await Pending(db)).Count > 0;

    public static async Task<JobResult> Run(Db db, CancellationToken ct = default)
    {
        int erased = 0, kept = 0;
        foreach (var (ws, id) in await Pending(db))
        {
            if (ct.IsCancellationRequested) break;
            if (await Erase(db, ws, id) is not { } done) continue;
            if (done) erased++; else kept++;
        }
        return new(Jobs.PartyErasure, erased, 0, $"erased {erased}, kept after all {kept}");
    }

    /// <summary>True: erased. False: meanwhile part of the records, so the request ends. Null: nothing to do now.</summary>
    static async Task<bool?> Erase(Db db, Guid ws, Guid id)
    {
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("select set_config('app.workspace_id', @ws, true), set_config('boekhouding.retention_erase', 'on', true)", new { ws = ws.ToString() }, tx);
        // Lock the workspace (a legal hold set now waits or stops us) and the relation (a new invoice or quote waits for us).
        if (await c.ExecuteScalarAsync<bool>("select retention_hold from workspace where id=@ws for update", new { ws }, tx)) return null;
        await c.ExecuteAsync("select 1 from party where workspace_id=@ws and id=@id for update", new { ws, id }, tx);
        if (!(await c.QueryAsync<Guid>(PendingSql, new { ws }, tx)).Contains(id)) return null;

        if (await KeepReason(c, tx, ws, id) is { } keep)
        {
            await c.ExecuteAsync("update party set erase_requested_at=null where workspace_id=@ws and id=@id", new { ws, id }, tx);
            await Log(c, tx, ws, id, "party.erase_refused", new { reason = keep.Code });
            await tx.CommitAsync();
            return false;
        }

        // The messages of a quote go with the quote (on delete cascade), so a queued one is not sent any more.
        var mails = (await c.QueryAsync<Guid>("select m.id from invoice_email m join quote q on q.workspace_id=m.workspace_id and q.id=m.quote_id where m.workspace_id=@ws and q.customer_id=@id", new { ws, id }, tx)).ToArray();
        var quotes = (await c.QueryAsync<Guid>("delete from quote where workspace_id=@ws and customer_id=@id returning id", new { ws, id }, tx)).ToArray();
        var drafts = (await c.QueryAsync<Guid>("delete from sales_invoice where workspace_id=@ws and customer_id=@id and status='draft' returning id", new { ws, id }, tx)).ToArray();
        Guid[] targets = [id, .. quotes, .. drafts];
        await c.ExecuteAsync(
            """
            update party set name=@name, address_line='', postal_code='', city='', kvk_number='', vat_number='', email='', erased_at=now()
             where workspace_id=@ws and id=@id
            """, new { ws, id, name = PartyName }, tx);
        await Retention.EraseAudit(c, tx, ws, targets);
        // A stored answer can repeat the name, the e-mail address or the text of a quote.
        await c.ExecuteAsync("delete from idempotency_key where workspace_id=@ws and response::text like any(@ids)", new { ws, ids = targets.Concat(mails).Select(t => $"%{t}%").ToArray() }, tx);
        await Log(c, tx, ws, id, "party.erased", new { quotes = quotes.Length, drafts = drafts.Length });
        await tx.CommitAsync();
        return true;
    }

    static Task Log(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, Guid id, string action, object data) => c.ExecuteAsync(
        """
        insert into audit_event (workspace_id, actor_id, action, target_type, target_id, data, correlation_id)
        values (@ws, null, @action, 'party', @id, @data::jsonb, 'job:party_erasure')
        """, new { ws, id, action, data = JsonSerializer.Serialize(data, Api.JsonOptions) }, tx);
}
