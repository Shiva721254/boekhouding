using System.Text.Json;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record RetentionHoldInput(bool Hold, string? Reason);
public sealed record AccountRetentionInput(int Years);
public sealed record BillRetentionInput(int Years);
public sealed record RetentionCounts(int Invoices, int Bills, int BankItems, int BankImports, int Parties, int Drafts, int Quotes = 0);

/// <summary>
/// Retention and erasure (owner decision D-REC-1). Records are kept 7 years, data on real estate 10 years
/// (Belastingdienst, "Administratie bewaren"). The period starts when a case is no longer current; we count from the end
/// of the fiscal year of the case's last posting, which is never earlier than the law requires. After the period the
/// job removes personal data and document content. Amounts, accounts, dates and VAT facts stay, so balances and reports
/// do not change. A legal hold on the workspace stops all erasure.
/// </summary>
public static class Retention
{
    public const string Placeholder = "Verwijderd: bewaartermijn verstreken";
    public const string PartyName = "Verwijderd (bewaartermijn verstreken)";
    public const int DefaultYears = 7, RealEstateYears = 10;

    /// <summary>A case can be erased from 1 January of lastYear + years + 1.</summary>
    public static DateOnly EraseFrom(int lastYear, int years) => new(lastYear + years + 1, 1, 1);

    // Sales cases: an issued invoice (or opening item, or a credit note without an original) with its credit notes,
    // receipt allocations and refunds. Columns: root id, last posting date, retention years, outstanding, last year closed.
    const string SalesCasesSql = """
        with roots as (
          select i.id from sales_invoice i
           where i.workspace_id = @ws and i.status = 'issued' and i.erased_at is null
             and (i.kind in ('invoice', 'opening_item') or (i.kind = 'credit_note' and i.credits_invoice_id is null))
        ), case_entries as (
          select r.id as root, i.journal_entry_id as entry_id from roots r join sales_invoice i on i.workspace_id = @ws and i.id = r.id
          union all select cn.credits_invoice_id, cn.journal_entry_id from sales_invoice cn
           where cn.workspace_id = @ws and cn.status = 'issued' and cn.credits_invoice_id in (select id from roots)
          union all select a.invoice_id, a.journal_entry_id from allocation a where a.workspace_id = @ws and a.invoice_id in (select id from roots)
          union all select a.invoice_id, a.reversal_entry_id from allocation a where a.workspace_id = @ws and a.invoice_id in (select id from roots) and a.reversal_entry_id is not null
          union all select f.invoice_id, f.journal_entry_id from refund f where f.workspace_id = @ws and f.invoice_id in (select id from roots)
          union all select f.invoice_id, f.reversal_entry_id from refund f where f.workspace_id = @ws and f.invoice_id in (select id from roots) and f.reversal_entry_id is not null
          union all select v.source_id, v.id from journal_entry v where v.workspace_id = @ws and v.source_type = 'vat_receipt' and v.source_id in (select id from roots)
        )
        select ce.root as id, max(e.posting_date) as last_date, max(a.retention_years) as years
          from case_entries ce
          join journal_entry e on e.workspace_id = @ws and e.id = ce.entry_id
          join journal_line l on l.workspace_id = @ws and l.entry_id = e.id
          join account a on a.workspace_id = @ws and a.id = l.account_id
         group by ce.root
        """;

    const string BillCasesSql = """
        with roots as (select b.id from purchase_bill b where b.workspace_id = @ws and b.erased_at is null),
        case_entries as (
          select b.id as root, b.journal_entry_id as entry_id from purchase_bill b where b.workspace_id = @ws and b.id in (select id from roots)
          union all select b.id, b.reversal_entry_id from purchase_bill b where b.workspace_id = @ws and b.id in (select id from roots) and b.reversal_entry_id is not null
          union all select p.bill_id, p.journal_entry_id from bill_payment p where p.workspace_id = @ws and p.bill_id in (select id from roots)
          union all select p.bill_id, p.reversal_entry_id from bill_payment p where p.workspace_id = @ws and p.bill_id in (select id from roots) and p.reversal_entry_id is not null
          -- An asset's bill stays current until its last depreciation or its disposal.
          union all select f.bill_id, f.journal_entry_id from fixed_asset_entry f where f.workspace_id = @ws and f.bill_id in (select id from roots)
          union all select f.bill_id, f.reversal_entry_id from fixed_asset_entry f where f.workspace_id = @ws and f.bill_id in (select id from roots) and f.reversal_entry_id is not null
        )
        select ce.root as id, max(e.posting_date) as last_date, greatest(max(a.retention_years), max(pb.retention_years)) as years
          from case_entries ce
          join purchase_bill pb on pb.workspace_id = @ws and pb.id = ce.root
          join journal_entry e on e.workspace_id = @ws and e.id = ce.entry_id
          join journal_line l on l.workspace_id = @ws and l.entry_id = e.id
          join account a on a.workspace_id = @ws and a.id = l.account_id
         group by ce.root
        """;

