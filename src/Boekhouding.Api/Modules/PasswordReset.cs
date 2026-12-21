using System.Security.Cryptography;
using System.Text;
using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

public sealed record ForgotPasswordInput(string? Email);
public sealed record ResetPasswordInput(string? Token, string? Password);
public sealed record ChangePasswordInput(string? CurrentPassword, string? NewPassword);

/// <summary>
/// Forgot password (owner decision 2026-12-12). The request answers the same for every address; a known address gets a
/// one-time link (30 minutes) by e-mail. Resetting ends all sessions and does not log in, so two-step login still applies.
/// </summary>
public static class PasswordReset
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    public const string LinkPrefix = "/#wachtwoord-herstellen/";
    public const int MailsPerAddress = 3, RequestsPerIp = 20;

    static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string AddressKey(string email) => "reset:" + Sha(email);
    static string IpKey(string? ip) => "resetip:" + Sha(ip ?? "unknown");

    public static readonly object Accepted = new { message = "Als dit e-mailadres bij ons bekend is, ontvang je binnen enkele minuten een e-mail met een link. Die werkt 30 minuten." };

    public static async Task Request(Db db, MailQueue mail, ThrottleOptions limits, string? emailInput, string? ip, string baseUrl)
    {
        var email = (emailInput ?? "").Trim().ToLowerInvariant();
        if (!Identity.IsEmail(email)) return;
        await using var c = await db.OpenAsync();
        // Limits are checked silently: the answer stays the same, only the e-mail is not sent.
        try { await LoginThrottle.EnsureAllowed(c, AddressKey(email), IpKey(ip)); } catch (AppError) { return; }
        await LoginThrottle.RecordFailure(c, limits, AddressKey(email), MailsPerAddress);
        await LoginThrottle.RecordFailure(c, limits, IpKey(ip), RequestsPerIp);
        var user = await c.QuerySingleOrDefaultAsync("select id, display_name from app_user where email=@email", new { email });
        if (user is null) return;
        var token = NewToken();
        await using (var tx = await c.BeginTransactionAsync())
        {
            await c.ExecuteAsync("update password_reset set used_at=now() where user_id=@u and used_at is null", new { u = (Guid)user.id }, tx);
            await c.ExecuteAsync("insert into password_reset (user_id, token_hash, expires_at) values (@u, @h, @exp)",
                new { u = (Guid)user.id, h = Sha(token), exp = DateTime.UtcNow.Add(Ttl) }, tx);
            await tx.CommitAsync();
        }
        mail.Enqueue(new MailMessage(email, "Wachtwoord herstellen", $"""
            Hallo {user.display_name},

            Je hebt gevraagd om je wachtwoord voor Boekhouding te herstellen. Kies een nieuw wachtwoord via deze link:

            {baseUrl.TrimEnd('/')}{LinkPrefix}{token}

            De link werkt één keer en is 30 minuten geldig. Heb je dit niet zelf gevraagd? Dan kun je deze e-mail negeren;
            je wachtwoord blijft hetzelfde.
            """));
    }

    public static async Task<object> Reset(Db db, ResetPasswordInput input)
    {
        if ((input.Password ?? "").Length is < 10 or > 200)
            throw AppError.Invalid("Controleer de invoer.", new[] { new { path = "password", message = "Wachtwoord minimaal 10 tekens" } });
        var hash = Identity.HashPassword(input.Password!);
        return await db.Tx(async (c, tx) =>
        {
            var r = await c.QuerySingleOrDefaultAsync(
                "select p.id, p.user_id, u.email from password_reset p join app_user u on u.id=p.user_id where p.token_hash=@h and p.used_at is null and p.expires_at > now() for update of p",
                new { h = Sha(input.Token ?? "") }, tx)
                ?? throw new AppError(410, "RESET_LINK_INVALID", "Deze link werkt niet meer (al gebruikt, vervangen of verlopen). Vraag een nieuwe aan.");
            Guid userId = r.user_id;
            await c.ExecuteAsync("update password_reset set used_at=now() where user_id=@userId and used_at is null", new { userId }, tx);
            await c.ExecuteAsync("update app_user set password_hash=@hash where id=@userId", new { hash, userId }, tx);
            // Someone who knew the old password must not stay logged in, and the owner of the account must be able to log in now.
            await c.ExecuteAsync("delete from user_session where user_id=@userId; delete from mfa_challenge where user_id=@userId", new { userId }, tx);
            await c.ExecuteAsync("delete from auth_throttle where key=@k", new { k = LoginThrottle.Account((string)r.email) }, tx);
            return (object)new { ok = true };
        });
    }

    /// <summary>
    /// Change password while logged in. The current password is required, so a session left open on a shared computer
    /// cannot take over the account. Wrong passwords count towards the same per-user limit as the code step.
    /// Afterwards every other session ends and any open reset link stops working; this session stays.
    /// </summary>
    public static async Task<object> Change(Db db, Guid userId, string? keepSessionToken, ChangePasswordInput input, ThrottleOptions limits)
    {
        if ((input.NewPassword ?? "").Length is < 10 or > 200)
            throw AppError.Invalid("Controleer de invoer.", new[] { new { path = "newPassword", message = "Wachtwoord minimaal 10 tekens" } });
        await using var c = await db.OpenAsync();
        var key = LoginThrottle.MfaUser(userId);
        await LoginThrottle.EnsureAllowed(c, key);
        var current = await c.QuerySingleAsync<string>("select password_hash from app_user where id=@userId", new { userId });
        if (!Identity.VerifyPassword(input.CurrentPassword ?? "", current))
        {
            await LoginThrottle.RecordFailure(c, limits, key, limits.MfaFailureLimit);
            throw new AppError(422, "INVALID_PASSWORD", "Je huidige wachtwoord klopt niet.");
        }
        if (Identity.VerifyPassword(input.NewPassword!, current))
            throw AppError.Invalid("Controleer de invoer.", new[] { new { path = "newPassword", message = "Kies een ander wachtwoord dan je huidige" } });
        var hash = Identity.HashPassword(input.NewPassword!);
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("update app_user set password_hash=@hash where id=@userId", new { hash, userId }, tx);
        var ended = await c.ExecuteAsync("delete from user_session where user_id=@userId and token_hash <> @keep",
            new { userId, keep = Identity.Sha(keepSessionToken ?? "") }, tx);
        await c.ExecuteAsync("update password_reset set used_at=now() where user_id=@userId and used_at is null; delete from mfa_challenge where user_id=@userId", new { userId }, tx);
        await tx.CommitAsync();
        return new { ok = true, otherSessionsEnded = ended };
    }
}
