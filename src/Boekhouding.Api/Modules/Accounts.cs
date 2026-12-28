using System.Text.RegularExpressions;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record AccountInput(string? Code, string? Name, string? Type);
public sealed record AccountPatch(string? Name, bool? IsActive);
public sealed record AccountRgsInput(string? RgsCode);

/// <summary>
/// Own ledger accounts next to the default chart. Code and type are fixed after creation (migration 020); an account that
/// is no longer needed is switched off, never deleted. System accounts cannot be renamed or switched off.
/// </summary>
public static partial class Accounts
{
    [GeneratedRegex("^[0-9]{4}$")]
    private static partial Regex CodePattern();

    [GeneratedRegex("^[BW][A-Za-z0-9]{3,20}$")]
    private static partial Regex RgsPattern();

    /// <summary>
    /// The first digit has to fit the type, as in the default chart. Revenue is turnover in the 8000 series, which is only
    /// booked by an invoice so that it reaches the VAT overview, or other income without VAT (interest) in the 9000 series.
    /// </summary>
    static string? SeriesProblem(string code, string type) => type switch
    {
        "asset" or "liability" or "equity" => code[0] <= '3' ? null : "Een balansrekening heeft een nummer van 0000 tot en met 3999.",
        "expense" => code[0] is (>= '4' and <= '7') or '9' ? null : "Een kostenrekening heeft een nummer van 4000 tot en met 7999, of van 9000 tot en met 9999.",
        "revenue" => code[0] is '8' or '9' ? null : "Een omzetrekening heeft een nummer van 8000 tot en met 8999. Een rekening voor overige opbrengsten zonder btw heeft een nummer van 9000 tot en met 9999.",
        _ => "Kies een soort rekening.",
    };

    /// <summary>The turnover account chosen on an invoice or quote line, or null for the default one.</summary>
    internal static async Task<Guid?> ResolveTurnover(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        return await c.QuerySingleOrDefaultAsync<Guid?>("select id from account where workspace_id=@ws and code=@code and type='revenue' and code like '8%' and is_active", new { ws, code = code.Trim() }, tx)
            ?? throw AppError.Invalid($"{code} is geen omzetrekening die je kunt gebruiken. Kies een actieve rekening van 8000 tot en met 8999.");
    }

    static string RequireName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length is 0 or > 100) throw AppError.Invalid("Naam van de rekening is verplicht (max. 100 tekens).");
        return n;
    }

    public static async Task<object> Create(Ctx ctx, AccountInput input)
    {
        ctx.Require(Permission.Post);
        var code = (input.Code ?? "").Trim();
        var type = input.Type ?? "";
        if (!CodePattern().IsMatch(code)) throw AppError.Invalid("Het rekeningnummer bestaat uit 4 cijfers.");
        var name = RequireName(input.Name);
        if (SeriesProblem(code, type) is { } problem) throw AppError.Invalid(problem);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            Guid id;
            try
            {
                id = await c.QuerySingleAsync<Guid>("insert into account (workspace_id, code, name, type) values (@ws,@code,@name,@type) returning id",
                    new { ws = ctx.WorkspaceId, code, name, type }, tx);
            }
            catch (PostgresException e) when (e.SqlState == "23505") { throw AppError.Conflict("ACCOUNT_EXISTS", $"Rekening {code} bestaat al."); }
            await ctx.Audit(c, tx, "account.created", "account", id, new { code, name, type });
            return (object)new { id, code, name, type };
        });
    }

    /// <summary>
    /// The RGS code the bookkeeper gives an account; empty removes it. Only the format is checked: the app does not know the
    /// RGS list and proposes no code. Allowed on system accounts too, because nothing in the ledger depends on it.
    /// </summary>
    public static async Task<object> SetRgsCode(Ctx ctx, string code, AccountRgsInput input)
    {
        ctx.Require(Permission.Post);
        var rgs = string.IsNullOrWhiteSpace(input.RgsCode) ? null : input.RgsCode.Trim();
        if (rgs is not null && !RgsPattern().IsMatch(rgs)) throw AppError.Invalid("Een RGS-code begint met B (balans) of W (winst en verlies) en heeft daarna alleen letters en cijfers, bijvoorbeeld BVorDebHad.");
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var cur = await c.QuerySingleOrDefaultAsync("select id, rgs_code from account where workspace_id=@ws and code=@code for update", new { ws = ctx.WorkspaceId, code }, tx)
                ?? throw AppError.NotFound("Rekening niet gevonden");
            if ((string?)cur.rgs_code != rgs)
            {
                await c.ExecuteAsync("update account set rgs_code=@rgs where workspace_id=@ws and id=@id", new { ws = ctx.WorkspaceId, id = (Guid)cur.id, rgs }, tx);
                await ctx.Audit(c, tx, "account.rgs_changed", "account", (Guid)cur.id, new { code, from = (string?)cur.rgs_code, to = rgs });
            }
            return (object)new { code, rgsCode = rgs };
        });
    }

    public static async Task<object> Update(Ctx ctx, Guid id, AccountPatch input)
    {
        ctx.Require(Permission.Post);
        var name = input.Name is null ? null : RequireName(input.Name);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var cur = await c.QuerySingleOrDefaultAsync("select code, name, system_role from account where workspace_id=@ws and id=@id for update", new { ws = ctx.WorkspaceId, id }, tx)
                ?? throw AppError.NotFound("Rekening niet gevonden");
            if (cur.system_role is not null)
                throw AppError.Conflict("SYSTEM_ACCOUNT", $"Rekening {(string)cur.code} wordt door het systeem gebruikt en kan niet worden gewijzigd.");
            await c.ExecuteAsync("update account set name=coalesce(@name, name), is_active=coalesce(@active, is_active) where workspace_id=@ws and id=@id",
                new { ws = ctx.WorkspaceId, id, name, active = input.IsActive }, tx);
            await ctx.Audit(c, tx, "account.updated", "account", id, new { code = (string)cur.code, from = (string)cur.name, name, isActive = input.IsActive });
            return (object)new { id };
        });
    }
}
