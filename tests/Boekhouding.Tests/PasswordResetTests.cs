using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Boekhouding.Api.Domain;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Dapper;

namespace Boekhouding.Tests;

/// <summary>Forgot password (owner decision 2026-12-12), checked against tests/fixtures/password-reset.expected.json.</summary>
public class PasswordResetTests : IAsyncLifetime
{
    static readonly JsonNode X = Fixture.PasswordReset;
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(settings: new() { ["App:BaseUrl"] = "https://boekhouding.test" }); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static (int, string?) SC(Res r) => (r.Code, r.Body?["code"]?.GetValue<string>());
    static (int, string?) Expect(JsonNode n) => (n["status"]!.GetValue<int>(), n["code"]?.GetValue<string>());
    Client Anon() => new(f.CreateClient());
    Task<Res> Forgot(string email) => Anon().Send(HttpMethod.Post, "/api/v1/auth/password/forgot", new { email });
    Task<Res> Reset(string token, string password) => Anon().Send(HttpMethod.Post, "/api/v1/auth/password/reset", new { token, password });
    Task<Res> Login(string email, string password) => Anon().Send(HttpMethod.Post, "/api/v1/auth/login", new { email, password });
    static string TokenIn(MailMessage m) => Regex.Match(m.Body, "wachtwoord-herstellen/([A-Za-z0-9_-]+)").Groups[1].Value;

    [Fact]
    public async Task The_answer_is_the_same_for_known_and_unknown_addresses_and_only_a_known_one_gets_mail()
    {
        var c = await Client.NewOwner(f, "pr1");
        var known = await Forgot("eigenaar-pr1@voorbeeld.test");
        var unknown = await Forgot("niemand@voorbeeld.test");
        Assert.Equal(X["forgot"]!["status"]!.GetValue<int>(), known.Code);
        Assert.Equal(X["unknownAddress"]!["status"]!.GetValue<int>(), unknown.Code);
        Assert.Equal(known.Body!.ToJsonString(), unknown.Body!.ToJsonString());

        var mails = await f.Mail.WaitFor(1);
        await Task.Delay(300); // give a (wrong) second mail the chance to arrive
        Assert.Equal(X["mail"]!["count"]!.GetValue<int>(), f.Mail.Sent.Count);
        var m = mails[0];
        Assert.Equal(("eigenaar-pr1@voorbeeld.test", X["mail"]!["subject"]!.GetValue<string>()), (m.To, m.Subject));
        Assert.Contains("https://boekhouding.test" + X["mail"]!["linkPrefix"]!.GetValue<string>(), m.Body);
        // Only the hash is stored.
        await using (var db = await TestDb.Open().OpenAsync())
        {
            Assert.False(await db.ExecuteScalarAsync<bool>("select exists(select 1 from password_reset where token_hash=@t)", new { t = TokenIn(m) }));
            var minutes = await db.ExecuteScalarAsync<double>("select extract(epoch from expires_at - created_at) / 60 from password_reset");
            Assert.Equal(X["mail"]!["validMinutes"]!.GetValue<int>(), (int)Math.Round(minutes));
        }
        Assert.Equal(200, (await c.Get("/periods")).Code);
    }

    [Fact]
    public async Task Reset_sets_the_password_once_and_ends_every_session()
    {
        var c = await Client.NewOwner(f, "pr2");
        const string email = "eigenaar-pr2@voorbeeld.test";
        await Forgot(email);
        var token = TokenIn((await f.Mail.WaitFor(1))[0]);
        Assert.Equal(X["shortPassword"]!["status"]!.GetValue<int>(), (await Reset(token, X["shortPassword"]!["password"]!.GetValue<string>())).Code);

        var pw = X["reset"]!["newPassword"]!.GetValue<string>();
        Assert.Equal(X["reset"]!["status"]!.GetValue<int>(), (await Reset(token, pw)).Code);
        var after = X["afterReset"]!;
        Assert.Equal(after["oldPasswordLogin"]!.GetValue<int>(), (await Login(email, Client.Password)).Code);
        Assert.Equal(after["newPasswordLogin"]!.GetValue<int>(), (await Login(email, pw)).Code);
        Assert.Equal(after["oldSession"]!.GetValue<int>(), (await c.Get("/api/v1/me")).Code);
        Assert.Equal(Expect(X["reuse"]!), SC(await Reset(token, "nog-een-wachtwoord-1")));
    }

    [Fact]
    public async Task Expired_and_replaced_links_do_not_work()
    {
        await Client.NewOwner(f, "pr3");
        const string email = "eigenaar-pr3@voorbeeld.test";
        await Forgot(email);
        var first = TokenIn((await f.Mail.WaitFor(1))[0]);
        await Forgot(email);
        var second = TokenIn((await f.Mail.WaitFor(2))[1]);
        Assert.Equal(Expect(X["replaced"]!["olderLink"]!), SC(await Reset(first, "nieuw-wachtwoord-2026")));

        await using (var db = await TestDb.Open().OpenAsync())
            await db.ExecuteAsync("update password_reset set expires_at = now() - interval '1 minute'");
        Assert.Equal(Expect(X["expired"]!), SC(await Reset(second, "nieuw-wachtwoord-2026")));
    }

    [Fact]
    public async Task At_most_three_mails_per_address_and_the_answer_does_not_change()
    {
        await Client.NewOwner(f, "pr4");
        var l = X["mailLimit"]!;
        for (var i = 0; i < l["requests"]!.GetValue<int>(); i++)
            Assert.Equal(l["statusEachTime"]!.GetValue<int>(), (await Forgot("eigenaar-pr4@voorbeeld.test")).Code);
        await f.Mail.WaitFor(l["mails"]!.GetValue<int>());
        await Task.Delay(300);
        Assert.Equal(l["mails"]!.GetValue<int>(), f.Mail.Sent.Count);
    }

    [Fact]
    public async Task After_a_reset_two_step_login_still_asks_for_the_code()
    {
        var c = await Client.NewOwner(f, "pr5");
        var setup = await c.Post("/api/v1/auth/mfa/setup", null, false);
        var secret = Totp.FromBase32(setup.S("secret"));
        Assert.Equal(200, (await c.Post("/api/v1/auth/mfa/enable", new { code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) }, false)).Code);
        await Forgot("eigenaar-pr5@voorbeeld.test");
        var token = TokenIn((await f.Mail.WaitFor(1))[0]);
        Assert.Equal(200, (await Reset(token, "nieuw-wachtwoord-2026")).Code);
        var login = await Login("eigenaar-pr5@voorbeeld.test", "nieuw-wachtwoord-2026");
        Assert.True(login.Path("mfaRequired")!.GetValue<bool>());
        Assert.Null(login.Header("Set-Cookie"));
    }
}
