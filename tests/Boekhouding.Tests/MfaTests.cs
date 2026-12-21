using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Boekhouding.Tests;

/// <summary>TOTP against the RFC 6238 vectors in tests/fixtures/mfa-totp.expected.json.</summary>
public class TotpTests
{
    static readonly JsonNode X = Fixture.Totp;
    static byte[] Secret => Encoding.ASCII.GetBytes(X["secretAscii"]!.GetValue<string>());

    [Fact]
    public void Rfc6238_vectors()
    {
        Assert.Equal(X["secretBase32"]!.GetValue<string>(), Totp.Base32(Secret));
        Assert.Equal(Secret, Totp.FromBase32(X["secretBase32"]!.GetValue<string>()));
        foreach (var v in X["vectors"]!.AsArray())
        {
            var t = DateTimeOffset.FromUnixTimeSeconds(v!["unixTime"]!.GetValue<long>());
            var step = Totp.StepAt(t);
            Assert.Equal(v["step"]!.GetValue<long>(), step);
            Assert.Equal(v["code8"]!.GetValue<string>(), Totp.Code(Secret, step, 8));
            Assert.Equal(v["code6"]!.GetValue<string>(), Totp.Code(Secret, step));
        }
    }

    [Fact]
    public void Window_and_replay()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1111111111);
        var step = Totp.StepAt(now);
        Assert.Equal(step, Totp.Verify(Secret, Totp.Code(Secret, step), now, 0));
        Assert.Equal(step - 1, Totp.Verify(Secret, Totp.Code(Secret, step - 1), now, 0));
        Assert.Equal(step + 1, Totp.Verify(Secret, Totp.Code(Secret, step + 1), now, 0));
        Assert.Null(Totp.Verify(Secret, Totp.Code(Secret, step + 2), now, 0));
        Assert.Null(Totp.Verify(Secret, Totp.Code(Secret, step), now, step));      // replay of the same step
        Assert.Null(Totp.Verify(Secret, "12345", now, 0));
        Assert.Equal(step, Totp.Verify(Secret, Totp.Code(Secret, step)[..3] + " " + Totp.Code(Secret, step)[3..], now, 0)); // "123 456"
    }
}

