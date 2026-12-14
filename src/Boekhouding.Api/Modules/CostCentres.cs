using System.Text.RegularExpressions;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record CostCentreInput(string? Code, string? Name);
public sealed record CostCentrePatch(string? Name, bool? IsActive, bool? MakeDefault);

/// <summary>
/// Kostenplaatsen: management labels on revenue and expense lines (one ledger, one VAT return, results
/// per project). The database requires one on every result line (migration 004); documents that name
/// none get the workspace default.
/// </summary>
public static partial class CostCentres
{
    [GeneratedRegex("^[A-Z0-9][A-Z0-9_-]{0,11}$")]
    private static partial Regex CodePattern();

    public static string NormalizeCode(string? code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        if (!CodePattern().IsMatch(c)) throw AppError.Invalid("Code van de kostenplaats: 1 tot 12 tekens, alleen letters, cijfers, - en _.");
        return c;
    }

    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select cc.id, cc.code, cc.name, cc.is_active, (w.default_cost_centre_id = cc.id) as is_default
              from cost_centre cc join workspace w on w.id = cc.workspace_id
             where cc.workspace_id=@ws order by cc.code
            """, new { ws = ctx.WorkspaceId }));
    }

    public static async Task<object> Create(Ctx ctx, CostCentreInput input)
    {
        ctx.Require(Permission.Post);
        var code = NormalizeCode(input.Code);
        var name = (input.Name ?? "").Trim();
        if (name.Length is 0 or > 100) throw AppError.Invalid("Naam van de kostenplaats is verplicht (max. 100 tekens).");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            Guid id;
            try
            {
                id = await c.QuerySingleAsync<Guid>("insert into cost_centre (workspace_id, code, name) values (@ws,@code,@name) returning id",
                    new { ws = ctx.WorkspaceId, code, name }, tx);
            }
            catch (PostgresException e) when (e.SqlState == "23505") { throw AppError.Conflict("COST_CENTRE_EXISTS", $"Kostenplaats {code} bestaat al."); }
            await ctx.Audit(c, tx, "cost_centre.created", "cost_centre", id, new { code, name });
            return (object)new { id, code, name, is_active = true, is_default = false };
        });
    }

    public static async Task<object> Update(Ctx ctx, Guid id, CostCentrePatch input)
    {
        ctx.Require(Permission.Post);
        var name = input.Name?.Trim();
        if (name is { Length: 0 or > 100 }) throw AppError.Invalid("Naam van de kostenplaats is verplicht (max. 100 tekens).");
        if (input.MakeDefault == true && input.IsActive == false) throw AppError.Invalid("Een inactieve kostenplaats kan geen standaard zijn.");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var cur = await c.QuerySingleOrDefaultAsync("select code, name, is_active from cost_centre where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
                ?? throw AppError.NotFound("Kostenplaats niet gevonden");
            if (input.MakeDefault == true)
            {
                if (!(bool)cur.is_active && input.IsActive != true) throw AppError.Invalid("Een inactieve kostenplaats kan geen standaard zijn.");
                await c.ExecuteAsync("update workspace set default_cost_centre_id=@id where id=@ws", new { ws = ctx.WorkspaceId, id }, tx);
            }
            if (input.IsActive == false && await c.ExecuteScalarAsync<bool>("select exists(select 1 from workspace where id=@ws and default_cost_centre_id=@id)", new { ws = ctx.WorkspaceId, id }, tx))
                throw AppError.Conflict("COST_CENTRE_DEFAULT", "De standaard-kostenplaats kan niet worden uitgezet. Kies eerst een andere standaard.");
            await c.ExecuteAsync("update cost_centre set name=coalesce(@name, name), is_active=coalesce(@active, is_active) where workspace_id=@ws and id=@id",
                new { ws = ctx.WorkspaceId, id, name, active = input.IsActive }, tx);
            await ctx.Audit(c, tx, "cost_centre.updated", "cost_centre", id, new { code = (string)cur.code, name, isActive = input.IsActive, makeDefault = input.MakeDefault });
            return (object)new { id };
        });
    }

    /// <summary>Resolve a code chosen on a new document line: null/empty means "use the default"; the kostenplaats must be active.</summary>
    public static async Task<Guid?> ResolveForNewLine(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var norm = NormalizeCode(code);
        var row = await c.QuerySingleOrDefaultAsync("select id, is_active from cost_centre where workspace_id=@ws and code=@norm", new { ws, norm }, tx)
            ?? throw AppError.Invalid($"Onbekende kostenplaats: {norm}");
        if (!(bool)row.is_active) throw AppError.Invalid($"Kostenplaats {norm} is niet actief.");
        return (Guid)row.id;
    }

    public static async Task<Guid> Default(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws) =>
        await c.QuerySingleOrDefaultAsync<Guid?>("select default_cost_centre_id from workspace where id=@ws", new { ws }, tx)
        ?? throw AppError.Conflict("NO_DEFAULT_COST_CENTRE", "Er is geen standaard-kostenplaats ingesteld.");
}
