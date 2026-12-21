using System.Security.Cryptography;
using System.Text;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record InvitationInput(string? Email, string? Role);
public sealed record AcceptInvitationInput(string? Token, string? DisplayName, string? Password, BusinessInput? Business);

/// <summary>
/// Invitation-only accounts (owner decision 2026-12-12). A workspace owner invites a bookkeeper or viewer; an operator
/// invites a new business owner from the command line. A link works once, for 7 days, for the invited address only.
/// Only a SHA-256 hash of the token is stored; the link carries the token after '#', so it never reaches server logs.
/// </summary>
public static class Invitations
{
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(7);
    public const string LinkPrefix = "/#uitnodiging/";

    static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string Norm(string? email) => (email ?? "").Trim().ToLowerInvariant();

    /// <summary>Owner invites by e-mail. An existing user is added at once; otherwise a one-time link is returned.</summary>
    public static async Task<object> InviteMember(Ctx ctx, InvitationInput input)
    {
        ctx.Require(Permission.ManageMembers);
        var email = Norm(input.Email);
        if (!Identity.IsEmail(email)) throw AppError.Invalid("Ongeldig e-mailadres.", new[] { new { path = "email", message = "Ongeldig e-mailadres" } });
        if (input.Role is not ("bookkeeper" or "viewer")) throw AppError.Invalid("Rol moet bookkeeper of viewer zijn.");
        Guid? existing;
        await using (var u = await ctx.Db.OpenAsync())
            existing = await u.QuerySingleOrDefaultAsync<Guid?>("select id from app_user where email=@email", new { email });
        if (existing is not null)
        {
            await Identity.Grant(ctx, email, input.Role);
            return new { added = true, email, role = input.Role };
        }
        var token = NewToken();
        var expiresAt = DateTime.UtcNow.Add(Ttl);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            // A new invitation for the same address replaces an open one.
            await c.ExecuteAsync("update invitation set withdrawn_at=now() where workspace_id=@ws and email=@email and accepted_at is null and withdrawn_at is null",
                new { ws = ctx.WorkspaceId, email }, tx);
            var id = await c.QuerySingleAsync<Guid>(
                """
                insert into invitation (workspace_id, email, role, token_hash, invited_by, expires_at)
                values (@ws, @email, @role, @h, @actor, @expiresAt) returning id
                """, new { ws = ctx.WorkspaceId, email, role = input.Role, h = Sha(token), actor = ctx.UserId, expiresAt }, tx);
            await ctx.Audit(c, tx, "invitation.created", "invitation", id, new { role = input.Role });
            return (object)new { added = false, id, email, role = input.Role, expiresAt, path = LinkPrefix + token };
        });
    }

    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.ManageMembers);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select id, email, role, created_at, expires_at from invitation
             where workspace_id=@ws and accepted_at is null and withdrawn_at is null and expires_at > now() order by created_at desc
            """, new { ws = ctx.WorkspaceId }));
    }

    public static async Task<object> Withdraw(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.ManageMembers);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var n = await c.ExecuteAsync("update invitation set withdrawn_at=now() where workspace_id=@ws and id=@id and accepted_at is null and withdrawn_at is null",
                new { ws = ctx.WorkspaceId, id }, tx);
            if (n == 0) throw AppError.NotFound("Uitnodiging niet gevonden of al gebruikt.");
            await ctx.Audit(c, tx, "invitation.withdrawn", "invitation", id);
            return (object)new { id };
        });
    }

    /// <summary>Operator command (--invite-owner): a new business owner, who creates a workspace on acceptance.</summary>
    public static async Task<string> InviteOwner(Db db, string? email)
    {
        var e = Norm(email);
        if (!Identity.IsEmail(e)) throw new ArgumentException("Ongeldig e-mailadres.");
        await using var c = await db.OpenAsync();
        if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from app_user where email=@e)", new { e }))
            throw new ArgumentException("Er bestaat al een account met dit e-mailadres.");
        var token = NewToken();
        await c.ExecuteAsync("update owner_invitation set withdrawn_at=now() where email=@e and accepted_at is null and withdrawn_at is null", new { e });
        await c.ExecuteAsync("insert into owner_invitation (email, token_hash, expires_at) values (@e, @h, @exp)", new { e, h = Sha(token), exp = DateTime.UtcNow.Add(Ttl) });
        return LinkPrefix + token;
    }

    sealed record Found(string Kind, Guid Id, string Email, string? Role, Guid? WorkspaceId, string? WorkspaceName, DateTime ExpiresAt, bool Accepted, bool Withdrawn);

    static async Task<Found> Find(NpgsqlConnection c, NpgsqlTransaction? tx, string? token, bool forUpdate)
    {
        var h = Sha(token ?? "");
        var lockClause = forUpdate ? " for update of i" : "";
        // Row-level security: the token reveals its own invitation only (policy invitation_by_token, migration 017);
        // from then on the connection acts for that invitation's workspace, which also allows the lock and the updates.
        await c.ExecuteAsync("select set_config('app.invitation_token_hash', @h, @local)", new { h, local = tx is not null }, tx);
        var ws = await c.QuerySingleOrDefaultAsync<Guid?>("select workspace_id from invitation where token_hash=@h", new { h }, tx);
        if (ws is { } w) await Db.ScopeAsync(c, tx, w);
        var m = await c.QuerySingleOrDefaultAsync(
            $"""
            select i.id, i.email, i.role, i.workspace_id, w.name as workspace_name, i.expires_at, i.accepted_at is not null as accepted, i.withdrawn_at is not null as withdrawn
              from invitation i join workspace w on w.id=i.workspace_id where i.token_hash=@h{lockClause}
            """, new { h }, tx);
        if (m is not null)
            return new Found("member", m.id, m.email, m.role, m.workspace_id, m.workspace_name, DateTime.SpecifyKind(m.expires_at, DateTimeKind.Utc), m.accepted, m.withdrawn);
        var o = await c.QuerySingleOrDefaultAsync(
            $"select id, email, expires_at, accepted_at is not null as accepted, withdrawn_at is not null as withdrawn from owner_invitation i where token_hash=@h{lockClause}", new { h }, tx);
        if (o is not null)
            return new Found("owner", o.id, o.email, "owner", null, null, DateTime.SpecifyKind(o.expires_at, DateTimeKind.Utc), o.accepted, o.withdrawn);
        throw AppError.NotFound("Deze uitnodiging bestaat niet. Controleer de link.");
    }

    static void EnsureUsable(Found f)
    {
        if (f.Accepted) throw new AppError(410, "INVITATION_USED", "Deze uitnodiging is al gebruikt. Log in met je account.");
        if (f.Withdrawn) throw new AppError(410, "INVITATION_WITHDRAWN", "Deze uitnodiging is ingetrokken. Vraag een nieuwe aan.");
        if (f.ExpiresAt <= DateTime.UtcNow) throw new AppError(410, "INVITATION_EXPIRED", "Deze uitnodiging is verlopen. Vraag een nieuwe aan.");
    }

    /// <summary>What the acceptance page shows. No session needed; the token itself is the proof.</summary>
    public static async Task<object> Lookup(Db db, string? token)
    {
        await using var c = await db.OpenAsync();
        var f = await Find(c, null, token, false);
        EnsureUsable(f);
        return new { kind = f.Kind, email = f.Email, role = f.Role, workspaceName = f.WorkspaceName, expiresAt = f.ExpiresAt };
    }

    public static async Task<object> Accept(Db db, AcceptInvitationInput input, string correlationId)
    {
        Found peek;
        await using (var c = await db.OpenAsync()) { peek = await Find(c, null, input.Token, false); EnsureUsable(peek); }

        if (peek.Kind == "owner")
        {
            // The sign-up of a new business, with the invited address whatever the form sends; the invitation is marked
            // in the same transaction, so it cannot be used twice.
            return await Identity.Signup(db, new SignupInput(peek.Email, input.Password, input.DisplayName, input.Business), correlationId, async (c, tx, userId) =>
            {
                var f = await Find(c, tx, input.Token, true);
                EnsureUsable(f);
                await c.ExecuteAsync("update owner_invitation set accepted_at=now(), accepted_by=@userId where id=@id", new { id = f.Id, userId }, tx);
            });
        }

        var errors = new List<object>();
        if ((input.Password ?? "").Length is < 10 or > 200) errors.Add(new { path = "password", message = "Wachtwoord minimaal 10 tekens" });
        if (string.IsNullOrWhiteSpace(input.DisplayName)) errors.Add(new { path = "displayName", message = "Naam is verplicht" });
        if (errors.Count > 0) throw AppError.Invalid("Controleer de invoer.", errors);
        var pwHash = Identity.HashPassword(input.Password!);
        return await db.Tx(async (c, tx) =>
        {
            var f = await Find(c, tx, input.Token, true);
            EnsureUsable(f);
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from app_user where email=@e)", new { e = f.Email }, tx))
                throw AppError.Conflict("EMAIL_TAKEN", "Er bestaat al een account met dit e-mailadres. Log in; de eigenaar kan je dan direct toegang geven.");
            var userId = await c.QuerySingleAsync<Guid>("insert into app_user (email, display_name, password_hash) values (@e,@dn,@pw) returning id",
                new { e = f.Email, dn = input.DisplayName!.Trim(), pw = pwHash }, tx);
            await c.ExecuteAsync("insert into membership (workspace_id, user_id, role) values (@ws,@userId,@role)", new { ws = f.WorkspaceId, userId, role = f.Role }, tx);
            await c.ExecuteAsync("update invitation set accepted_at=now(), accepted_by=@userId where id=@id", new { id = f.Id, userId }, tx);
            await new Ctx(db, userId, f.WorkspaceId!.Value, f.Role!, correlationId).Audit(c, tx, "invitation.accepted", "invitation", f.Id, new { role = f.Role });
            return (object)new { userId, workspaceId = f.WorkspaceId };
        });
    }
}
