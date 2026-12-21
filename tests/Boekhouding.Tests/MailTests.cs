using Boekhouding.Api.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Boekhouding.Tests;

/// <summary>Message headers built for outgoing mail (no SMTP server needed).</summary>
public class MailTests
{
    static readonly MailMessage Reset = new("klant@voorbeeld.test", "Wachtwoord herstellen", "Link: https://shivaboekhouding.nl/#herstel/x");

    [Fact]
    public void Reply_to_is_set_when_configured()
    {
        var msg = SmtpMailer.Build("Boekhouding <noreply@shivaboekhouding.nl>", Reset, "eigenaar+boekhouding@voorbeeld.test");
        Assert.Equal("noreply@shivaboekhouding.nl", Assert.Single(msg.From.Mailboxes).Address);
        Assert.Equal("eigenaar+boekhouding@voorbeeld.test", Assert.Single(msg.ReplyTo.Mailboxes).Address);
        Assert.Equal("klant@voorbeeld.test", Assert.Single(msg.To.Mailboxes).Address);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void No_reply_to_header_without_configuration(string? replyTo)
    {
        var msg = SmtpMailer.Build("noreply@shivaboekhouding.nl", Reset, replyTo);
        Assert.Empty(msg.ReplyTo);
    }

    [Fact]
    public void Options_read_reply_to_from_configuration()
    {
        var c = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mail:From"] = "noreply@shivaboekhouding.nl", ["Mail:SmtpHost"] = "smtp.strato.de", ["Mail:SmtpPort"] = "465",
            ["Mail:ReplyTo"] = "eigenaar+boekhouding@voorbeeld.test",
        }).Build();
        var o = MailOptions.Read(c);
        Assert.Equal(465, o.SmtpPort);
        Assert.Equal("eigenaar+boekhouding@voorbeeld.test", o.ReplyTo);
    }
}
