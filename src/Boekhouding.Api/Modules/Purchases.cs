using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

public sealed record UploadInput(string? FileName, string? ContentBase64);
public sealed record BillInput(Guid SupplierId, string? SupplierReference, string? BillDate, string? DueDate, string? Description,
    string? ExpenseAccountCode, string? VatCode, string? Net, string? Vat, Guid? DocumentId, string? CostCentre = null);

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

    /// <summary>Supplier bill: expense + input VAT against payables. Fully deductible VAT only.</summary>
    public static async Task<Recorded> PostBill(Ctx ctx, BillInput b, string? idemKey)
    {
        ctx.Require(Permission.Post);
        var reference = (b.SupplierReference ?? "").Trim();
        if (reference.Length is 0 or > 100 || (b.Description ?? "").Trim().Length == 0) throw AppError.Invalid("Factuurnummer en omschrijving zijn verplicht.");
        if (!Sales.IsDate(b.BillDate) || !Sales.IsDate(b.DueDate)) throw AppError.Invalid("Datums als jjjj-mm-dd.");
        VatTreatment t;
        try { t = Domain.Vat.RequireEnabled(b.VatCode ?? ""); }
        catch (VatBlockedException e) { throw AppError.Conflict("VAT_TREATMENT_BLOCKED", e.Message); }
        decimal net, vat;
        try { net = Money.Parse(b.Net); vat = b.Vat is null ? Money.VatOn(net, t.RateBp) : Money.Parse(b.Vat); }
        catch (MoneyException e) { throw AppError.Invalid(e.Message); }
        if (net <= 0 || vat < 0) throw AppError.Invalid("Bedragen moeten positief zijn.");
        var computed = Money.VatOn(net, t.RateBp);
        if (Math.Abs(vat - computed) > 0.01m)
            throw AppError.Invalid($"Het btw-bedrag ({b.Vat}) wijkt af van {t.Label} over {b.Net} ({Money.Str(computed)}). Controleer de bon.");

        return await Idempotency.Run(ctx, idemKey, "purchase_bill.post", b, async (c, tx) =>
        {
            var supName = await c.QuerySingleOrDefaultAsync<string>("select name from party where workspace_id=@ws and id=@id and kind='supplier'", new { ws = ctx.WorkspaceId, id = b.SupplierId }, tx)
                ?? throw AppError.NotFound("Leverancier niet gevonden");
            var dup = await c.QuerySingleOrDefaultAsync<Guid?>("select id from purchase_bill where workspace_id=@ws and supplier_id=@s and supplier_reference=@r",
                new { ws = ctx.WorkspaceId, s = b.SupplierId, r = reference }, tx);
            if (dup is not null) throw AppError.Conflict("DUPLICATE_BILL", "Deze leveranciersfactuur (zelfde leverancier en factuurnummer) is al geboekt.", new { billId = dup });
            if (b.DocumentId is Guid docId && !await c.ExecuteScalarAsync<bool>("select exists(select 1 from document where workspace_id=@ws and id=@docId and kind='receipt')", new { ws = ctx.WorkspaceId, docId }, tx))
                throw AppError.NotFound("Document niet gevonden");
            var expense = await Ledger.AccountByCode(c, tx, ctx.WorkspaceId, b.ExpenseAccountCode ?? "");
            if (expense.Type != "expense") throw AppError.Invalid("Kies een kostenrekening.");
            var cc = await CostCentres.ResolveForNewLine(c, tx, ctx.WorkspaceId, b.CostCentre) ?? await CostCentres.Default(c, tx, ctx.WorkspaceId);
            var id = Guid.NewGuid();
            var gross = net + vat;
            var posted = await Ledger.Post(c, tx, ctx, new PostingCommand(b.BillDate!, $"Inkoopfactuur {reference} – {supName}", "purchase_bill", id, $"purchase_bill:{id}",
            [
                new PostingLine(expense.Id, net, 0, b.SupplierId, b.Description!.Trim(), cc),
                new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "vat_input"), vat, 0, null, $"Voorbelasting {t.Label}"),
                new PostingLine(await Ledger.AccountByRole(c, tx, ctx.WorkspaceId, "payables"), 0, gross, b.SupplierId, reference),
            ]));
            await c.ExecuteAsync(
                """
                insert into purchase_bill (workspace_id, id, supplier_id, supplier_reference, bill_date, due_date, description, expense_account_id, vat_code, net, vat, gross, document_id, journal_entry_id, created_by, cost_centre_id)
                values (@ws,@id,@sup,@ref,@bd::date,@dd::date,@desc,@exp,@code,@net,@vat,@gross,@doc,@entry,@actor,@cc)
                """,
                new { ws = ctx.WorkspaceId, id, sup = b.SupplierId, @ref = reference, bd = b.BillDate, dd = b.DueDate, desc = b.Description!.Trim(), exp = expense.Id, code = t.Code,
                    net, vat, gross, doc = b.DocumentId, entry = posted.EntryId, actor = ctx.UserId, cc }, tx);
            await c.ExecuteAsync(
                """
                insert into tax_fact (workspace_id, source_type, source_id, journal_entry_id, tax_date, vat_code, rubric, base, vat, rule_version)
                values (@ws,'purchase_bill',@id,@entry,@d::date,@code,@rubric,@net,@vat,@rule)
                """, new { ws = ctx.WorkspaceId, id, entry = posted.EntryId, d = b.BillDate, code = t.Code, rubric = t.PurchaseRubric, net, vat, rule = Domain.Vat.RuleVersion }, tx);
            await ctx.Audit(c, tx, "bill.posted", "purchase_bill", id, new { gross = Money.Str(gross), reference });
            return (201, (object)new { id, journalEntryId = posted.EntryId, net = Money.Str(net), vat = Money.Str(vat), gross = Money.Str(gross) });
        });
    }

    public static async Task<object> ListBills(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select b.id, b.supplier_reference, b.bill_date, b.due_date, b.description, b.vat_code, b.net, b.vat, b.gross, b.document_id, p.name as supplier_name, cc.code as cost_centre
              from purchase_bill b join party p on p.workspace_id=b.workspace_id and p.id=b.supplier_id
              left join cost_centre cc on cc.workspace_id=b.workspace_id and cc.id=b.cost_centre_id
             where b.workspace_id=@ws order by b.bill_date desc
            """, new { ws = ctx.WorkspaceId }));
    }
}
