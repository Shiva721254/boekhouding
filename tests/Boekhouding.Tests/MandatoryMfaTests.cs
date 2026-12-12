using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>Mandatory two-step login (D-SEC-1), checked against tests/fixtures/mandatory-mfa.expected.json.</summary>
public class MandatoryMfaTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(settings: new() { ["Auth:MfaRequired"] = "true" }); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static readonly JsonNode X = Fixture.MandatoryMfa;
    static string Code(byte[] secret, int offset = 0) => Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + offset);
    static string U(string path, string ws) => path.StartsWith("/workspaces/") ? "/api/v1" + path.Replace("{ws}", ws) : "/api/v1" + path;

    [Fact]
    public async Task First_login_can_only_set_up_two_step_login_then_gets_full_access()
    {
        // Sign-up still works; the session from the password step is limited.
        var c = await Client.NewOwner(f, "mm");
        var me = await c.Get("/api/v1/me");
        Assert.Equal((true, false, true), (me.Path("mfaRequired")!.GetValue<bool>(), me.Path("mfaEnabled")!.GetValue<bool>(), me.Path("mfaSetupRequired")!.GetValue<bool>()));

        var blocked = (X["blocked"]!["status"]!.GetValue<int>(), X["blocked"]!["code"]!.GetValue<string>());
        foreach (var b in X["blockedWhilePending"]!.AsArray())
        {
            var (method, path) = (b![0]!.GetValue<string>(), b[1]!.GetValue<string>());
            var r = method == "GET" ? await c.Get(U(path, c.WorkspaceId)) : await c.Post(U(path, c.WorkspaceId), new { name = "Klant" }, false);
            Assert.True(blocked == (r.Code, r.S("code")), $"{method} {path}: {r.Code} {r.Body?.ToJsonString()}");
        }
        Res? setup = null;
        foreach (var a in X["allowedWhilePending"]!.AsArray())
        {
            var (method, path, status) = (a![0]!.GetValue<string>(), a[1]!.GetValue<string>(), a[2]!.GetValue<int>());
            var r = method == "GET" ? await c.Get(U(path, c.WorkspaceId)) : await c.Post(U(path, c.WorkspaceId), null, false);
            Assert.True(status == r.Code, $"{method} {path}: {r.Code} {r.Body?.ToJsonString()}");
            if (path == "/auth/mfa/setup") setup = r;
        }
        Assert.True((await c.Get("/api/v1/auth/mfa")).Path("required")!.GetValue<bool>());

        // Enabling unlocks this same session.
        var secret = Totp.FromBase32(setup!.S("secret"));
        Assert.Equal(200, (await c.Post("/api/v1/auth/mfa/enable", new { code = Code(secret) }, false)).Code);
        Assert.Equal(X["afterEnable"]!["status"]!.GetValue<int>(), (await c.Get("/sales-invoices")).Code);
        Assert.Equal(201, (await c.Post("/customers", new { name = "Klant Testbedrijf B.V." }, false)).Code);
        Assert.False((await c.Get("/api/v1/me")).Path("mfaSetupRequired")!.GetValue<bool>());

        // From now on the normal two-step flow applies: password alone gives no session.
        var http = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        var pw = await new Client(http).Send(HttpMethod.Post, "/api/v1/auth/login", new { email = "eigenaar-mm@voorbeeld.test", password = Client.Password });
        Assert.True(pw.Path("mfaRequired")!.GetValue<bool>());
        Assert.Null(pw.Header("Set-Cookie"));

        // New phone: turning it off is a reset, and the session is limited again until a new authenticator is set up.
        var reset = await c.Post("/api/v1/auth/mfa/disable", new { password = Client.Password, code = Code(secret, 1) }, false);
        var rx = X["resetWhileRequired"]!;
        Assert.Equal((rx["status"]!.GetValue<int>(), rx["mfaSetupRequired"]!.GetValue<bool>()), (reset.Code, reset.Path("mfaSetupRequired")!.GetValue<bool>()));
        var after = await c.Get("/sales-invoices");
        Assert.Equal((rx["thenBlocked"]!["status"]!.GetValue<int>(), rx["thenBlocked"]!["code"]!.GetValue<string>()), (after.Code, after.S("code")));
        Assert.True((await c.Get("/api/v1/me")).Path("mfaSetupRequired")!.GetValue<bool>());
    }

    [Fact]
    public async Task Password_step_says_setup_is_required_and_an_existing_session_is_limited_too()
    {
        var c = await Client.NewOwner(f, "mm2");
        var http = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        var login = await new Client(http).Send(HttpMethod.Post, "/api/v1/auth/login", new { email = "eigenaar-mm2@voorbeeld.test", password = Client.Password });
        Assert.Equal(200, login.Code);
        Assert.Equal(X["login"]!["mfaSetupRequired"]!.GetValue<bool>(), login.Path("mfaSetupRequired")!.GetValue<bool>());
        // The earlier session (sign-up login) is limited in the same way: the check is per request, not per login.
        Assert.Equal(403, (await c.Get("/periods")).Code);
        Assert.Equal(200, (await c.Post("/api/v1/auth/logout", null, false)).Code);
    }
}
