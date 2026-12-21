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
    public void Invoice_mail_keeps_the_sender_address_and_carries_the_pdf()
    {
        byte[] pdf = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x0A];
        var msg = SmtpMailer.Build("Boekhouding <noreply@shivaboekhouding.nl>", new("klant@voorbeeld.test", "Factuur 2026-0001", "Tekst")
            { FromName = "Bakkerij, \"De Korst\" <x@y.test>", ReplyTo = "bakker@voorbeeld.test", Attachment = new("2026-0001.pdf", pdf) }, "beheer@voorbeeld.test");
        // The mail server only accepts its own sender address; the business name is just a label.
        Assert.Equal(("noreply@shivaboekhouding.nl", "Bakkerij, \"De Korst\" <x@y.test>"), (Assert.Single(msg.From.Mailboxes).Address, msg.From.Mailboxes.Single().Name));
        Assert.Equal("bakker@voorbeeld.test", Assert.Single(msg.ReplyTo.Mailboxes).Address);
        var part = Assert.IsType<MimeKit.MimePart>(Assert.Single(msg.Attachments));
        using var content = new MemoryStream();
        part.Content!.DecodeTo(content);
        Assert.Equal(("application/pdf", "2026-0001.pdf"), (part.ContentType.MimeType, part.FileName));
        Assert.Equal(pdf, content.ToArray());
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
