using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>RLS as a second isolation layer, checked against tests/fixtures/row-level-security.expected.json.
/// These queries leave out the workspace filter on purpose: only the database policy stands between the workspaces.</summary>
public class RowLevelSecurityTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    [Fact]
    public async Task Every_tenant_table_is_protected()
    {
        await Client.NewOwner(f, "rlsguard"); // runs the migrations
        await using var c = new NpgsqlConnection(TestDb.AdminConnString);
        var protectedTables = (await c.QueryAsync<string>(
            """
            select c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace
             where n.nspname = 'public' and c.relkind = 'r' and c.relrowsecurity and c.relforcerowsecurity
               and exists (select 1 from pg_policy p where p.polrelid = c.oid and p.polname = 'workspace_isolation') order by 1
            """)).ToList();
        var tenantTables = (await c.QueryAsync<string>(
            "select table_name from information_schema.columns where table_schema='public' and column_name='workspace_id' and table_name <> 'membership' order by 1")).ToList();
        var expected = Fixture.Rls["protectedTables"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Equal(expected, protectedTables);
        Assert.Equal(expected, tenantTables);
    }

    [Fact]
    public async Task A_workspace_connection_sees_and_writes_only_its_own_rows()
    {
        var a = await Client.NewOwner(f, "rlsa");
        var b = await Client.NewOwner(f, "rlsb");
        await a.IssuedInvoice(await a.Customer());
        await b.IssuedInvoice(await b.Customer());
        await b.IssuedInvoice(await b.Customer("Tweede Klant B.V."));
        var (wa, wb) = (Guid.Parse(a.WorkspaceId), Guid.Parse(b.WorkspaceId));

        await using var source = new NpgsqlDataSourceBuilder(TestDb.ConnString).Build();
        var root = new Db(source);
        await using (var conn = new NpgsqlConnection(TestDb.AdminConnString))
            Assert.Equal(2, await conn.ExecuteScalarAsync<int>("select count(distinct workspace_id) from sales_invoice"));
        // The app's login itself, before it chooses a workspace: in production (no BYPASSRLS) it sees no tenant rows,
        // so a code path that forgets to choose a workspace fails closed. Db.ScopeAsync chooses one.
        await using (var conn = await root.OpenAsync())
        {
            var bypass = await conn.ExecuteScalarAsync<bool>("select rolsuper or rolbypassrls from pg_roles where rolname = current_user");
            Assert.Equal(bypass ? 2 : 0, await conn.ExecuteScalarAsync<int>("select count(distinct workspace_id) from sales_invoice"));
            await using var tx = await conn.BeginTransactionAsync();
            await Db.ScopeAsync(conn, tx, wa);
            Assert.Equal(bypass ? 2 : 1, await conn.ExecuteScalarAsync<int>("select count(distinct workspace_id) from sales_invoice", transaction: tx));
            await tx.RollbackAsync();
        }

        var dbA = root.ForWorkspace(wa);
        await using (var conn = await dbA.OpenAsync())
        {
            Assert.Equal(Db.AppRole, await conn.ExecuteScalarAsync<string>("select current_user"));
            // No workspace filter in these queries: the policy does the filtering.
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("select count(*) from sales_invoice"));
            Assert.Equal(new[] { wa }, (await conn.QueryAsync<Guid>("select distinct workspace_id from journal_entry")).ToArray());
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("select count(*) from party where workspace_id = @wb", new { wb }));
            // Rows of B cannot be changed or deleted from A's connection: they are invisible, so nothing matches.
            Assert.Equal(0, await conn.ExecuteAsync("update party set name = 'gekaapt' where workspace_id = @wb", new { wb }));
            // Writing a row for B is refused.
            var e = await Assert.ThrowsAsync<PostgresException>(() =>
                conn.ExecuteAsync("insert into party (workspace_id, kind, name) values (@wb, 'customer', 'Inbreker')", new { wb }));
            Assert.Equal("42501", e.SqlState);
        }

        // The role without a workspace sees nothing.
        await using (var conn = await root.OpenAsync())
        {
            await conn.ExecuteAsync($"set role {Db.AppRole}");
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("select count(*) from journal_entry"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("select count(*) from account"));
        }

        // A pooled connection used for a workspace goes back to the unrestricted owner role.
        await using (var conn = await root.OpenAsync())
        {
            Assert.Equal(new Npgsql.NpgsqlConnectionStringBuilder(TestDb.ConnString).Username, await conn.ExecuteScalarAsync<string>("select current_user"));
            Assert.Equal("", await conn.ExecuteScalarAsync<string>("select coalesce(current_setting('app.workspace_id', true), '')"));
        }
        Assert.Equal("Klant Testbedrijf B.V.", (await b.Get("/customers")).Body!.AsArray().First()!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Api_requests_run_as_the_restricted_role()
    {
        var a = await Client.NewOwner(f, "rlsapi");
        Assert.Equal(200, (await a.Get("/customers")).Code);
        // Take one permission away from the role: if requests run as boekhouding_app, the API now fails.
        await using var c = new NpgsqlConnection(TestDb.AdminConnString);
        await c.ExecuteAsync($"revoke select on party from {Db.AppRole}");
        try { Assert.Equal(500, (await a.Get("/customers")).Code); }
        finally { await c.ExecuteAsync($"grant select on party to {Db.AppRole}"); }
        Assert.Equal(200, (await a.Get("/customers")).Code);
    }
}
