using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

public sealed record BusinessInput(string? Name, string? LegalName, string? AddressLine, string? PostalCode, string? City, string? KvkNumber, string? VatNumber,
    string? Iban, int FiscalYear, string? VatRounding);
public sealed record SignupInput(string? Email, string? Password, string? DisplayName, BusinessInput? Business);
public sealed record SessionInfo(Guid UserId, string CsrfToken, string Email, string DisplayName, bool MfaEnabled);

/// <summary>
/// Sessions are server-side: the cookie holds a random token; the database holds only its SHA-256 hash.
/// Passwords use PBKDF2-SHA256. Replacing this with ASP.NET Core Identity + MFA is planned for milestone F.
/// </summary>
public static partial class Identity
{
    public static readonly TimeSpan SessionTtl = TimeSpan.FromHours(12);
    const int Iterations = 210_000;

    public static string HashPassword(string pw)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(pw, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool VerifyPassword(string pw, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256") return false;
        var key = Rfc2898DeriveBytes.Pbkdf2(pw, Convert.FromBase64String(parts[2]), int.Parse(parts[1]), HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(key, Convert.FromBase64String(parts[3]));
    }

    internal static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")] private static partial Regex EmailRe();
    public static bool IsEmail(string email) => EmailRe().IsMatch(email);
    [GeneratedRegex(@"^(\d{8})?$")] private static partial Regex KvkRe();
    [GeneratedRegex(@"^(NL\d{9}B\d{2})?$")] private static partial Regex VatRe();

    /// <summary>Onboarding: user, workspace, owner membership, chart, fiscal year, number series and bank account.</summary>
    /// <param name="inTx">Runs inside the same transaction right after the user row exists (used to mark an invitation accepted).</param>
    public static async Task<object> Signup(Db db, SignupInput input, string correlationId, Func<NpgsqlConnection, NpgsqlTransaction, Guid, Task>? inTx = null)
    {
        var email = (input.Email ?? "").Trim().ToLowerInvariant();
        var errors = new List<object>();
        if (!EmailRe().IsMatch(email)) errors.Add(new { path = "email", message = "Ongeldig e-mailadres" });
        if ((input.Password ?? "").Length is < 10 or > 200) errors.Add(new { path = "password", message = "Wachtwoord minimaal 10 tekens" });
        if (string.IsNullOrWhiteSpace(input.DisplayName)) errors.Add(new { path = "displayName", message = "Naam is verplicht" });
        var b = input.Business;
        if (b is null || string.IsNullOrWhiteSpace(b.Name)) errors.Add(new { path = "business.name", message = "Bedrijfsnaam is verplicht" });
        var kvk = (b?.KvkNumber ?? "").Trim(); var vat = (b?.VatNumber ?? "").Trim().ToUpperInvariant();
        if (!KvkRe().IsMatch(kvk)) errors.Add(new { path = "business.kvkNumber", message = "KVK-nummer heeft 8 cijfers" });
        if (!VatRe().IsMatch(vat)) errors.Add(new { path = "business.vatNumber", message = "Btw-id heeft de vorm NL123456789B01" });
        if (b is not null && b.FiscalYear is < 2000 or > 2100) errors.Add(new { path = "business.fiscalYear", message = "Ongeldig boekjaar" });
        if (errors.Count > 0) throw AppError.Invalid("Controleer de invoer.", errors);
        var pwHash = HashPassword(input.Password!);
        return await db.Tx(async (c, tx) =>
        {
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from app_user where email=@email)", new { email }, tx))
                throw AppError.Conflict("EMAIL_TAKEN", "Er bestaat al een account met dit e-mailadres.");
            var userId = await c.QuerySingleAsync<Guid>("insert into app_user (email, display_name, password_hash) values (@email,@dn,@pw) returning id",
                new { email, dn = input.DisplayName!.Trim(), pw = pwHash }, tx);
            if (inTx is not null) await inTx(c, tx, userId);
            var ws = await c.QuerySingleAsync<Guid>(
                """
                insert into workspace (name, legal_name, address_line, postal_code, city, kvk_number, vat_number, iban, vat_rounding)
                values (@name,@legal,@addr,@pc,@city,@kvk,@vat,@iban,@rounding) returning id
                """,
                new { name = b!.Name!.Trim(), legal = (b.LegalName ?? b.Name).Trim(), addr = (b.AddressLine ?? "").Trim(), pc = (b.PostalCode ?? "").Trim(), city = (b.City ?? "").Trim(),
                    kvk, vat, iban = (b.Iban ?? "").Replace(" ", "").ToUpperInvariant(), rounding = b.VatRounding == "per_line" ? "per_line" : "per_invoice" }, tx);
            await c.ExecuteAsync("insert into membership (workspace_id, user_id, role) values (@ws,@userId,'owner')", new { ws, userId }, tx);
            await Db.ScopeAsync(c, tx, ws); // the rows below belong to the new workspace (row-level security)
            await Ledger.SeedChart(c, tx, ws);
            await Ledger.CreateFiscalYear(c, tx, ws, b.FiscalYear);
            await c.ExecuteAsync("insert into number_series (workspace_id, kind, prefix) values (@ws,'sales',@prefix)", new { ws, prefix = $"{b.FiscalYear}-" }, tx);
            var bank = await Ledger.AccountByRole(c, tx, ws, "bank");
            var iban = (b.Iban ?? "").Replace(" ", "").ToUpperInvariant();
            await c.ExecuteAsync("insert into bank_account (workspace_id, name, iban, ledger_account_id) values (@ws,'Zakelijke rekening',@iban,@bank)",
                new { ws, iban = iban.Length > 0 ? iban : "ONBEKEND", bank }, tx);
            var ctx = new Ctx(db, userId, ws, "owner", correlationId);
            await ctx.Audit(c, tx, "workspace.created", "workspace", ws, new { name = b.Name });
            return (object)new { userId, workspaceId = ws };
        });
    }

    static readonly string DummyHash = HashPassword("dummy-password-for-timing");

    /// <summary>Password step. With MFA on, returns a challenge token and no session (Token is null).</summary>
    public static async Task<(string? Token, string? Csrf, Guid UserId, string? MfaChallenge)> Login(Db db, string? email, string? password, string? ip, ThrottleOptions limits)
    {
        await using var c = await db.OpenAsync();
        var (acct, ipKey) = (LoginThrottle.Account(email), LoginThrottle.Ip(ip));
        await LoginThrottle.EnsureAllowed(c, acct, ipKey);
        var u = await c.QuerySingleOrDefaultAsync("select id, password_hash from app_user where email=@e", new { e = (email ?? "").Trim().ToLowerInvariant() });
        // Verify against a dummy hash for unknown users to keep timing similar.
        var ok = VerifyPassword(password ?? "", u is null ? DummyHash : (string)u.password_hash);
        if (u is null || !ok)
        {
            await LoginThrottle.RecordFailure(c, limits, acct, limits.AccountFailureLimit);
            await LoginThrottle.RecordFailure(c, limits, ipKey, limits.IpFailureLimit);
            throw new AppError(401, "INVALID_LOGIN", "E-mailadres of wachtwoord is onjuist.");
        }
        await LoginThrottle.Reset(c, acct);
        Guid userId = u.id;
        if (await Mfa.IsEnabled(c, userId)) return (null, null, userId, await Mfa.NewChallenge(c, userId));
        var (token, csrf) = await NewSession(c, userId);
        return (token, csrf, userId, null);
    }

    public static async Task<(string Token, string Csrf)> NewSession(Db db, Guid userId)
    {
        await using var c = await db.OpenAsync();
        return await NewSession(c, userId);
    }

    static async Task<(string Token, string Csrf)> NewSession(NpgsqlConnection c, Guid userId)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var csrf = Base64Url(RandomNumberGenerator.GetBytes(24));
        await c.ExecuteAsync("insert into user_session (token_hash, user_id, csrf_token, expires_at) values (@h,@u,@csrf,@exp)",
            new { h = Sha(token), u = userId, csrf, exp = DateTime.UtcNow.Add(SessionTtl) });
        return (token, csrf);
    }

    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static async Task<SessionInfo?> SessionFor(Db db, string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        await using var c = await db.OpenAsync();
        var s = await c.QuerySingleOrDefaultAsync(
            """
            select s.user_id, s.csrf_token, u.email, u.display_name,
                   exists (select 1 from user_mfa m where m.user_id = u.id and m.enabled_at is not null) as mfa_enabled
              from user_session s join app_user u on u.id=s.user_id where s.token_hash=@h and s.expires_at > now()
            """,
            new { h = Sha(token) });
        return s is null ? null : new SessionInfo((Guid)s.user_id, (string)s.csrf_token, (string)s.email, (string)s.display_name, (bool)s.mfa_enabled);
    }

