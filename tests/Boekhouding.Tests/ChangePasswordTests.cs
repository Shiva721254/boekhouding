namespace Boekhouding.Tests;

/// <summary>
/// Change password while logged in. Expected behaviour, derived from the rule "only someone who knows the current
/// password may change it, and every other device must log in again":
///  wrong current password -> 422 INVALID_PASSWORD; new password shorter than 10 or equal to the old one -> 422 VALIDATION;
///  success -> 200, the other session ends (401), this session keeps working, the old password no longer logs in,
///  an open reset link stops working; after MfaFailureLimit wrong passwords even the right one gets 429.
/// </summary>
public class ChangePasswordTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync()
    {
        await TestDb.ResetSchema();
        f = new AppFactory(settings: new() { ["Auth:MfaFailureLimit"] = "3", ["App:BaseUrl"] = "https://boekhouding.test" });
    }
    public async Task DisposeAsync() => await f.DisposeAsync();

    const string NewPassword = "een-nieuw-wachtwoord-2026";
    static Task<Res> Change(Client c, string current, string next) =>
        c.Send(HttpMethod.Post, "/api/v1/auth/password/change", new { currentPassword = current, newPassword = next });
    Task<Res> Login(string email, string password) => new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/login", new { email, password });

    [Fact]
    public async Task Change_needs_the_current_password_and_ends_other_sessions()
    {
        var a = await Client.NewOwner(f, "cp1");
        const string email = "eigenaar-cp1@voorbeeld.test";
        var b = await Client.Login(f, email, a.WorkspaceId); // the same person on a second device

        var wrong = await Change(a, "niet-mijn-wachtwoord", NewPassword);
        Assert.Equal((422, "INVALID_PASSWORD"), (wrong.Code, wrong.S("code")));
        var tooShort = await Change(a, Client.Password, "kort");
        Assert.Equal((422, "VALIDATION"), (tooShort.Code, tooShort.S("code")));
        var same = await Change(a, Client.Password, Client.Password);
        Assert.Equal((422, "VALIDATION"), (same.Code, same.S("code")));
        Assert.Equal(200, (await b.Get("/api/v1/me")).Code); // nothing changed yet

        // An open reset link from before the change must stop working.
        Assert.Equal(202, (await new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/password/forgot", new { email })).Code);
        var mail = (await f.Mail.WaitFor(1))[0];
        var token = System.Text.RegularExpressions.Regex.Match(mail.Body, "wachtwoord-herstellen/([A-Za-z0-9_-]+)").Groups[1].Value;

        var ok = await Change(a, Client.Password, NewPassword);
        Assert.Equal(200, ok.Code);
        Assert.Equal(1, ok.Path("otherSessionsEnded")!.GetValue<int>());
        Assert.Equal(200, (await a.Get("/api/v1/me")).Code);
        Assert.Equal(401, (await b.Get("/api/v1/me")).Code);
        Assert.Equal(401, (await Login(email, Client.Password)).Code);
        Assert.Equal(200, (await Login(email, NewPassword)).Code);
        var reset = await new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/password/reset", new { token, password = "via-oude-link-2026" });
        Assert.Equal((410, "RESET_LINK_INVALID"), (reset.Code, reset.S("code")));
    }

    [Fact]
    public async Task Guessing_the_current_password_is_limited()
    {
        var a = await Client.NewOwner(f, "cp2");
        for (var i = 0; i < 3; i++) Assert.Equal(422, (await Change(a, $"gok-{i}-wachtwoord", NewPassword)).Code);
        var locked = await Change(a, Client.Password, NewPassword);
        Assert.Equal((429, "TOO_MANY_ATTEMPTS"), (locked.Code, locked.S("code")));
        Assert.Equal(200, (await Login("eigenaar-cp2@voorbeeld.test", Client.Password)).Code); // unchanged
    }

    [Fact]
    public async Task Without_a_session_nothing_changes()
    {
        var anon = new Client(f.CreateClient());
        var r = await Change(anon, Client.Password, NewPassword);
        Assert.Contains(r.Code, new[] { 401, 403 });
    }
}
