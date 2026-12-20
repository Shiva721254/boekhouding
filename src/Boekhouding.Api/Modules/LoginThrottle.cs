using System.Security.Cryptography;
using System.Text;
using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record ThrottleOptions(int AccountFailureLimit = 10, int IpFailureLimit = 100, int MfaFailureLimit = 10, int LockMinutes = 15)
{
    public static ThrottleOptions From(IConfiguration c) => new(
        c.GetValue("Auth:AccountFailureLimit", 10), c.GetValue("Auth:IpFailureLimit", 100), c.GetValue("Auth:MfaFailureLimit", 10), c.GetValue("Auth:LockMinutes", 15));
}

/// <summary>
/// Counts failed logins per e-mail address, per client IP and per user (MFA codes). Reaching a limit locks that key for
/// LockMinutes; a counter that does not reach its limit within LockMinutes starts again. Stored in PostgreSQL, so it holds
/// across restarts and multiple instances.
/// </summary>
public static class LoginThrottle
{
    static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    public static string Account(string? email) => "acct:" + Hash((email ?? "").Trim().ToLowerInvariant());
    public static string Ip(string? ip) => "ip:" + Hash(ip ?? "unknown");
    public static string MfaUser(Guid userId) => "mfa:" + Hash(userId.ToString());

    /// <summary>Throws 429 if any of the keys is locked. Called before the password is checked.</summary>
    public static async Task EnsureAllowed(NpgsqlConnection c, params string[] keys)
    {
        var until = await c.QuerySingleOrDefaultAsync<DateTime?>("select max(locked_until) from auth_throttle where key = any(@keys) and locked_until > now()", new { keys });
        if (until is DateTime u)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling((DateTime.SpecifyKind(u, DateTimeKind.Utc) - DateTime.UtcNow).TotalSeconds));
            var minutes = (int)Math.Ceiling(seconds / 60.0);
            throw new AppError(429, "TOO_MANY_ATTEMPTS", $"Te veel mislukte pogingen. Probeer het over {(minutes == 1 ? "1 minuut" : $"{minutes} minuten")} opnieuw.", new { retryAfterSeconds = seconds });
        }
    }

    public static async Task RecordFailure(NpgsqlConnection c, ThrottleOptions o, string key, int limit)
    {
        await c.ExecuteAsync(
            """
            insert into auth_throttle (key, failures, window_start) values (@key, 1, now())
            on conflict (key) do update set
              failures = case when auth_throttle.window_start < now() - make_interval(mins => @m) then 1 else auth_throttle.failures + 1 end,
              window_start = case when auth_throttle.window_start < now() - make_interval(mins => @m) then now() else auth_throttle.window_start end;
            update auth_throttle set locked_until = now() + make_interval(mins => @m), failures = 0, window_start = now()
             where key = @key and failures >= @limit;
            delete from auth_throttle where coalesce(locked_until, window_start) < now() - interval '1 day';
            """, new { key, m = o.LockMinutes, limit });
    }

    public static async Task Reset(NpgsqlConnection c, string key) => await c.ExecuteAsync("delete from auth_throttle where key=@key", new { key });
}
