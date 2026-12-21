using System.Text.Json.Nodes;
using Boekhouding.Api.Modules;
using Dapper;

namespace Boekhouding.Tests;

/// <summary>Invitation-only accounts (owner decision 2026-12-12), checked against tests/fixtures/invitations.expected.json.</summary>
public class InvitationTests : IAsyncLifetime
{
    static readonly JsonNode X = Fixture.Invitations;
    AppFactory open = null!;   // sign-up allowed: creates the owners these tests start from
    AppFactory closed = null!; // the product setting: invitation-only
    public async Task InitializeAsync()
    {
        await TestDb.ResetSchema();
        open = new AppFactory();
        closed = new AppFactory(settings: new() { ["Auth:OpenSignup"] = "false" });
    }
    public async Task DisposeAsync() { await open.DisposeAsync(); await closed.DisposeAsync(); }

    static (int, string?) SC(Res r) => (r.Code, r.Body?["code"]?.GetValue<string>());
    static (int, string?) Expect(JsonNode n) => (n["status"]!.GetValue<int>(), n["code"]?.GetValue<string>());
    static string TokenOf(string path) => path[Invitations.LinkPrefix.Length..];
    Client Anon() => new(closed.CreateClient());

    [Fact]
    public async Task Sign_up_without_an_invitation_is_refused()
    {
        var r = await Anon().Send(HttpMethod.Post, "/api/v1/auth/signup", new { email = "x@voorbeeld.test", password = Client.Password, displayName = "X", business = Client.Business() });
        Assert.Equal(Expect(X["openSignupRefused"]!), SC(r));
        Assert.Equal(X["meta"]!["openSignup"]!.GetValue<bool>(), (await Anon().Get("/api/v1/meta")).Path("openSignup")!.GetValue<bool>());
    }

