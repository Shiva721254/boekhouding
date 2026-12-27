using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Boekhouding.Tests;

/// <summary>Findings of the security review (docs/SECURITY-REVIEW.md), checked against tests/fixtures/security.expected.json.</summary>
public class SecurityHardeningTests : IAsyncLifetime
{
    static readonly JsonNode X = Fixture.Security;
    public async Task InitializeAsync() => await TestDb.ResetSchema();
    public Task DisposeAsync() => Task.CompletedTask;

    static string Code(byte[] secret, int offset) => Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + offset);
    static (int, string?) SC(Res r) => (r.Code, r.Body?["code"]?.GetValue<string>());
    static (int, string?) Expect(JsonNode n) => (n["status"]!.GetValue<int>(), n["code"]?.GetValue<string>());

    static async Task<byte[]> Enable(Client c, int offset)
    {
        var setup = await c.Post("/api/v1/auth/mfa/setup", null, false);
        var secret = Totp.FromBase32(setup.S("secret"));
        var on = await c.Post("/api/v1/auth/mfa/enable", new { code = Code(secret, offset) }, false);
        Assert.Equal(200, on.Code);
        return secret;
    }

    [Fact]
    public async Task Security_headers_are_sent_and_hsts_only_over_https()
    {
        await using (var f = new AppFactory())
        {
            var r = await new Client(f.CreateClient()).Get("/api/v1/health");
            foreach (var (name, value) in X["headers"]!.AsObject())
                Assert.True(value!.GetValue<string>() == r.Header(name), $"{name}: {r.Header(name)}");
            Assert.Null(r.Header("Strict-Transport-Security"));
        }
        await using (var f = new AppFactory(settings: new() { ["Session:SecureCookie"] = "true" }))
        {
            var r = await new Client(f.CreateClient()).Get("/api/v1/health");
            Assert.Equal(X["hsts"]!["whenSecureCookies"]!.GetValue<string>(), r.Header("Strict-Transport-Security"));
        }
    }

    /// <summary>After an update the browser must not keep showing the previous version: it asks the server each time (304 when unchanged).</summary>
    [Fact]
    public async Task The_page_is_checked_for_a_new_version_on_every_visit()
    {
        var dist = Directory.CreateTempSubdirectory("webdist").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dist, "index.html"), "<p>old</p>");
            await using var f = new AppFactory(settings: new() { ["WebDist"] = dist });
            var http = f.CreateClient();
            foreach (var path in new[] { "/", "/index.html", "/some/page" })
            {
                using var first = await http.GetAsync(path);
                Assert.Equal(200, (int)first.StatusCode);
                Assert.Equal("no-cache", first.Headers.CacheControl?.ToString());
                using var again = new HttpRequestMessage(HttpMethod.Get, path);
                again.Headers.IfNoneMatch.Add(first.Headers.ETag!);
                using var second = await http.SendAsync(again);
                Assert.Equal(304, (int)second.StatusCode);
            }
        }
        finally { Directory.Delete(dist, true); }
    }

    [Fact]
    public async Task A_password_only_session_does_not_become_a_full_session_when_mfa_is_enabled_elsewhere()
    {
        await using var f = new AppFactory(settings: new() { ["Auth:MfaRequired"] = "true" });
        var victim = await Client.NewOwner(f, "sh1");
        // Someone else logs in with the password alone while two-step login is not set up yet: a limited session.
        var other = await Client.Login(f, "eigenaar-sh1@voorbeeld.test", victim.WorkspaceId);
        Assert.Equal((403, "MFA_SETUP_REQUIRED"), SC(await other.Get("/periods")));

        await Enable(victim, 0);
        // Before the fix, the other session now had full access. It is ended instead; the session that enabled MFA stays.
        Assert.Equal(Expect(X["sessionsAfterMfaEnable"]!["otherSession"]!), SC(await other.Get("/periods")));
        Assert.Equal(Expect(X["sessionsAfterMfaEnable"]!["currentSession"]!).Item1, (await victim.Get("/periods")).Code);
    }

    [Fact]
    public async Task Resetting_mfa_ends_the_other_sessions()
    {
        await using var f = new AppFactory();
        var a = await Client.NewOwner(f, "sh2");
        var secret = await Enable(a, -1);
        // A second device logs in with password and code.
        var http = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var b = new Client(http, a.WorkspaceId);
        var pw = await b.Send(HttpMethod.Post, "/api/v1/auth/login", new { email = "eigenaar-sh2@voorbeeld.test", password = Client.Password });
        var ok = await b.Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = pw.S("challengeToken"), code = Code(secret, 0) });
        Assert.Equal(200, ok.Code);
        Assert.Equal(200, (await b.Get("/periods")).Code);

        Assert.Equal(200, (await a.Post("/api/v1/auth/mfa/disable", new { password = Client.Password, code = Code(secret, 1) }, false)).Code);
        Assert.Equal(Expect(X["sessionsAfterMfaReset"]!["otherSession"]!), SC(await b.Get("/periods")));
        Assert.Equal(Expect(X["sessionsAfterMfaReset"]!["currentSession"]!).Item1, (await a.Get("/periods")).Code);
    }

    [Fact]
    public async Task Turning_off_mfa_cannot_be_used_to_guess_the_password()
    {
        var t = X["disableThrottle"]!;
        await using var f = new AppFactory(settings: new() { ["Auth:MfaFailureLimit"] = t["mfaFailureLimit"]!.ToString() });
        var c = await Client.NewOwner(f, "sh3");
        var secret = await Enable(c, 0);
        for (var i = 0; i < t["wrongPasswords"]!.GetValue<int>(); i++)
            Assert.Equal((422, "INVALID_PASSWORD"), SC(await c.Post("/api/v1/auth/mfa/disable", new { password = "fout-wachtwoord-" + i, code = "000000" }, false)));
        var locked = await c.Post("/api/v1/auth/mfa/disable", new { password = Client.Password, code = Code(secret, 1) }, false);
        Assert.Equal(Expect(t["thenEvenCorrect"]!), SC(locked));
        Assert.True((await c.Get("/api/v1/auth/mfa")).Path("enabled")!.GetValue<bool>());
    }

    [Fact]
    public async Task Csrf_token_must_match()
    {
        await using var f = new AppFactory();
        var c = await Client.NewOwner(f, "sh4");
        var url = $"/api/v1/workspaces/{c.WorkspaceId}/customers";
        var wrong = await new Client(c.Http, c.WorkspaceId) { Csrf = c.Csrf + "x" }.Send(HttpMethod.Post, url, new { name = "Klant" });
        Assert.Equal(Expect(X["csrf"]!["wrongToken"]!), SC(wrong));
        var none = new Client(c.Http, c.WorkspaceId) { Csrf = "" };
        Assert.Equal(Expect(X["csrf"]!["missingToken"]!), SC(await none.Send(HttpMethod.Post, url, new { name = "Klant" })));
    }
}