    sealed record Case(Guid Id, DateOnly LastDate, int Years, decimal Outstanding);

    static async Task<HashSet<int>> ClosedYears(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws) =>
        (await c.QueryAsync<int>("select year from fiscal_year_close where workspace_id=@ws and reopened_at is null", new { ws }, tx)).ToHashSet();

    static DateOnly D(object v) => DateOnly.ParseExact(Rows.Date(v), "yyyy-MM-dd");

    static async Task<List<Case>> SalesCases(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws)
    {
        var outstanding = (await c.QueryAsync(Sales.OutstandingSql, new { ws }, tx)).ToDictionary(r => (Guid)r.id, r => (decimal)r.outstanding);
        return (await c.QueryAsync(SalesCasesSql, new { ws }, tx))
            .Select(r => new Case((Guid)r.id, D(r.last_date), (int)r.years, outstanding.GetValueOrDefault((Guid)r.id))).ToList();
    }

    static async Task<List<Case>> BillCases(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws)
    {
        var outstanding = (await c.QueryAsync(Payables.OutstandingSql, new { ws }, tx)).ToDictionary(r => (Guid)r.id, r => (decimal)r.outstanding);
        return (await c.QueryAsync(BillCasesSql, new { ws }, tx))
            .Select(r => new Case((Guid)r.id, D(r.last_date), (int)r.years, outstanding.GetValueOrDefault((Guid)r.id))).ToList();
    }

    /// <summary>Why a case is kept, or null when it may be erased on <paramref name="today"/>.</summary>
    static string? KeepReason(Case k, DateOnly today, HashSet<int> closed) =>
        k.Outstanding != 0 ? "OPEN"
        : !closed.Contains(k.LastDate.Year) ? "YEAR_NOT_CLOSED"
        : today < EraseFrom(k.LastDate.Year, k.Years) ? "RETENTION_RUNNING"
        : null;

    // ------------------------------------------------------------------ job

    /// <summary>Erases what is past retention in every workspace without a legal hold. <paramref name="today"/> is the Dutch date.</summary>
    public static async Task<JobResult> Run(Db db, DateOnly today, CancellationToken ct = default)
    {
        List<Guid> workspaces;
        int held;
        await using (var c = await db.OpenAsync())
        {
            workspaces = (await c.QueryAsync<Guid>("select id from workspace where not retention_hold order by created_at")).ToList();
            held = await c.ExecuteScalarAsync<int>("select count(*)::int from workspace where retention_hold");
        }
        var total = new RetentionCounts(0, 0, 0, 0, 0, 0);
        foreach (var ws in workspaces)
        {
            if (ct.IsCancellationRequested) break;
            var n = await EraseWorkspace(db, ws, today);
            total = new(total.Invoices + n.Invoices, total.Bills + n.Bills, total.BankItems + n.BankItems, total.BankImports + n.BankImports, total.Parties + n.Parties, total.Drafts + n.Drafts, total.Quotes + n.Quotes);
        }
        var processed = total.Invoices + total.Bills + total.BankItems + total.BankImports + total.Parties + total.Drafts + total.Quotes;
        return new(Jobs.Retention, processed, 0,
            $"today {today:yyyy-MM-dd}: invoices {total.Invoices}, bills {total.Bills}, bank items {total.BankItems}, bank files {total.BankImports}, parties {total.Parties}, drafts {total.Drafts}, quotes {total.Quotes}; workspaces on hold {held}");
    }

