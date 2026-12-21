using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>Login rate limiting, checked against tests/fixtures/login-throttle.expected.json.</summary>
public class LoginThrottleTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.Throttle;
    static int Limit(string name) => X["limits"]![name]!.GetValue<int>();

    static async Task<Res> Login(AppFactory f, string email, string password) =>
        await new Client(f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true })).Send(HttpMethod.Post, "/api/v1/auth/login", new { email, password });

    static async Task Execute(string sql)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnString);
        await c.ExecuteAsync(sql);
    }

    [Fact]
    public async Task Account_lock_reset_on_success_and_unknown_addresses()
    {
        await Client.NewOwner(f, "thr");
        await Client.NewOwner(f, "thr2");
        const string email = "eigenaar-thr@voorbeeld.test";

        var expected = X["scenarios"]![0]!["statuses"]!.AsArray().Select(s => s!.GetValue<int>()).ToList();
        var actual = new List<int>();
        for (var i = 0; i < Limit("accountFailures"); i++) actual.Add((await Login(f, email, "fout-wachtwoord")).Code);
        var locked = await Login(f, email, Client.Password);
        actual.Add(locked.Code);
        Assert.Equal(expected, actual);
        Assert.Equal("TOO_MANY_ATTEMPTS", locked.S("code"));
        Assert.InRange(locked.Path("detail.retryAfterSeconds")!.GetValue<int>(), 1, Limit("windowAndLockMinutes") * 60);

        // Another account from the same client is not affected.
        Assert.Equal(X["scenarios"]![3]!["status"]!.GetValue<int>(), (await Login(f, "eigenaar-thr2@voorbeeld.test", Client.Password)).Code);

        // When the lock has passed, the right password works and resets the counter.
        await Execute("update auth_throttle set locked_until = now() - interval '1 second'");
        Assert.Equal(X["scenarios"]![4]!["status"]!.GetValue<int>(), (await Login(f, email, Client.Password)).Code);

        // 9 wrong, a success, 9 wrong: still only 401.
        for (var i = 0; i < Limit("accountFailures") - 1; i++) await Login(f, email, "fout-wachtwoord");
        Assert.Equal(200, (await Login(f, email, Client.Password)).Code);
        Res last = null!;
        for (var i = 0; i < Limit("accountFailures") - 1; i++) last = await Login(f, email, "fout-wachtwoord");
        Assert.Equal(X["scenarios"]![1]!["lastStatus"]!.GetValue<int>(), last.Code);

        // An unknown address locks the same way, so the answer does not reveal whether an account exists.
        for (var i = 0; i < Limit("accountFailures"); i++) Assert.Equal(401, (await Login(f, "bestaat-niet@voorbeeld.test", "fout-wachtwoord")).Code);
        Assert.Equal(X["scenarios"]![2]!["eleventhStatus"]!.GetValue<int>(), (await Login(f, "bestaat-niet@voorbeeld.test", "fout-wachtwoord")).Code);

        // Keys are hashed: no e-mail address in the table.
        await using var c = new NpgsqlConnection(TestDb.AdminConnString);
        Assert.DoesNotContain((await c.QueryAsync<string>("select key from auth_throttle")), k => k.Contains('@'));
    }

    [Fact]
    public async Task Ip_limit_locks_the_client()
    {
        await using var low = new AppFactory(settings: new() { ["Auth:IpFailureLimit"] = "3" });
        await Client.NewOwner(low, "thrip");
        for (var i = 0; i < 3; i++) Assert.Equal(401, (await Login(low, $"onbekend{i}@voorbeeld.test", "fout-wachtwoord")).Code);
        Assert.Equal(X["scenarios"]![5]!["status"]!.GetValue<int>(), (await Login(low, "eigenaar-thrip@voorbeeld.test", Client.Password)).Code);
    }

    [Fact]
    public async Task Mfa_codes_are_limited_across_challenges()
    {
        var c = await Client.NewOwner(f, "thrmfa");
        var secret = Totp.FromBase32((await c.Post("/api/v1/auth/mfa/setup", null, false)).S("secret"));
        Assert.Equal(200, (await c.Post("/api/v1/auth/mfa/enable", new { code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) }, false)).Code);
        const string email = "eigenaar-thrmfa@voorbeeld.test";

        var wrong = 0;
        while (wrong < Limit("mfaFailures"))
        {
            var challenge = (await Login(f, email, Client.Password)).S("challengeToken");
            for (var i = 0; i < 2 && wrong < Limit("mfaFailures"); i++, wrong++)
                Assert.Equal(401, (await new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = challenge, code = "000000" })).Code);
        }
        // A fresh challenge with the right code is now refused for this user.
        var fresh = (await Login(f, email, Client.Password)).S("challengeToken");
        var r = await new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/mfa/verify",
            new { challengeToken = fresh, code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1) });
        Assert.Equal((X["scenarios"]![6]!["status"]!.GetValue<int>(), "TOO_MANY_ATTEMPTS"), (r.Code, r.S("code")));
    }
}