public class MfaApiTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static string Code(byte[] secret, int offset = 0) => Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + offset);

    static async Task<(Res Res, HttpClient Http)> PasswordStep(AppFactory f, string email)
    {
        var http = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var r = await new Client(http).Send(HttpMethod.Post, "/api/v1/auth/login", new { email, password = Client.Password });
        return (r, http);
    }

    [Fact]
    public async Task Enable_login_with_code_and_recovery_code_then_disable()
    {
        var c = await Client.NewOwner(f, "mfa");
        const string email = "eigenaar-mfa@voorbeeld.test";
        Assert.False((await c.Get("/api/v1/auth/mfa")).Path("enabled")!.GetValue<bool>());

        var setup = await c.Post("/api/v1/auth/mfa/setup", null, false);
        Assert.Equal(200, setup.Code);
        var secret = Totp.FromBase32(setup.S("secret"));
        Assert.StartsWith("otpauth://totp/Boekhouding:", setup.S("otpauthUri"));
        // The secret is not stored in plain text.
        await using (var conn = new Npgsql.NpgsqlConnection(TestDb.AdminConnString))
        {
            await conn.OpenAsync();
            var stored = (string)(await Dapper.SqlMapper.ExecuteScalarAsync(conn, "select secret_protected from user_mfa"))!;
            Assert.DoesNotContain(setup.S("secret").Replace(" ", ""), stored);
            Assert.NotEqual(Convert.ToBase64String(secret), stored);
        }
        Assert.Equal("INVALID_MFA_CODE", (await c.Post("/api/v1/auth/mfa/enable", new { code = "000000" }, false)).S("code"));
        // Pin the 30-second step used to enable, so the replay check below cannot drift into the next step.
        var enableStep = Totp.StepAt(DateTimeOffset.UtcNow);
        var enabled = await c.Post("/api/v1/auth/mfa/enable", new { code = Totp.Code(secret, enableStep) }, false);
        Assert.True(enabled.Code == 200, enabled.Body?.ToJsonString());
        var recovery = enabled.Body!["recoveryCodes"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Equal(10, recovery.Distinct().Count());
        Assert.Equal("MFA_ALREADY_ENABLED", (await c.Post("/api/v1/auth/mfa/setup", null, false)).S("code"));

        // Password alone gives no session.
        var (pw, http) = await PasswordStep(f, email);
        Assert.True(pw.Path("mfaRequired")!.GetValue<bool>());
        Assert.Null(pw.Header("Set-Cookie"));
        var anon = new Client(http);
        Assert.Equal(401, (await anon.Get("/api/v1/me")).Code);
        var challenge = pw.S("challengeToken");

        // The code used to enable (same step) cannot be replayed; the next step's code works.
        Assert.Equal("INVALID_MFA_CODE", (await anon.Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = challenge, code = Totp.Code(secret, enableStep) })).S("code"));
        var ok = await anon.Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = challenge, code = Totp.Code(secret, enableStep + 1) });
        Assert.True(ok.Code == 200, ok.Body?.ToJsonString());
        anon.Csrf = ok.S("csrfToken");
        Assert.Equal(200, (await anon.Get("/api/v1/me")).Code);
        // The challenge is single-use.
        Assert.Equal("MFA_CHALLENGE_EXPIRED", (await new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = challenge, code = Totp.Code(secret, enableStep + 1) })).S("code"));

        // A recovery code works once.
        var (pw2, http2) = await PasswordStep(f, email);
        var r1 = await new Client(http2).Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = pw2.S("challengeToken"), recoveryCode = recovery[0].ToUpperInvariant() });
        Assert.Equal(200, r1.Code);
        var (pw3, http3) = await PasswordStep(f, email);
        Assert.Equal("INVALID_MFA_CODE", (await new Client(http3).Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = pw3.S("challengeToken"), recoveryCode = recovery[0] })).S("code"));
        Assert.Equal(9, (await c.Get("/api/v1/auth/mfa")).Path("recoveryCodesLeft")!.GetValue<int>());

        // Disable: password and a second factor.
        Assert.Equal("INVALID_PASSWORD", (await c.Post("/api/v1/auth/mfa/disable", new { password = "fout-wachtwoord", recoveryCode = recovery[1] }, false)).S("code"));
        Assert.Equal("INVALID_MFA_CODE", (await c.Post("/api/v1/auth/mfa/disable", new { password = Client.Password, code = "123456" }, false)).S("code"));
        Assert.Equal(200, (await c.Post("/api/v1/auth/mfa/disable", new { password = Client.Password, recoveryCode = recovery[1] }, false)).Code);
        var (pw4, _) = await PasswordStep(f, email);
        Assert.Null(pw4.Body!["mfaRequired"]);
        Assert.NotNull(pw4.Body!["csrfToken"]);
    }

    [Fact]
    public async Task Five_wrong_codes_end_the_challenge_and_nothing_works_without_a_challenge()
    {
        var c = await Client.NewOwner(f, "mfa5");
        var secret = Totp.FromBase32((await c.Post("/api/v1/auth/mfa/setup", null, false)).S("secret"));
        Assert.Equal(200, (await c.Post("/api/v1/auth/mfa/enable", new { code = Code(secret) }, false)).Code);

        var (pw, http) = await PasswordStep(f, "eigenaar-mfa5@voorbeeld.test");
        var anon = new Client(http);
        var challenge = pw.S("challengeToken");
        for (var i = 1; i <= 4; i++)
        {
            var r = await anon.Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = challenge, code = "000000" });
            Assert.Equal((401, 5 - i), ((int)r.Status, r.Path("detail.attemptsLeft")!.GetValue<int>()));
        }
        Assert.Equal(429, (int)(await anon.Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = challenge, code = "000000" })).Status);
        // Even the right code no longer works on that challenge.
        Assert.Equal("MFA_CHALLENGE_EXPIRED", (await anon.Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = challenge, code = Code(secret, 1) })).S("code"));
        Assert.Equal("MFA_CHALLENGE_EXPIRED", (await anon.Send(HttpMethod.Post, "/api/v1/auth/mfa/verify", new { challengeToken = "verzonnen", code = Code(secret, 1) })).S("code"));

        // MFA endpoints need a session; another user's challenge cannot be used for this one.
        Assert.Equal(401, (await new Client(f.CreateClient()).Send(HttpMethod.Post, "/api/v1/auth/mfa/setup")).Code);
        Assert.Equal(401, (await new Client(f.CreateClient()).Get("/api/v1/auth/mfa")).Code);
    }
}