    /// <summary>
    /// One transaction per workspace. Runs as the connection's own role (not boekhouding_app) with
    /// boekhouding.retention_erase on: the only way the append-only triggers allow these column changes (migration 013).
    /// </summary>
    public static async Task<RetentionCounts> EraseWorkspace(Db db, Guid ws, DateOnly today)
    {
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("select set_config('app.workspace_id', @ws, true), set_config('boekhouding.retention_erase', 'on', true)", new { ws = ws.ToString() }, tx);
        // Lock the workspace row: a hold set at the same moment waits for us, or we see it and stop.
        if (await c.ExecuteScalarAsync<bool>("select retention_hold from workspace where id=@ws for update", new { ws }, tx))
        {
            await tx.RollbackAsync();
            return new(0, 0, 0, 0, 0, 0);
        }
        var closed = await ClosedYears(c, tx, ws);
        var p = new { ws, ph = Placeholder };

        // 1. Sales cases.
        var invoices = (await SalesCases(c, tx, ws)).Where(k => KeepReason(k, today, closed) is null).Select(k => k.Id).ToArray();
        if (invoices.Length > 0)
        {
            var ids = (await c.QueryAsync<Guid>("select id from sales_invoice where workspace_id=@ws and (id = any(@invoices) or credits_invoice_id = any(@invoices))", new { ws, invoices }, tx)).ToArray();
            var pdfs = (await c.QueryAsync<Guid>("select pdf_document_id from sales_invoice where workspace_id=@ws and id = any(@ids) and pdf_document_id is not null", new { ws, ids }, tx)).ToArray();
            var links = (await c.QueryAsync<Guid>(
                "select id from allocation where workspace_id=@ws and invoice_id = any(@ids) union all select id from refund where workspace_id=@ws and invoice_id = any(@ids)", new { ws, ids }, tx)).ToArray();
            var entries = (await c.QueryAsync<Guid>(
                """
                select journal_entry_id from sales_invoice where workspace_id=@ws and id = any(@ids)
                union select journal_entry_id from allocation where workspace_id=@ws and invoice_id = any(@ids)
                union select reversal_entry_id from allocation where workspace_id=@ws and invoice_id = any(@ids) and reversal_entry_id is not null
                union select journal_entry_id from refund where workspace_id=@ws and invoice_id = any(@ids)
                union select reversal_entry_id from refund where workspace_id=@ws and invoice_id = any(@ids) and reversal_entry_id is not null
                union select id from journal_entry where workspace_id=@ws and source_type='vat_receipt' and source_id = any(@ids)
                """, new { ws, ids }, tx)).ToArray();
            await c.ExecuteAsync(
                """
                update sales_invoice set snapshot = jsonb_build_object('erased', true, 'number', number, 'kind', kind), pdf_document_id = null, erased_at = now()
                 where workspace_id=@ws and id = any(@ids)
                """, new { ws, ids }, tx);
            await c.ExecuteAsync("update sales_invoice_line set description=@ph where workspace_id=@ws and invoice_id = any(@ids)", new { ws, ph = Placeholder, ids }, tx);
            await c.ExecuteAsync("update allocation set reversal_reason=@ph where workspace_id=@ws and invoice_id = any(@ids) and reversal_reason is not null", new { ws, ph = Placeholder, ids }, tx);
            await c.ExecuteAsync("update refund set reversal_reason=@ph where workspace_id=@ws and invoice_id = any(@ids) and reversal_reason is not null", new { ws, ph = Placeholder, ids }, tx);
            await c.ExecuteAsync("update invoice_email set recipient='', reply_to='' where workspace_id=@ws and invoice_id = any(@ids)", new { ws, ids }, tx);
            await c.ExecuteAsync("delete from document where workspace_id=@ws and id = any(@pdfs)", new { ws, pdfs }, tx);
            await EraseEntries(c, tx, ws, entries);
            await EraseAudit(c, tx, ws, [.. ids, .. links]);
        }

        // 2. Purchase bills.
        var bills = (await BillCases(c, tx, ws)).Where(k => KeepReason(k, today, closed) is null).Select(k => k.Id).ToArray();
        if (bills.Length > 0)
        {
            var docs = (await c.QueryAsync<Guid>("select document_id from purchase_bill where workspace_id=@ws and id = any(@bills) and document_id is not null", new { ws, bills }, tx)).ToArray();
            var links = (await c.QueryAsync<Guid>("select id from bill_payment where workspace_id=@ws and bill_id = any(@bills)", new { ws, bills }, tx)).ToArray();
            var entries = (await c.QueryAsync<Guid>(
                """
                select journal_entry_id from purchase_bill where workspace_id=@ws and id = any(@bills)
                union select reversal_entry_id from purchase_bill where workspace_id=@ws and id = any(@bills) and reversal_entry_id is not null
                union select journal_entry_id from bill_payment where workspace_id=@ws and bill_id = any(@bills)
                union select reversal_entry_id from bill_payment where workspace_id=@ws and bill_id = any(@bills) and reversal_entry_id is not null
                union select journal_entry_id from fixed_asset_entry where workspace_id=@ws and bill_id = any(@bills)
                union select reversal_entry_id from fixed_asset_entry where workspace_id=@ws and bill_id = any(@bills) and reversal_entry_id is not null
                """, new { ws, bills }, tx)).ToArray();
            await c.ExecuteAsync("update purchase_bill set description=@ph, reversal_reason=case when reversal_reason is null then null else @ph end, document_id=null, erased_at=now() where workspace_id=@ws and id = any(@bills)", new { ws, ph = Placeholder, bills }, tx);
            await c.ExecuteAsync("update bill_payment set reversal_reason=@ph where workspace_id=@ws and bill_id = any(@bills) and reversal_reason is not null", new { ws, ph = Placeholder, bills }, tx);
            await c.ExecuteAsync("delete from document where workspace_id=@ws and id = any(@docs)", new { ws, docs }, tx);
            await EraseEntries(c, tx, ws, entries);
            await EraseAudit(c, tx, ws, [.. bills, .. links]);
        }

        // 3. Bank items: settled (or discarded), own booking year closed and past 7 years, every linked case erased.
        //    Direct bookings have no case of their own: their last posting year and account (10 years for real estate) count here.
        var bankCandidates = (await c.QueryAsync(
            """
            select b.id, b.booking_date, b.journal_entry_id, bk.last_date, bk.years from bank_item b
              left join lateral (
                select max(e.posting_date) as last_date, max(a.retention_years) as years from bank_booking k
                  join journal_entry e on e.workspace_id=k.workspace_id and e.id in (k.journal_entry_id, k.reversal_entry_id)
                  join account a on a.workspace_id=k.workspace_id and a.id=k.account_id
                 where k.workspace_id=@ws and k.bank_item_id=b.id) bk on true
             where b.workspace_id=@ws and b.erased_at is null
               and (b.review_status = 'discarded' or (b.review_status = 'posted' and b.allocated_total = abs(b.amount)))
               and not exists (select 1 from allocation a join sales_invoice i on i.workspace_id=a.workspace_id and i.id=a.invoice_id
                                where a.workspace_id=@ws and a.bank_item_id=b.id and i.erased_at is null)
               and not exists (select 1 from refund f join sales_invoice i on i.workspace_id=f.workspace_id and i.id=f.invoice_id
                                where f.workspace_id=@ws and f.bank_item_id=b.id and i.erased_at is null)
               and not exists (select 1 from bill_payment p join purchase_bill pb on pb.workspace_id=p.workspace_id and pb.id=p.bill_id
                                where p.workspace_id=@ws and p.bank_item_id=b.id and pb.erased_at is null)
            """, new { ws }, tx)).ToList();
        var bankItems = bankCandidates.Where(b =>
        {
            int own = D(b.booking_date).Year;
            int last = b.last_date is null ? own : Math.Max(own, D(b.last_date).Year);
            return closed.Contains(own) && closed.Contains(last) && today >= EraseFrom(last, (int?)b.years ?? DefaultYears);
        }).ToList();
        if (bankItems.Count > 0)
        {
            var ids = bankItems.Select(b => (Guid)b.id).ToArray();
            await c.ExecuteAsync(
                """
                update bank_item set counterparty_name='', counterparty_iban='', description=@ph, bank_reference='', fingerprint='erased:' || id::text, erased_at=now()
                 where workspace_id=@ws and id = any(@ids)
                """, new { ws, ph = Placeholder, ids }, tx);
            await EraseEntries(c, tx, ws, bankItems.Where(b => b.journal_entry_id is not null).Select(b => (Guid)b.journal_entry_id).ToArray());
            var bookings = (await c.QueryAsync("select id, journal_entry_id, reversal_entry_id from bank_booking where workspace_id=@ws and bank_item_id = any(@ids)", new { ws, ids }, tx)).ToList();
            await c.ExecuteAsync("update bank_booking set description=@ph, reversal_reason=case when reversal_reason is null then null else @ph end where workspace_id=@ws and bank_item_id = any(@ids)",
                new { ws, ph = Placeholder, ids }, tx);
            await EraseEntries(c, tx, ws, bookings.SelectMany(b => new[] { (Guid?)b.journal_entry_id, (Guid?)b.reversal_entry_id }).OfType<Guid>().ToArray());
            await EraseAudit(c, tx, ws, [.. ids, .. bookings.Select(b => (Guid)b.id)]);
        }

        // 4. Bank files: when every row is erased, or a preview that was never committed and is past retention.
        var imports = (await c.QueryAsync<Guid>(
            """
            select m.id from bank_import m
             where m.workspace_id=@ws and m.erased_at is null
               and ((exists (select 1 from bank_item b where b.workspace_id=@ws and b.import_id=m.id)
                     and not exists (select 1 from bank_item b where b.workspace_id=@ws and b.import_id=m.id and b.erased_at is null))
                 or (m.status='preview' and not exists (select 1 from bank_item b where b.workspace_id=@ws and b.import_id=m.id)
                     and extract(year from m.created_at at time zone 'Europe/Amsterdam')::int + @years < @year))
            """, new { ws, years = DefaultYears, year = today.Year }, tx)).ToArray();
        if (imports.Length > 0)
        {
            await c.ExecuteAsync("update bank_import set raw_content='', file_name='verwijderd.csv', erased_at=now() where workspace_id=@ws and id = any(@imports)", new { ws, imports }, tx);
            await EraseAudit(c, tx, ws, imports);
        }

        // 5. Drafts never issued, dated more than 7 years ago: not part of the records, deleted.
        var drafts = await c.ExecuteAsync("delete from sales_invoice where workspace_id=@ws and status='draft' and extract(year from invoice_date)::int + @years < @year",
            new { ws, years = DefaultYears, year = today.Year }, tx);

        // Quotes, final or not, from more than 7 years ago. Nothing is booked on a quote, so it is deleted as a whole.
        // A quote that became an invoice stays as long as that invoice: it shows what was agreed.
        var quotes = (await c.QueryAsync<Guid>(
            """
            delete from quote q where q.workspace_id=@ws and extract(year from q.quote_date)::int + @years < @year
               and not exists (select 1 from sales_invoice i where i.workspace_id=@ws and i.id=q.invoice_id and i.erased_at is null)
            returning id
            """,
            new { ws, years = DefaultYears, year = today.Year }, tx)).ToArray();
        await EraseAudit(c, tx, ws, quotes);

        // 6. Parties whose every invoice or bill is erased, and parties that never had one and were last created or
        //    changed more than 7 years ago. A party on a draft or quote that still exists is in use and stays.
        var parties = (await c.QueryAsync<Guid>(
            """
            select p.id from party p
             where p.workspace_id=@ws and p.erased_at is null
               and (exists (select 1 from sales_invoice i where i.workspace_id=@ws and i.customer_id=p.id and i.status='issued')
                    or exists (select 1 from purchase_bill b where b.workspace_id=@ws and b.supplier_id=p.id)
                    or extract(year from greatest(p.created_at, (select max(e.created_at) from audit_event e
                         where e.workspace_id=@ws and e.target_type='party' and e.target_id=p.id)) at time zone 'Europe/Amsterdam')::int + @years < @year)
               and not exists (select 1 from sales_invoice i where i.workspace_id=@ws and i.customer_id=p.id and i.status='draft')
               and not exists (select 1 from quote q where q.workspace_id=@ws and q.customer_id=p.id)
               and not exists (select 1 from sales_invoice i where i.workspace_id=@ws and i.customer_id=p.id and i.status='issued' and i.erased_at is null)
               and not exists (select 1 from purchase_bill b where b.workspace_id=@ws and b.supplier_id=p.id and b.erased_at is null)
            """, new { ws, years = DefaultYears, year = today.Year }, tx)).ToArray();
        if (parties.Length > 0)
        {
            await c.ExecuteAsync(
                """
                update party set name=@name, address_line='', postal_code='', city='', kvk_number='', vat_number='', email='', erased_at=now()
                 where workspace_id=@ws and id = any(@parties)
                """, new { ws, name = PartyName, parties }, tx);
            await EraseAudit(c, tx, ws, parties);
        }

        // Replayed API responses can hold personal data; nothing older than the shortest retention needs a replay.
        await c.ExecuteAsync("delete from idempotency_key where workspace_id=@ws and extract(year from created_at at time zone 'Europe/Amsterdam')::int + @years < @year",
            new { ws, years = DefaultYears, year = today.Year }, tx);

        var counts = new RetentionCounts(invoices.Length, bills.Length, bankItems.Count, imports.Length, parties.Length, drafts, quotes.Length);
        if (invoices.Length + bills.Length + bankItems.Count + imports.Length + parties.Length + drafts + quotes.Length > 0)
            await c.ExecuteAsync(
                """
                insert into audit_event (workspace_id, actor_id, action, target_type, target_id, data, correlation_id)
                values (@ws, null, 'retention.erased', 'workspace', @ws, @data::jsonb, 'job:retention')
                """, new { ws, data = JsonSerializer.Serialize(new { today = today.ToString("yyyy-MM-dd"), counts }, Api.JsonOptions) }, tx);
        await tx.CommitAsync();
        return counts;
    }

