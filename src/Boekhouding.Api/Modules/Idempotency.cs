using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record Recorded(int Status, JsonElement Body, bool Replayed);

/// <summary>
/// Financial commands run at most once per (workspace, actor, key). The key row is written in the same
/// transaction as the business change, so a retry after a lost response returns the recorded result.
/// Requests sharing a key are serialised with a transaction-scoped advisory lock, so a concurrent retry
/// waits and replays instead of failing on a business rule. A key reused for another request is refused.
/// </summary>
public static partial class Idempotency
{
    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{8,100}$")] private static partial Regex KeyRe();

    public static async Task<Recorded> Run(Ctx ctx, string? key, string operation, object request,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<(int Status, object Body)>> work)
    {
        if (key is null || !KeyRe().IsMatch(key)) throw AppError.Invalid("Header Idempotency-Key ontbreekt of is ongeldig (8-100 tekens).");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation + "\n" + JsonSerializer.Serialize(request, Api.JsonOptions))));
        try
        {
            return await ctx.Db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended(@k, 0))", new { k = $"{ctx.WorkspaceId}:{ctx.UserId}:{key}" }, tx);
                var p = await c.QuerySingleOrDefaultAsync(
                    "select operation, request_hash, status_code, response::text as response from idempotency_key where workspace_id=@ws and actor_id=@actor and key=@key",
                    new { ws = ctx.WorkspaceId, actor = ctx.UserId, key }, tx);
                if (p is not null)
                {
                    if ((string)p.operation != operation || (string)p.request_hash != hash)
                        throw new AppError(422, "IDEMPOTENCY_MISMATCH", "Deze Idempotency-Key is al gebruikt voor een ander verzoek.");
                    return new Recorded((int)p.status_code, JsonDocument.Parse((string)p.response).RootElement.Clone(), true);
                }
                var (status, body) = await work(c, tx);
                var json = JsonSerializer.Serialize(body, Api.JsonOptions);
                await c.ExecuteAsync(
                    "insert into idempotency_key (workspace_id, actor_id, key, operation, request_hash, status_code, response) values (@ws,@actor,@key,@operation,@hash,@status,@json::json)",
                    new { ws = ctx.WorkspaceId, actor = ctx.UserId, key, operation, hash, status, json }, tx);
                return new Recorded(status, JsonDocument.Parse(json).RootElement.Clone(), false);
            });
        }
        catch (Exception e) when (AppError.FromDb(e) is { } mapped) { throw mapped; }
    }
}
