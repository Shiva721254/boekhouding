using Boekhouding.Api.Domain;
using Boekhouding.Api.Modules;

namespace Boekhouding.Tests;

/// <summary>
/// The owner resets the two-step login of a member who lost phone and recovery codes (HANDOVER known gap).
/// Expected, derived from the rules before writing the code:
///  owner + reason + member of this workspace only -> 200; the member's MFA is gone, every session of the member ends,
///    the password still works, and the audit log has member.mfa_reset with the reason;
///  no reason -> 422; own account -> 409 MFA_RESET_SELF; unknown user -> 404; bookkeeper -> 403;
///  a member who also has another workspace -> 409 MFA_RESET_OTHER_WORKSPACES (that owner does not control the other one).
/// </summary>
public class MemberMfaResetTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    async Task<Client> InvitedMember(Client owner, string email, string role)
    {
        var inv = await owner.Post("/invitations", new { email, role }, false);
        Assert.True(inv.Code == 201, inv.Body?.ToJsonString());
        var token = inv.S("path")[Invitations.LinkPrefix.Length..];
        var acc = await new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/invitations/accept", new { token, displayName = email, password = Client.Password });
        Assert.Equal(201, acc.Code);
        return await Client.Login(f, email, owner.WorkspaceId);
    }

    static async Task EnableMfa(Client c)
    {
        var setup = await c.Post("/api/v1/auth/mfa/setup", null, false);
        var secret = Totp.FromBase32(setup.S("secret"));
        Assert.Equal(200, (await c.Post("/api/v1/auth/mfa/enable", new { code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) }, false)).Code);
    }

    static Task<Res> Reset(Client c, string userId, string? reason) => c.Post($"/members/{userId}/mfa-reset", new { reason }, false);

    [Fact]
    public async Task Owner_resets_a_members_two_step_login_with_a_reason()
    {
        var owner = await Client.NewOwner(f, "mr");
        var member = await InvitedMember(owner, "boekhouder-mr@voorbeeld.test", "bookkeeper");
        await EnableMfa(member);
        var memberId = (await member.Get("/api/v1/me")).S("userId");
        var ownerId = (await owner.Get("/api/v1/me")).S("userId");
        Assert.True((await owner.Get("/members")).Body!.AsArray().First(m => m!["id"]!.GetValue<string>() == memberId)!["mfa_enabled"]!.GetValue<bool>());

        Assert.Equal(422, (await Reset(owner, memberId, "")).Code);
        Assert.Equal((409, "MFA_RESET_SELF"), ((await Reset(owner, ownerId, "eigen telefoon kwijt")).Code, (await Reset(owner, ownerId, "eigen telefoon kwijt")).S("code")));
        Assert.Equal(404, (await Reset(owner, Guid.NewGuid().ToString(), "telefoon kwijt")).Code);
        Assert.Equal(403, (await Reset(member, ownerId, "telefoon kwijt")).Code);
        Assert.Equal(200, (await member.Get("/api/v1/me")).Code); // nothing changed yet

        var r = await Reset(owner, memberId, "telefoon en herstelcodes kwijt (gebeld 21-12)");
        Assert.Equal(200, r.Code);
        Assert.True(r.Path("hadMfa")!.GetValue<bool>());
        Assert.Equal(401, (await member.Get("/api/v1/me")).Code); // every session of the member ended
        Assert.False((await owner.Get("/members")).Body!.AsArray().First(m => m!["id"]!.GetValue<string>() == memberId)!["mfa_enabled"]!.GetValue<bool>());

        // The password still works; with two-step login optional the member is in at once and can turn it on again.
        var again = await Client.Login(f, "boekhouder-mr@voorbeeld.test", owner.WorkspaceId);
        Assert.False((await again.Get("/api/v1/auth/mfa")).Path("enabled")!.GetValue<bool>());

        var audit = (await owner.Get("/audit-events")).Body!.AsArray().First(a => a!["action"]!.GetValue<string>() == "member.mfa_reset")!;
        Assert.Equal(memberId, audit["target_id"]!.GetValue<string>());
        Assert.Contains("herstelcodes kwijt", audit["data"]!.ToJsonString());
    }

    [Fact]
    public async Task A_member_with_another_workspace_is_not_reset_here()
    {
        var owner = await Client.NewOwner(f, "mr2");
        var other = await Client.NewOwner(f, "mr2b"); // owns a workspace of its own
        Assert.Equal(200, (await owner.Post("/members", new { email = "eigenaar-mr2b@voorbeeld.test", role = "bookkeeper" }, false)).Code);
        var otherId = (await other.Get("/api/v1/me")).S("userId");
        var r = await Reset(owner, otherId, "telefoon kwijt");
        Assert.Equal((409, "MFA_RESET_OTHER_WORKSPACES"), (r.Code, r.S("code")));
        Assert.Equal(200, (await other.Get("/api/v1/me")).Code);
    }
}
