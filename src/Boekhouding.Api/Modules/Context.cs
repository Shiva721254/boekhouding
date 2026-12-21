using System.Text.Json;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public enum Permission { Read, Post, ManagePeriods, ReopenPeriod, ManageMembers, Export, ManageRetention, ManageSettings }

/// <summary>Who acts, in which workspace, with which role. Every module call takes a Ctx.</summary>
public sealed record Ctx(Db Db, Guid UserId, Guid WorkspaceId, string Role, string CorrelationId)
{
    static readonly Dictionary<string, Permission[]> Matrix = new()
    {
        ["owner"] = [Permission.Read, Permission.Post, Permission.ManagePeriods, Permission.ReopenPeriod, Permission.ManageMembers, Permission.Export, Permission.ManageRetention, Permission.ManageSettings],
        ["bookkeeper"] = [Permission.Read, Permission.Post, Permission.ManagePeriods, Permission.Export],
        ["viewer"] = [Permission.Read],
    };

    public bool Can(Permission p) => Matrix.TryGetValue(Role, out var ps) && ps.Contains(p);

    public void Require(Permission p)
    {
        if (!Can(p)) throw AppError.Forbidden();
    }

    public async Task Audit(NpgsqlConnection c, NpgsqlTransaction tx, string action, string targetType, Guid? targetId, object? data = null) =>
        await c.ExecuteAsync(
            """
            insert into audit_event (workspace_id, actor_id, action, target_type, target_id, data, correlation_id)
            values (@ws, @actor, @action, @targetType, @targetId, @data::jsonb, @corr)
            """,
            new { ws = WorkspaceId, actor = UserId, action, targetType, targetId, data = JsonSerializer.Serialize(data ?? new { }, Api.JsonOptions), corr = CorrelationId }, tx);
}