    static async Task EraseEntries(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, Guid[] entries)
    {
        if (entries.Length == 0) return;
        await c.ExecuteAsync("update journal_entry set description=@ph where workspace_id=@ws and id = any(@entries) and description <> @ph", new { ws, ph = Placeholder, entries }, tx);
        await c.ExecuteAsync("update journal_line set description=@ph where workspace_id=@ws and entry_id = any(@entries) and description <> '' and description <> @ph", new { ws, ph = Placeholder, entries }, tx);
    }

    internal static async Task EraseAudit(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, Guid[] targets)
    {
        if (targets.Length == 0) return;
        await c.ExecuteAsync("update audit_event set data='{\"erased\":true}'::jsonb where workspace_id=@ws and target_id = any(@targets) and data <> '{\"erased\":true}'::jsonb",
            new { ws, targets }, tx);
    }

    // ------------------------------------------------------------------ API

    /// <summary>What the job would do: settings, legal hold, and per case why it is kept or from when it can be erased.</summary>
    public static async Task<object> Overview(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        var today = InvoiceDeadline.DutchToday();
        await using var c = await ctx.Db.OpenAsync();
        var w = await c.QuerySingleAsync("select retention_hold, retention_hold_reason, retention_hold_at from workspace where id=@ws", new { ws = ctx.WorkspaceId });
        var closed = await ClosedYears(c, null, ctx.WorkspaceId);
        var cases = (await SalesCases(c, null, ctx.WorkspaceId)).Select(k => (Kind: "invoice", K: k))
            .Concat((await BillCases(c, null, ctx.WorkspaceId)).Select(k => (Kind: "bill", K: k))).ToList();
        object Summ(string kind) => new
        {
            total = cases.Count(x => x.Kind == kind),
            open = cases.Count(x => x.Kind == kind && KeepReason(x.K, today, closed) == "OPEN"),
            yearNotClosed = cases.Count(x => x.Kind == kind && KeepReason(x.K, today, closed) == "YEAR_NOT_CLOSED"),
            running = cases.Count(x => x.Kind == kind && KeepReason(x.K, today, closed) == "RETENTION_RUNNING"),
            due = cases.Count(x => x.Kind == kind && KeepReason(x.K, today, closed) is null),
        };
        var next = cases.Where(x => x.K.Outstanding == 0 && closed.Contains(x.K.LastDate.Year))
            .Select(x => EraseFrom(x.K.LastDate.Year, x.K.Years)).Where(d => d > today).DefaultIfEmpty().Min();
        var accounts = await c.QueryAsync("select code, name from account where workspace_id=@ws and retention_years=10 order by code", new { ws = ctx.WorkspaceId });
        var erased = await c.QuerySingleAsync(
            """
            select (select count(*)::int from sales_invoice where workspace_id=@ws and erased_at is not null) as invoices,
                   (select count(*)::int from purchase_bill where workspace_id=@ws and erased_at is not null) as bills,
                   (select count(*)::int from bank_item where workspace_id=@ws and erased_at is not null) as bank_items,
                   (select count(*)::int from party where workspace_id=@ws and erased_at is not null) as parties
            """, new { ws = ctx.WorkspaceId });
        return new
        {
            today = today.ToString("yyyy-MM-dd"),
            defaultYears = DefaultYears, realEstateYears = RealEstateYears,
            hold = (bool)w.retention_hold, holdReason = (string?)w.retention_hold_reason, holdSince = w.retention_hold_at,
            invoices = Summ("invoice"), bills = Summ("bill"),
            nextEraseFrom = next == default ? null : next.ToString("yyyy-MM-dd"),
            realEstateAccounts = accounts.Select(a => new { code = (string)a.code, name = (string)a.name }),
            erased = new { invoices = (int)erased.invoices, bills = (int)erased.bills, bankItems = (int)erased.bank_items, parties = (int)erased.parties },
        };
    }

