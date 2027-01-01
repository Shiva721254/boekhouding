using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record UploadInput(string? FileName, string? ContentBase64);
public sealed record BillInput(Guid SupplierId, string? SupplierReference, string? BillDate, string? DueDate, string? Description,
    string? ExpenseAccountCode, string? VatCode, string? Net, string? Vat, Guid? DocumentId, string? CostCentre = null, string? BookingDate = null, string? SupplyDate = null, AssetInput? Asset = null, bool? KeepTenYears = null);

public static class Purchases
{
    public const int MaxUploadBytes = 10 * 1024 * 1024;

    /// <summary>Only PDF, PNG and JPEG, recognised by their first bytes, never by name or client type.</summary>
    public static string? SniffMime(byte[] b)
    {
        if (b.Length >= 5 && b[0] == '%' && b[1] == 'P' && b[2] == 'D' && b[3] == 'F' && b[4] == '-') return "application/pdf";
        if (b.Length >= 8 && b.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return "image/png";
        if (b.Length >= 3 && b[0] == 0xff && b[1] == 0xd8 && b[2] == 0xff) return "image/jpeg";
        return null;
    }

    public static async Task<object> UploadReceipt(Ctx ctx, UploadInput input)
    {
        ctx.Require(Permission.Post);
        if (input.ContentBase64 is null || input.FileName is null) throw AppError.Invalid("Bestand ontbreekt.");
        byte[] buf;
        try { buf = Convert.FromBase64String(input.ContentBase64); } catch (FormatException) { throw AppError.Invalid("Ongeldige bestandsinhoud."); }
        if (buf.Length == 0) throw AppError.Invalid("Het bestand is leeg.");
        if (buf.Length > MaxUploadBytes) throw AppError.Invalid("Het bestand is groter dan 10 MB.");
        var mime = SniffMime(buf) ?? throw AppError.Invalid("Alleen PDF, PNG of JPEG is toegestaan.");
        var name = Regex.Replace(input.FileName, @"[^\w.\- ]", "_");
        name = name.Length == 0 ? "bon" : name[..Math.Min(120, name.Length)];
        var sha = Convert.ToHexStringLower(SHA256.HashData(buf));
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var id = await c.QuerySingleAsync<Guid>(
                """
                insert into document (workspace_id, kind, file_name, mime_type, size_bytes, sha256, content, created_by)
                values (@ws,'receipt',@name,@mime,@size,@sha,@buf,@actor) returning id
                """, new { ws = ctx.WorkspaceId, name, mime, size = buf.Length, sha, buf, actor = ctx.UserId }, tx);
            await ctx.Audit(c, tx, "document.uploaded", "document", id, new { sha256 = sha, mime, size = buf.Length });
            return (object)new { id, sha256 = sha, mimeType = mime, sizeBytes = buf.Length };
        });
    }

    public static async Task<(string FileName, string Mime, byte[] Content, string Sha256)> GetDocument(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var d = await c.QuerySingleOrDefaultAsync("select file_name, mime_type, content, sha256 from document where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id })
            ?? throw AppError.NotFound("Document niet gevonden");
        return ((string)d.file_name, (string)d.mime_type, (byte[])d.content, (string)d.sha256);
    }

    /// <summary>
    /// Supplier bill: expense + input VAT against payables. Fully deductible VAT only. When the buyer calculates the VAT
    /// (from abroad, or reverse-charged), the supplier is owed the net amount and the VAT is both due and deductible.
    /// </summary>
    public static async Task<Recorded> PostBill(Ctx ctx, BillInput b, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var reference = (b.SupplierReference ?? "").Trim();
        if (reference.Length is 0 or > 100 || (b.Description ?? "").Trim().Length == 0) throw AppError.Invalid("Factuurnummer en omschrijving zijn verplicht.");
        if (!Sales.IsDate(b.BillDate) || !Sales.IsDate(b.DueDate)) throw AppError.Invalid("Datums als jjjj-mm-dd.");
        VatTreatment t;
        try { t = Domain.Vat.RequireForPurchase(b.VatCode ?? ""); }
        catch (VatBlockedException e) { throw AppError.Conflict("VAT_TREATMENT_BLOCKED", e.Message); }
        decimal net, vat;
        try { net = Money.Parse(b.Net); vat = b.Vat is null ? Money.VatOn(net, t.RateBp) : Money.Parse(b.Vat); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (net <= 0 || vat < 0) throw AppError.Invalid("Bedragen moeten positief zijn.");
        var computed = Money.VatOn(net, t.RateBp);
        if (Math.Abs(vat - computed) > 0.01m)
            throw AppError.Invalid($"Het btw-bedrag ({b.Vat}) wijkt af van {t.Label} over {b.Net} ({Money.Str(computed)}). Controleer de bon.");

        var selfAssessed = t.DueRubric is not null;
        if (selfAssessed && b.Vat is not null) throw AppError.Invalid("Bij deze btw-behandeling rekent de leverancier geen btw. Laat het btw-bedrag leeg; de app berekent het.");
        if (b.SupplyDate is not null && (!selfAssessed || !Sales.IsDate(b.SupplyDate))) throw AppError.Invalid("Een leverdatum (jjjj-mm-dd) hoort alleen bij inkoop waarover je zelf de btw berekent.");
        var charged = selfAssessed ? 0 : vat;
        var taxDate = CrossBorder.TaxDate(t, DateOnly.ParseExact(b.BillDate!, "yyyy-MM-dd"), b.SupplyDate is null ? null : DateOnly.ParseExact(b.SupplyDate, "yyyy-MM-dd")).ToString("yyyy-MM-dd");

        return await Idempotency.Run(ctx, idemKey, "purchase_bill.post", b, async (c, tx) =>
        {
            var supplier = await c.QuerySingleOrDefaultAsync("select name, country from party where workspace_id=@ws and id=@id and kind='supplier' and erased_at is null", new { ws = ctx.WorkspaceId, id = b.SupplierId }, tx)
                ?? throw AppError.NotFound("Leverancier niet gevonden");
            string supName = supplier.name, country = supplier.country;
            if (!CrossBorder.Fits(t.Region, country))
                throw AppError.Conflict("SUPPLIER_COUNTRY", $"\"{t.Label}\" past niet bij het land van deze leverancier ({country}). Kies een andere btw-behandeling, of pas de landcode aan bij Relaties.");
            var dup = await c.QuerySingleOrDefaultAsync<Guid?>("select id from purchase_bill where workspace_id=@ws and supplier_id=@s and supplier_reference=@r and reversal_entry_id is null",
                new { ws = ctx.WorkspaceId, s = b.SupplierId, r = reference }, tx);
            if (dup is not null) throw AppError.Conflict("DUPLICATE_BILL", "Deze leveranciersfactuur (zelfde leverancier en factuurnummer) is al geboekt.", new { billId = dup });
            if (b.DocumentId is Guid docId && !await c.ExecuteScalarAsync<bool>("select exists(select 1 from document where workspace_id=@ws and id=@docId and kind='receipt')", new { ws = ctx.WorkspaceId, docId }, tx))
                throw AppError.NotFound("Document niet gevonden");
            var costAccount = b.Asset is null ? await ExpenseAccount(c, tx, ctx, b.ExpenseAccountCode) : await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "fixed_assets");
            var cc = await CostCentres.ResolveForNewLine(c, tx, ctx.WorkspaceId, b.CostCentre) ?? await CostCentres.Default(c, tx, ctx.WorkspaceId);
            var id = Guid.NewGuid();
            var gross = net + charged;
            var deductible = !await SmallBusiness.RequirePurchaseFits(c, tx, ctx.WorkspaceId, t, taxDate);
            var cost = deductible ? net : net + vat;
            var plan = b.Asset is null ? null : FixedAssets.Plan(b.Asset, cost, DateOnly.ParseExact(b.BillDate!, "yyyy-MM-dd"));
            // A bill that turns up after its VAT return was filed is booked later, as a correction of that return.
            var date = await VatCorrections.BookingDate(c, tx, ctx.WorkspaceId, taxDate, b.BookingDate);
            List<PostingLine> lines =
            [
                new PostingLine(costAccount, cost, 0, b.SupplierId, b.Description!.Trim(), plan is null ? cc : null), // no kostenplaats on the balance sheet
                new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "payables"), 0, gross, b.SupplierId, reference),
            ];
            if (deductible) lines.Add(new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "vat_input"), vat, 0, null, $"Voorbelasting {t.Label}"));
            if (selfAssessed) lines.Add(new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "vat_output"), 0, vat, null, $"Verschuldigde btw {t.Label}"));
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(date, $"Inkoopfactuur {reference} – {supName}", "purchase_bill", id, $"purchase_bill:{id}", lines));
            await c.ExecuteAsync(
                """
                insert into purchase_bill (workspace_id, id, supplier_id, supplier_reference, bill_date, due_date, description, expense_account_id, vat_code, net, vat, gross, document_id, journal_entry_id, created_by, cost_centre_id, supply_date, retention_years)
                values (@ws,@id,@sup,@ref,@bd::date,@dd::date,@desc,@exp,@code,@net,@vat,@gross,@doc,@entry,@actor,@cc,@supplied::date,@years)
                """,
                new { ws = ctx.WorkspaceId, id, sup = b.SupplierId, @ref = reference, bd = b.BillDate, dd = b.DueDate, desc = b.Description!.Trim(), exp = costAccount, code = t.Code,
                    net, vat = charged, gross, doc = b.DocumentId, entry = posted.EntryId, actor = ctx.UserId, cc, supplied = b.SupplyDate,
                    years = b.KeepTenYears == true ? Retention.RealEstateYears : Retention.DefaultYears }, tx);
            if (plan is not null) await FixedAssets.Register(c, tx, ctx, id, plan);
            List<string> rubrics = [];
            if (selfAssessed) rubrics.Add(t.DueRubric!);
            if (deductible) rubrics.Add(t.PurchaseRubric);
            foreach (var rubric in rubrics) await c.ExecuteAsync(
                """
                insert into tax_fact (workspace_id, source_type, source_id, journal_entry_id, tax_date, vat_code, rubric, base, vat, rule_version, corrects_date)
                values (@ws,'purchase_bill',@id,@entry,@d::date,@code,@rubric,@net,@vat,@rule,@corrects::date)
                """, new { ws = ctx.WorkspaceId, id, entry = posted.EntryId, d = date, corrects = date == taxDate ? null : taxDate, code = t.Code, rubric, net, vat, rule = Domain.Vat.RuleVersion }, tx);
            await ctx.Audit(c, tx, "bill.posted", "purchase_bill", id, new { gross = Money.Str(gross), reference });
            return (201, (object)new { id, journalEntryId = posted.EntryId, net = Money.Str(net), vat = Money.Str(charged), gross = Money.Str(gross), selfAssessedVat = selfAssessed ? Money.Str(vat) : null });
        });
    }

    static async Task<Guid> ExpenseAccount(NpgsqlConnection c, NpgsqlTransaction tx, Ctx ctx, string? code)
    {
        var account = await Ledger.AccountByCode(c, tx, ctx.WorkspaceId, code ?? "");
        return account.Type == "expense" && account.SystemRole is null ? account.Id : throw AppError.Invalid("Kies een kostenrekening.");
    }

    /// <summary>
    /// Takes back a wrongly booked bill with the exact mirror of its entry and VAT fact, on the date it was booked. So
    /// the period and the VAT return of that date end at zero for this bill. When that return is already filed, the mirror goes
    /// on a later date and its VAT counts as a correction of the filed return.
    /// </summary>
    public static async Task<Recorded> ReverseBill(Ctx ctx, Guid billId, ReverseInput input, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var reason = (input.Reason ?? "").Trim();
        if (reason.Length is < 3 or > 500) throw AppError.Invalid("Geef een reden voor het terugdraaien (3 tot 500 tekens).");
        return await Idempotency.Run(ctx, idemKey, "purchase_bill.reverse", new { billId, reason, input.Date }, async (c, tx) =>
        {
            // The same row lock as a payment takes, so a bill cannot be paid and reversed at the same time.
            var b = await c.QuerySingleOrDefaultAsync("select * from purchase_bill where workspace_id=@ws and id=@billId for update", new { ws = ctx.WorkspaceId, billId }, tx)
                ?? throw AppError.NotFound("Inkoopfactuur niet gevonden");
            if ((string)b.kind != "bill") throw AppError.Conflict("NOT_REVERSIBLE", "Een openstaande post uit je vorige administratie kan hier niet worden teruggedraaid.");
            if (b.reversal_entry_id is not null) throw AppError.Conflict("ALREADY_REVERSED", "Deze inkoopfactuur is al teruggedraaid.");
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from bill_payment where workspace_id=@ws and bill_id=@billId and reversal_entry_id is null)", new { ws = ctx.WorkspaceId, billId }, tx))
                throw AppError.Conflict("BILL_HAS_PAYMENTS", "Aan deze inkoopfactuur is een betaling gekoppeld. Draai eerst die betaling terug.");
            await FixedAssets.RequireUntouched(c, tx, ctx.WorkspaceId, billId);
            string reference = b.supplier_reference;
            Guid entry = b.journal_entry_id;
            string booked = Rows.Date(await c.QuerySingleAsync<DateTime>("select posting_date::timestamp from journal_entry where workspace_id=@ws and id=@entry", new { ws = ctx.WorkspaceId, entry }, tx));
            var date = await VatCorrections.BookingDate(c, tx, ctx.WorkspaceId, booked, input.Date);
            var mirror = (await c.QueryAsync("select account_id, debit, credit, party_id, description, cost_centre_id from journal_line where workspace_id=@ws and entry_id=@entry order by line_no", new { ws = ctx.WorkspaceId, entry }, tx))
                .Select(l => new PostingLine((Guid)l.account_id, (decimal)l.credit, (decimal)l.debit, (Guid?)l.party_id, (string)l.description, (Guid?)l.cost_centre_id)).ToList();
            Guid reversal;
            try
            {
                reversal = (await Ledger.Post(c, tx, ctx, new PostingCommand(date, $"Inkoopfactuur teruggedraaid ({reference}): {reason}",
                    "purchase_bill_reversal", billId, $"purchase_bill_reversal:{billId}", mirror, entry))).EntryId;
            }
            catch (AppError e) when (e.Code == "PERIOD_CLOSED")
            {
                throw AppError.Conflict("PERIOD_CLOSED", date == booked
                    ? "De periode van deze inkoopfactuur is afgesloten. Is de btw-aangifte al ingediend, markeer die dan eerst bij Rapporten, Btw. Zo niet, heropen dan de periode."
                    : "De periode van de gekozen boekdatum is afgesloten. Kies een latere datum.");
            }
            await c.ExecuteAsync(
                $"""
                insert into tax_fact (workspace_id, source_type, source_id, journal_entry_id, tax_date, vat_code, rubric, base, vat, rule_version, corrects_date)
                select workspace_id, 'purchase_bill_reversal', source_id, @reversal, @date::date, vat_code, rubric, -base, -vat, rule_version,
                       case when tax_date = @date::date or {VatCorrections.InSupplementSql} then corrects_date else tax_date end
                  from tax_fact t where workspace_id=@ws and journal_entry_id=@entry
                """, new { ws = ctx.WorkspaceId, reversal, entry, date }, tx);
            await c.ExecuteAsync("update purchase_bill set reversal_entry_id=@reversal, reversed_at=now(), reversed_by=@actor, reversal_reason=@reason where workspace_id=@ws and id=@billId",
                new { ws = ctx.WorkspaceId, billId, reversal, actor = ctx.UserId, reason }, tx);
            await ctx.Audit(c, tx, "bill.reversed", "purchase_bill", billId, new { gross = Money.Str((decimal)b.gross), reference, reason, reversalEntryId = reversal });
            return (200, (object)new { billId, reversalEntryId = reversal });
        });
    }
}