    /// <summary>Deletes every session of the user except the one with keepToken. Returns how many were ended.</summary>
    public static async Task<int> EndOtherSessions(Db db, Guid userId, string? keepToken)
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteAsync("delete from user_session where user_id=@userId and token_hash <> @keep", new { userId, keep = Sha(keepToken ?? "") });
    }

    public static async Task Logout(Db db, string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("delete from user_session where token_hash=@h", new { h = Sha(token) });
    }

    public static async Task<object> MyWorkspaces(Db db, Guid userId)
    {
        await using var c = await db.OpenAsync();
        return Rows.Many(await c.QueryAsync("select w.id, w.name, w.legal_name, m.role from membership m join workspace w on w.id=m.workspace_id where m.user_id=@userId order by w.name", new { userId }));
    }

    public static async Task<string?> MembershipRole(Db db, Guid workspaceId, Guid userId)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<string>("select role from membership where workspace_id=@workspaceId and user_id=@userId", new { workspaceId, userId });
    }

    public static async Task<object> GetWorkspace(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        var d = Rows.One(await c.QuerySingleAsync(
            "select id, name, legal_name, address_line, postal_code, city, kvk_number, vat_number, iban, vat_rounding, vat_basis, timezone, logo_document_id is not null as has_logo, invoice_reply_to from workspace where id=@ws", new { ws = ctx.WorkspaceId }));
        d["role"] = ctx.Role;
        return d;
    }

    public static async Task<object> ListMembers(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync(
            """
            select u.id, u.email, u.display_name, m.role,
                   exists(select 1 from user_mfa f where f.user_id=u.id and f.enabled_at is not null) as mfa_enabled
              from membership m join app_user u on u.id=m.user_id where m.workspace_id=@ws order by u.display_name
            """, new { ws = ctx.WorkspaceId }));
    }

    /// <summary>
    /// The owner resets the two-step login of a member who lost both phone and recovery codes. The member keeps the
    /// password and must set up a new authenticator at the next login (when MFA is required) or may turn it on again.
    /// Only for a member of this workspace alone: someone who also works in another workspace could otherwise lose the
    /// protection there through an owner who does not control that workspace. Every session of the member ends.
    /// </summary>
    public static async Task<object> ResetMemberMfa(Ctx ctx, Guid userId, string? reason)
    {
        ctx.Require(Permission.ManageMembers);
        var why = (reason ?? "").Trim();
        if (why.Length is < 5 or > 500) throw AppError.Invalid("Geef een reden (minimaal 5 tekens).", new[] { new { path = "reason", message = "Reden is verplicht" } });
        if (userId == ctx.UserId) throw AppError.Conflict("MFA_RESET_SELF", "Je eigen inloggen in twee stappen stel je opnieuw in via Beveiliging.");
        return await ctx.Db.Tx(async (c, tx) =>
        {
            // Lock the membership rows of this user: a membership added at the same moment waits for us.
            var roles = (await c.QueryAsync<(Guid Ws, string Role)>(
                "select workspace_id, role from membership where user_id=@userId for update", new { userId }, tx)).ToList();
            var here = roles.Where(r => r.Ws == ctx.WorkspaceId).Select(r => r.Role).FirstOrDefault()
                ?? throw AppError.NotFound("Lid niet gevonden.");
            if (here == "owner") throw AppError.Conflict("MFA_RESET_OWNER", "Inloggen in twee stappen van een eigenaar kan hier niet worden gereset.");
            if (roles.Count > 1)
                throw AppError.Conflict("MFA_RESET_OTHER_WORKSPACES", "Dit lid heeft ook toegang tot een andere administratie. Vraag de beheerder van de app om de reset.");
            var hadMfa = await c.ExecuteScalarAsync<bool>("select exists(select 1 from user_mfa where user_id=@userId and enabled_at is not null)", new { userId }, tx);
            await c.ExecuteAsync(
                """
                delete from mfa_recovery_code where user_id=@userId; delete from mfa_challenge where user_id=@userId;
                delete from user_mfa where user_id=@userId; delete from user_session where user_id=@userId;
                """, new { userId }, tx);
            await ctx.Audit(c, tx, "member.mfa_reset", "app_user", userId, new { reason = why, hadMfa });
            return (object)new { userId, mfaEnabled = false, hadMfa };
        });
    }

    /// <summary>Owner grants a role to an existing user. E-mail invitations are a later milestone.</summary>
    public static async Task<object> Grant(Ctx ctx, string? email, string? role)
    {
        ctx.Require(Permission.ManageMembers);
        if (role is not ("bookkeeper" or "viewer")) throw AppError.Invalid("Rol moet bookkeeper of viewer zijn.");
        return await ctx.Db.Tx(async (c, tx) =>
        {
            var uid = await c.QuerySingleOrDefaultAsync<Guid?>("select id from app_user where email=@e", new { e = (email ?? "").Trim().ToLowerInvariant() }, tx)
                ?? throw AppError.NotFound("Deze gebruiker heeft nog geen account.");
            await c.ExecuteAsync(
                """
                insert into membership (workspace_id, user_id, role) values (@ws,@uid,@role)
                on conflict (workspace_id, user_id) do update set role=excluded.role where membership.role <> 'owner'
                """, new { ws = ctx.WorkspaceId, uid, role }, tx);
            await ctx.Audit(c, tx, "membership.granted", "app_user", uid, new { role });
            return (object)new { userId = uid, role };
        });
    }

    public static async Task<object> Revoke(Ctx ctx, Guid userId)
    {
        ctx.Require(Permission.ManageMembers);
        return await ctx.Db.Tx(async (c, tx) =>
        {
            var role = await c.QuerySingleOrDefaultAsync<string>("delete from membership where workspace_id=@ws and user_id=@userId and role <> 'owner' returning role", new { ws = ctx.WorkspaceId, userId }, tx)
                ?? throw AppError.NotFound("Lid niet gevonden (de eigenaar kan niet worden verwijderd).");
            await ctx.Audit(c, tx, "membership.revoked", "app_user", userId, new { role });
            return (object)new { userId };
        });
    }
}
