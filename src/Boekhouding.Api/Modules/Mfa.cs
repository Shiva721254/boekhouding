using System.Security.Cryptography;
using System.Text;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record MfaCodeInput(string? Code);
public sealed record MfaVerifyInput(string? ChallengeToken, string? Code, string? RecoveryCode);
public sealed record MfaDisableInput(string? Password, string? Code, string? RecoveryCode);

/// <summary>
/// Two-step login per user (mandatory when Auth:MfaRequired is on, decision D-SEC-1): setup (secret shown once), enable with a first code (gives 10 recovery codes),
/// login challenge (5 minutes, 5 attempts), and disable with password plus code.
/// </summary>
public static class Mfa
{
    public const string Issuer = "Boekhouding";
    public const int MaxAttempts = 5, RecoveryCodes = 10;
    static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(5);

    static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static string Token() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string NormalizeRecovery(string? s) => new string((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    static string NewRecoveryCode()
    {
        const string chars = "abcdefghjkmnpqrstuvwxyz23456789"; // no 0/o/1/l/i: easy to read and type
        var c = new char[10];
        for (var i = 0; i < c.Length; i++) c[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        return $"{new string(c, 0, 5)}-{new string(c, 5, 5)}";
    }

    public static async Task<bool> IsEnabled(NpgsqlConnection c, Guid userId) =>
        await c.ExecuteScalarAsync<bool>("select exists(select 1 from user_mfa where user_id=@userId and enabled_at is not null)", new { userId });

    public static async Task<object> Status(Db db, Guid userId, bool required)
    {
        await using var c = await db.OpenAsync();
        var left = await c.QuerySingleAsync<int>("select count(*)::int from mfa_recovery_code where user_id=@userId and used_at is null", new { userId });
        return new { enabled = await IsEnabled(c, userId), recoveryCodesLeft = left, required };
    }

    public static async Task<object> Setup(Db db, IDataProtector protector, Guid userId, string email)
    {
        await using var c = await db.OpenAsync();
        if (await IsEnabled(c, userId)) throw AppError.Conflict("MFA_ALREADY_ENABLED", "Inloggen in twee stappen staat al aan.");
        var secret = Totp.NewSecret();
        await c.ExecuteAsync(
            """
            insert into user_mfa (user_id, secret_protected) values (@userId, @p)
            on conflict (user_id) do update set secret_protected=excluded.secret_protected, last_step=0, created_at=now()
            """, new { userId, p = protector.Protect(Convert.ToBase64String(secret)) });
        var key = Totp.Base32(secret);
        return new { secret = string.Join(' ', key.Chunk(4).Select(ch => new string(ch))), otpauthUri = Totp.Uri(Issuer, email, secret) };
    }

    static byte[] Secret(IDataProtector protector, string stored) => Convert.FromBase64String(protector.Unprotect(stored));

    public static async Task<object> Enable(Db db, IDataProtector protector, Guid userId, string? code)
    {
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var m = await c.QuerySingleOrDefaultAsync("select secret_protected, enabled_at, last_step from user_mfa where user_id=@userId for update", new { userId }, tx)
            ?? throw AppError.Conflict("MFA_NOT_SET_UP", "Start eerst het instellen.");
        if (m.enabled_at is not null) throw AppError.Conflict("MFA_ALREADY_ENABLED", "Inloggen in twee stappen staat al aan.");
        var step = Totp.Verify(Secret(protector, (string)m.secret_protected), code, DateTimeOffset.UtcNow, (long)m.last_step)
            ?? throw new AppError(422, "INVALID_MFA_CODE", "De code klopt niet. Controleer de tijd op je telefoon en probeer de nieuwste code.");
        await c.ExecuteAsync("update user_mfa set enabled_at=now(), last_step=@step where user_id=@userId", new { userId, step }, tx);
        var codes = await NewRecoveryCodes(c, tx, userId);
        await tx.CommitAsync();
        return new { enabled = true, recoveryCodes = codes };
    }

    static async Task<List<string>> NewRecoveryCodes(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId)
    {
        await c.ExecuteAsync("delete from mfa_recovery_code where user_id=@userId", new { userId }, tx);
        var codes = Enumerable.Range(0, RecoveryCodes).Select(_ => NewRecoveryCode()).ToList();
        foreach (var rc in codes)
            await c.ExecuteAsync("insert into mfa_recovery_code (user_id, code_hash) values (@userId, @h)", new { userId, h = Sha(NormalizeRecovery(rc)) }, tx);
        return codes;
    }

    /// <summary>Checks a TOTP code (marking its step used) or a recovery code (marking it used). Returns false if neither is valid.</summary>
    static async Task<bool> CheckSecondFactor(NpgsqlConnection c, NpgsqlTransaction tx, IDataProtector protector, Guid userId, string? code, string? recoveryCode)
    {
        var m = await c.QuerySingleAsync("select secret_protected, last_step from user_mfa where user_id=@userId for update", new { userId }, tx);
        if (!string.IsNullOrWhiteSpace(recoveryCode))
            return await c.ExecuteAsync("update mfa_recovery_code set used_at=now() where user_id=@userId and code_hash=@h and used_at is null",
                new { userId, h = Sha(NormalizeRecovery(recoveryCode)) }, tx) == 1;
        var step = Totp.Verify(Secret(protector, (string)m.secret_protected), code, DateTimeOffset.UtcNow, (long)m.last_step);
        if (step is null) return false;
        await c.ExecuteAsync("update user_mfa set last_step=@step where user_id=@userId", new { userId, step }, tx);
        return true;
    }

    /// <summary>Called after a correct password when MFA is on: a challenge token instead of a session.</summary>
    public static async Task<string> NewChallenge(NpgsqlConnection c, Guid userId)
    {
        var token = Token();
        await c.ExecuteAsync("delete from mfa_challenge where user_id=@userId or expires_at < now()", new { userId });
        await c.ExecuteAsync("insert into mfa_challenge (token_hash, user_id, expires_at) values (@h, @userId, @exp)",
            new { h = Sha(token), userId, exp = DateTime.UtcNow.Add(ChallengeTtl) });
        return token;
    }

    /// <summary>Second login step. On success the caller creates the session for the returned user.</summary>
    public static async Task<Guid> VerifyChallenge(Db db, IDataProtector protector, MfaVerifyInput input, string? ip, ThrottleOptions limits)
    {
        await using var c = await db.OpenAsync();
        var ipKey = LoginThrottle.Ip(ip);
        await LoginThrottle.EnsureAllowed(c, ipKey);
        var owner = await c.QuerySingleOrDefaultAsync<Guid?>("select user_id from mfa_challenge where token_hash=@h", new { h = Sha(input.ChallengeToken ?? "") });
        // New challenges give 5 fresh attempts each, so wrong codes are also limited per user across challenges.
        if (owner is Guid o) await LoginThrottle.EnsureAllowed(c, LoginThrottle.MfaUser(o));
        await using var tx = await c.BeginTransactionAsync();
        var ch = await c.QuerySingleOrDefaultAsync("select user_id, attempts from mfa_challenge where token_hash=@h and expires_at > now() for update",
            new { h = Sha(input.ChallengeToken ?? "") }, tx)
            ?? throw new AppError(401, "MFA_CHALLENGE_EXPIRED", "De inlogpoging is verlopen. Log opnieuw in met je wachtwoord.");
        Guid userId = ch.user_id;
        if (await CheckSecondFactor(c, tx, protector, userId, input.Code, input.RecoveryCode))
        {
            await c.ExecuteAsync("delete from mfa_challenge where user_id=@userId", new { userId }, tx);
            await tx.CommitAsync();
            return userId;
        }
        await LoginThrottle.RecordFailure(c, limits, LoginThrottle.MfaUser(userId), limits.MfaFailureLimit);
        await LoginThrottle.RecordFailure(c, limits, ipKey, limits.IpFailureLimit);
        var attempts = (int)ch.attempts + 1;
        if (attempts >= MaxAttempts)
        {
            await c.ExecuteAsync("delete from mfa_challenge where user_id=@userId", new { userId }, tx);
            await tx.CommitAsync();
            throw new AppError(429, "TOO_MANY_ATTEMPTS", "Te veel onjuiste codes. Log opnieuw in met je wachtwoord.");
        }
        await c.ExecuteAsync("update mfa_challenge set attempts=@attempts where token_hash=@h", new { attempts, h = Sha(input.ChallengeToken!) }, tx);
        await tx.CommitAsync();
        throw new AppError(401, "INVALID_MFA_CODE", $"De code klopt niet. Je hebt nog {MaxAttempts - attempts} poging(en).", new { attemptsLeft = MaxAttempts - attempts });
    }

    public static async Task<object> Disable(Db db, IDataProtector protector, Guid userId, MfaDisableInput input, bool required, ThrottleOptions limits)
    {
        await using var c = await db.OpenAsync();
        // Wrong passwords and codes count towards the same per-user limit as the login code step, so a stolen session
        // cannot be used to guess the password or the code here. Failures are recorded outside the transaction.
        var key = LoginThrottle.MfaUser(userId);
        await LoginThrottle.EnsureAllowed(c, key);
        var hash = await c.QuerySingleAsync<string>("select password_hash from app_user where id=@userId", new { userId });
        if (!Identity.VerifyPassword(input.Password ?? "", hash))
        {
            await LoginThrottle.RecordFailure(c, limits, key, limits.MfaFailureLimit);
            throw new AppError(422, "INVALID_PASSWORD", "Het wachtwoord klopt niet.");
        }
        await using var tx = await c.BeginTransactionAsync();
        if (!await IsEnabledTx(c, tx, userId)) throw AppError.Conflict("MFA_NOT_ENABLED", "Inloggen in twee stappen staat niet aan.");
        if (!await CheckSecondFactor(c, tx, protector, userId, input.Code, input.RecoveryCode))
        {
            await tx.RollbackAsync();
            await LoginThrottle.RecordFailure(c, limits, key, limits.MfaFailureLimit);
            throw new AppError(422, "INVALID_MFA_CODE", "De code of herstelcode klopt niet.");
        }
        await c.ExecuteAsync("delete from mfa_recovery_code where user_id=@userId; delete from mfa_challenge where user_id=@userId; delete from user_mfa where user_id=@userId", new { userId }, tx);
        await tx.CommitAsync();
        // When required this is a reset (new phone): the session is limited again until a new authenticator is set up.
        return new { enabled = false, mfaSetupRequired = required };
    }

    static async Task<bool> IsEnabledTx(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId) =>
        await c.ExecuteScalarAsync<bool>("select exists(select 1 from user_mfa where user_id=@userId and enabled_at is not null)", new { userId }, tx);
}