    /// <summary>Legal hold (for example during an audit, objection or appeal): nothing is erased while it is on. Owner only.</summary>
    public static async Task<object> SetHold(Ctx ctx, RetentionHoldInput input)
    {
        ctx.Require(Permission.ManageRetention);
        var reason = (input.Reason ?? "").Trim();
        if (input.Hold && reason.Length < 5) throw AppError.Invalid("Geef een reden van minstens 5 tekens, bijvoorbeeld 'boekenonderzoek Belastingdienst'.");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            await c.ExecuteAsync(
                "update workspace set retention_hold=@hold, retention_hold_reason=@reason, retention_hold_at=case when @hold then now() else null end where id=@ws",
                new { ws = ctx.WorkspaceId, hold = input.Hold, reason = input.Hold ? reason : null }, tx);
            await ctx.Audit(c, tx, input.Hold ? "retention.hold_set" : "retention.hold_lifted", "workspace", ctx.WorkspaceId, new { reason = input.Hold ? reason : null });
            return (object)new { hold = input.Hold, holdReason = input.Hold ? reason : null };
        });
    }

    /// <summary>Keeps one purchase bill 10 years, for example a renovation, or back to the term of its account. Owner only, as for an account.</summary>
    public static async Task<object> SetBillYears(Ctx ctx, Guid id, BillRetentionInput input)
    {
        ctx.Require(Permission.ManageRetention);
        if (input.Years is not (DefaultYears or RealEstateYears)) throw AppError.Invalid("Kies 7 of 10 jaar.");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var bill = await c.QuerySingleOrDefaultAsync("select retention_years, erased_at from purchase_bill where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
                ?? throw AppError.NotFound("Inkoopfactuur niet gevonden");
            if (bill.erased_at is not null) throw AppError.Conflict("ERASED", "De gegevens van deze inkoopfactuur zijn al verwijderd.");
            await c.ExecuteAsync("update purchase_bill set retention_years=@years where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id, years = input.Years }, tx);
            await ctx.Audit(c, tx, "bill.retention_changed", "purchase_bill", id, new { from = (int)bill.retention_years, to = input.Years });
            return (object)new { id, years = input.Years };
        });
    }

    /// <summary>Marks an account as holding data on real estate (10 years) or back to the standard 7 years. Owner only.</summary>
    public static async Task<object> SetAccountYears(Ctx ctx, string code, AccountRetentionInput input)
    {
        ctx.Require(Permission.ManageRetention);
        if (input.Years is not (DefaultYears or RealEstateYears)) throw AppError.Invalid("Kies 7 of 10 jaar.");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var old = await c.QuerySingleOrDefaultAsync<int?>("select retention_years from account where workspace_id=@ws and code=@code for update", new { ws = ctx.WorkspaceId, code }, tx)
                ?? throw AppError.NotFound("Rekening niet gevonden");
            await c.ExecuteAsync("update account set retention_years=@years where workspace_id=@ws and code=@code", new { ws = ctx.WorkspaceId, code, years = input.Years }, tx);
            await ctx.Audit(c, tx, "account.retention_changed", "account", null, new { code, from = old, to = input.Years });
            return (object)new { code, years = input.Years };
        });
    }
}