    [Fact]
    public async Task Owner_invites_a_bookkeeper_who_accepts_once_and_gets_the_role()
    {
        var owner = await Client.NewOwner(open, "inv1");
        var mi = X["memberInvite"]!;
        var inv = await owner.Post("/invitations", mi["input"], false);
        Assert.Equal((mi["status"]!.GetValue<int>(), mi["added"]!.GetValue<bool>()), (inv.Code, inv.Path("added")!.GetValue<bool>()));
        var path = inv.S("path");
        Assert.StartsWith(mi["pathPrefix"]!.GetValue<string>(), path);
        var days = (DateTime.Parse(inv.S("expiresAt")).ToUniversalTime() - DateTime.UtcNow).TotalDays;
        Assert.InRange(days, mi["expiresInDays"]!.GetValue<int>() - 0.01, mi["expiresInDays"]!.GetValue<int>() + 0.01);
        // Only the hash is stored.
        await using (var c = await TestDb.OpenAdmin().OpenAsync())
            Assert.False(await c.ExecuteScalarAsync<bool>("select exists(select 1 from invitation where token_hash=@t)", new { t = TokenOf(path) }));
        Assert.Equal(X["openInvitationsListed"]!.GetValue<int>(), (await owner.Get("/invitations")).Body!.AsArray().Count);

        var look = await Anon().Get($"/api/v1/invitations/{TokenOf(path)}");
        foreach (var (k, v) in mi["lookup"]!.AsObject()) Assert.Equal(v!.GetValue<string>(), look.S(k));

        var acc = mi["accept"]!;
        var body = new { token = TokenOf(path), displayName = acc["displayName"]!.GetValue<string>(), password = acc["password"]!.GetValue<string>() };
        Assert.Equal(acc["status"]!.GetValue<int>(), (await Anon().Send(HttpMethod.Post, "/api/v1/invitations/accept", body)).Code);
        Assert.Equal(Expect(mi["secondAccept"]!), SC(await Anon().Send(HttpMethod.Post, "/api/v1/invitations/accept", body)));

        var login = await new Client(closed.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/login", new { email = mi["input"]!["email"]!.GetValue<string>(), password = acc["password"]!.GetValue<string>() });
        Assert.Equal(mi["afterAccept"]!["loginStatus"]!.GetValue<int>(), login.Code);
        var members = (await owner.Get("/members")).Body!.AsArray();
        Assert.Contains(members, m => m!["email"]!.GetValue<string>() == mi["input"]!["email"]!.GetValue<string>() && m["role"]!.GetValue<string>() == mi["afterAccept"]!["role"]!.GetValue<string>());
        Assert.Empty((await owner.Get("/invitations")).Body!.AsArray());
    }

    [Fact]
    public async Task Existing_users_are_added_at_once_and_only_owners_invite_bookkeepers_or_viewers()
    {
        var owner = await Client.NewOwner(open, "inv2");
        await Client.NewOwner(open, "inv2b");
        var r = await owner.Post("/invitations", new { email = "eigenaar-inv2b@voorbeeld.test", role = "viewer" }, false);
        Assert.Equal((X["existingUserInvite"]!["status"]!.GetValue<int>(), true), (r.Code, r.Path("added")!.GetValue<bool>()));
        Assert.Equal(X["roleOwnerRefused"]!["status"]!.GetValue<int>(), (await owner.Post("/invitations", new { email = "a@voorbeeld.test", role = "owner" }, false)).Code);

        await owner.Post("/invitations", new { email = "eigenaar-inv2b@voorbeeld.test", role = "bookkeeper" }, false);
        var bk = await Client.Login(open, "eigenaar-inv2b@voorbeeld.test", owner.WorkspaceId);
        Assert.Equal(X["bookkeeperMayNotInvite"]!["status"]!.GetValue<int>(), (await bk.Post("/invitations", new { email = "b@voorbeeld.test", role = "viewer" }, false)).Code);
    }

    [Fact]
    public async Task Withdrawn_expired_and_unknown_links_do_not_work()
    {
        var owner = await Client.NewOwner(open, "inv3");
        var a = await owner.Post("/invitations", new { email = "a@voorbeeld.test", role = "viewer" }, false);
        Assert.Equal(200, (await owner.Send(HttpMethod.Delete, $"/invitations/{a.S("id")}")).Code);
        Assert.Equal(Expect(X["withdrawn"]!["lookup"]!), SC(await Anon().Get($"/api/v1/invitations/{TokenOf(a.S("path"))}")));

        var b = await owner.Post("/invitations", new { email = "b@voorbeeld.test", role = "viewer" }, false);
        await using (var c = await TestDb.OpenAdmin().OpenAsync())
            await c.ExecuteAsync("update invitation set expires_at = now() - interval '1 minute' where id=@id::uuid", new { id = b.S("id") });
        Assert.Equal(Expect(X["expired"]!["lookup"]!), SC(await Anon().Get($"/api/v1/invitations/{TokenOf(b.S("path"))}")));
        var acc = await Anon().Send(HttpMethod.Post, "/api/v1/invitations/accept", new { token = TokenOf(b.S("path")), displayName = "B", password = "nieuw-wachtwoord-2026" });
        Assert.Equal(Expect(X["expired"]!["lookup"]!), SC(acc));

        Assert.Equal(X["unknown"]!["lookup"]!["status"]!.GetValue<int>(), (await Anon().Get("/api/v1/invitations/bestaat-niet")).Code);
    }

    [Fact]
    public async Task An_invited_business_owner_creates_a_workspace_with_the_invited_address()
    {
        var oi = X["ownerInvite"]!;
        var email = oi["email"]!.GetValue<string>();
        await Anon().Get("/api/v1/health"); // starts the app, which applies the migrations
        var path = await Invitations.InviteOwner(TestDb.Open(), email);
        Assert.Equal(oi["lookup"]!["kind"]!.GetValue<string>(), (await Anon().Get($"/api/v1/invitations/{TokenOf(path)}")).S("kind"));
        var r = await Anon().Send(HttpMethod.Post, "/api/v1/invitations/accept",
            new { token = TokenOf(path), displayName = "Ondernemer", password = Client.Password, email = "iemand-anders@voorbeeld.test", business = Client.Business() });
        Assert.Equal(oi["acceptWithBusiness"]!["status"]!.GetValue<int>(), r.Code);
        var c = await Client.Login(closed, email, r.S("workspaceId"));
        Assert.Equal(oi["acceptWithBusiness"]!["role"]!.GetValue<string>(), (await c.Get("/")).S("role"));
        Assert.Equal(410, (await Anon().Get($"/api/v1/invitations/{TokenOf(path)}")).Code);
    }
}
