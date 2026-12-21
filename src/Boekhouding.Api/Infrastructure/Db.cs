using System.Reflection;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Infrastructure;

/// <summary>Database access: one NpgsqlDataSource, explicit transactions, SQL-first migrations.</summary>
public sealed class Db(NpgsqlDataSource source, Guid? workspaceId = null)
{
    public NpgsqlDataSource Source { get; } = source;

    /// <summary>The workspace whose rows this Db may see (row-level security), or null for the unrestricted root.</summary>
    public Guid? WorkspaceId { get; } = workspaceId;

    public const string AppRole = "boekhouding_app";

    /// <summary>A Db whose connections run as the restricted role with app.workspace_id set: RLS hides other workspaces.</summary>
    public Db ForWorkspace(Guid workspaceId) => new(Source, workspaceId);

    /// <summary>
    /// Lets an unrestricted connection (the login role, used by sign-up, invitations, the seed and background jobs) act
    /// for one workspace. The login role has no BYPASSRLS: without this call row-level security shows it no tenant rows
    /// at all, so a path that forgets to choose a workspace fails closed instead of seeing every workspace.
    /// Inside a transaction the setting ends with it; without one it lasts until the connection returns to the pool.
    /// </summary>
    public static Task ScopeAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid workspaceId) =>
        c.ExecuteAsync("select set_config('app.workspace_id', @ws, @local)", new { ws = workspaceId.ToString(), local = tx is not null }, tx);

    /// <summary>Every workspace id, for jobs that work one workspace at a time. The workspace table has no row-level security.</summary>
    public async Task<List<Guid>> WorkspaceIdsAsync()
    {
        await using var c = await OpenAsync();
        return (await c.QueryAsync<Guid>("select id from workspace order by created_at, id")).ToList();
    }

    public async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = await Source.OpenConnectionAsync();
        if (WorkspaceId is { } ws)
        {
            // Session-level settings; Npgsql resets the session (DISCARD ALL) when the connection goes back to the pool.
            await using var cmd = new NpgsqlCommand($"set role {AppRole}; select set_config('app.workspace_id', @ws, false)", conn);
            cmd.Parameters.AddWithValue("ws", ws.ToString());
            await cmd.ExecuteNonQueryAsync();
        }
        return conn;
    }

    static readonly HashSet<string> Retryable = ["40001", "40P01"];

    /// <summary>Run work in one transaction. Serialization failures and deadlocks are retried.</summary>
    public async Task<T> Tx<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, int attempts = 3)
    {
        for (var i = 1; ; i++)
        {
            await using var conn = await OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            try
            {
                var result = await work(conn, tx);
                await tx.CommitAsync();
                return result;
            }
            catch (PostgresException e) when (i < attempts && Retryable.Contains(e.SqlState))
            {
                await tx.RollbackAsync();
            }
        }
    }

    /// <summary>Apply embedded SQL migrations in name order, each in its own transaction.</summary>
    public async Task<List<string>> MigrateAsync(string? upTo = null, Action<string>? log = null)
    {
        await using var conn = await OpenAsync();
        await conn.ExecuteAsync("create table if not exists schema_migration (name text primary key, applied_at timestamptz not null default now())");
        var done = (await conn.QueryAsync<string>("select name from schema_migration")).ToHashSet();
        var asm = Assembly.GetExecutingAssembly();
        var names = asm.GetManifestResourceNames().Where(n => n.EndsWith(".sql"))
            .Select(n => (Resource: n, File: n[(n.IndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)..]))
            .OrderBy(x => x.File, StringComparer.Ordinal).ToList();
        var applied = new List<string>();
        foreach (var (resource, file) in names)
        {
            if (upTo != null && string.CompareOrdinal(file, upTo) > 0) break;
            if (done.Contains(file)) continue;
            using var reader = new StreamReader(asm.GetManifestResourceStream(resource)!);
            var sql = await reader.ReadToEndAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await conn.ExecuteAsync(sql, transaction: tx);
            await conn.ExecuteAsync("insert into schema_migration (name) values (@file)", new { file }, tx);
            await tx.CommitAsync();
            log?.Invoke($"applied {file}");
            applied.Add(file);
        }
        await conn.ReloadTypesAsync();
        return applied;
    }
}
