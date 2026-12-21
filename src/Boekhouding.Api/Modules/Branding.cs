using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

/// <summary>The workspace logo on invoice PDFs (migration 018). Only the owner changes it; everyone in the workspace sees it.</summary>
public static class Branding
{
    public static async Task<object> SetLogo(Ctx ctx, UploadInput input)
    {
        ctx.Require(Permission.ManageSettings);
        if (input.ContentBase64 is null) throw AppError.Invalid("Bestand ontbreekt.");
        byte[] buf;
        try { buf = Convert.FromBase64String(input.ContentBase64); } catch (FormatException) { throw AppError.Invalid("Ongeldige bestandsinhoud."); }
        if (buf.Length == 0) throw AppError.Invalid("Het bestand is leeg.");
        PdfImage img;
        // The same parser the PDF uses: what is accepted here always prints.
        try { img = PdfImage.Parse(buf); } catch (FormatException e) { throw AppError.Invalid(e.Message); }
        catch (Exception) { throw AppError.Invalid("Het logo kan niet worden gelezen. Sla het opnieuw op als PNG of JPEG."); }
        var mime = img.Filter == "/DCTDecode" ? "image/jpeg" : "image/png";
        var name = Regex.Replace(input.FileName ?? "logo", @"[^\w.\- ]", "_");
        name = name.Length == 0 ? "logo" : name[..Math.Min(120, name.Length)];
        var sha = Convert.ToHexStringLower(SHA256.HashData(buf));
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var id = await c.QuerySingleAsync<Guid>(
                """
                insert into document (workspace_id, kind, file_name, mime_type, size_bytes, sha256, content, created_by)
                values (@ws,'logo',@name,@mime,@size,@sha,@buf,@actor) returning id
                """, new { ws = ctx.WorkspaceId, name, mime, size = buf.Length, sha, buf, actor = ctx.UserId }, tx);
            await c.ExecuteAsync("update workspace set logo_document_id=@id where id=@ws", new { ws = ctx.WorkspaceId, id }, tx);
            await ctx.Audit(c, tx, "workspace.logo_set", "document", id, new { sha256 = sha, mime, width = img.Width, height = img.Height });
            return (object)new { documentId = id, mimeType = mime, width = img.Width, height = img.Height, sha256 = sha };
        });
    }

    public static async Task<object> RemoveLogo(Ctx ctx)
    {
        ctx.Require(Permission.ManageSettings);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            // The document itself stays (append-only): invoices issued with it still refer to it.
            var old = await c.QuerySingleOrDefaultAsync<Guid?>("update workspace w set logo_document_id=null from workspace o where w.id=o.id and w.id=@ws returning o.logo_document_id", new { ws = ctx.WorkspaceId }, tx);
            if (old is Guid id) await ctx.Audit(c, tx, "workspace.logo_removed", "document", id);
            return (object)new { removed = old is not null };
        });
    }

    public static async Task<(string Mime, byte[] Content)?> GetLogo(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var d = await c.QuerySingleOrDefaultAsync(
            "select d.mime_type, d.content from workspace w join document d on d.workspace_id=w.id and d.id=w.logo_document_id where w.id=@ws", new { ws = ctx.WorkspaceId });
        return d is null ? null : ((string)d.mime_type, (byte[])d.content);
    }
}
