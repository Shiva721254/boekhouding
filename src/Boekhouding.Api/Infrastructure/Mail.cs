using System.Threading.Channels;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Boekhouding.Api.Infrastructure;

public sealed record MailAttachment(string FileName, byte[] Pdf);

/// <summary>FromName is only the name shown next to the configured sender address; ReplyTo replaces the configured Mail:ReplyTo.</summary>
public sealed record MailMessage(string To, string Subject, string Body)
{
    public string? FromName { get; init; }
    public string? ReplyTo { get; init; }
    public MailAttachment? Attachment { get; init; }
}

/// <summary>The message was certainly not accepted by the mail server. Any other exception means: unknown.
/// Login: the server refused our own sign-in (wrong mailbox password or user), so retrying will not help until the
/// configuration is fixed.</summary>
public sealed class MailNotAcceptedException(bool temporary, Exception inner, bool login = false) : Exception(inner.Message, inner)
{
    public bool Temporary { get; } = temporary && !login;
    public bool Login { get; } = login;
}

/// <summary>Sends one e-mail. Implementations must not log the body: it can hold a one-time link.</summary>
public interface IMailer
{
    Task SendAsync(MailMessage m, CancellationToken ct);
    /// <summary>False when no mail is configured, so a caller can refuse instead of dropping the message.</summary>
    bool Enabled => true;
}

/// <param name="ReplyTo">Optional Reply-To address: answers to a no-reply sender go here (for example the owner's own inbox).</param>
public sealed record MailOptions(string? From, string? SmtpHost, int SmtpPort, string? SmtpUser, string? SmtpPassword, string? PickupDirectory, string? ReplyTo = null)
{
    public static MailOptions Read(IConfiguration c) => new(c["Mail:From"], c["Mail:SmtpHost"], c.GetValue("Mail:SmtpPort", 587), c["Mail:SmtpUser"], c["Mail:SmtpPassword"], c["Mail:PickupDirectory"], c["Mail:ReplyTo"]);
}

/// <summary>SMTP with STARTTLS (port 587) or TLS (port 465). Credentials come from configuration (secret store), never from code.</summary>
public sealed class SmtpMailer(MailOptions o) : IMailer
{
    public async Task SendAsync(MailMessage m, CancellationToken ct)
    {
        var msg = Build(o.From!, m, o.ReplyTo);
        using var smtp = new SmtpClient();
        try
        {
            await smtp.ConnectAsync(o.SmtpHost!, o.SmtpPort, o.SmtpPort == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct);
            if (!string.IsNullOrEmpty(o.SmtpUser)) await smtp.AuthenticateAsync(o.SmtpUser, o.SmtpPassword ?? "", ct);
        }
        catch (AuthenticationException e) { throw new MailNotAcceptedException(false, e, login: true); } // nothing was sent yet
        catch (Exception e) when (e is not OperationCanceledException) { throw new MailNotAcceptedException(true, e); } // nothing was sent yet
        try { await smtp.SendAsync(new MailKit.SendRequest(msg), ct); }
        catch (SmtpCommandException e) { throw new MailNotAcceptedException((int)e.StatusCode is >= 400 and < 500, e); } // 4xx: try later, 5xx: refused
        // The server has accepted the message: a problem while saying goodbye does not change that.
        try { await smtp.DisconnectAsync(true, ct); } catch (Exception) { }
    }

    public static MimeMessage Build(string from, MailMessage m, string? replyTo = null)
    {
        var msg = new MimeMessage();
        var sender = MailboxAddress.Parse(from);
        msg.From.Add(m.FromName is { Length: > 0 } name ? new MailboxAddress(name, sender.Address) : sender);
        var answer = m.ReplyTo ?? replyTo;
        if (!string.IsNullOrWhiteSpace(answer)) msg.ReplyTo.Add(MailboxAddress.Parse(answer));
        msg.To.Add(MailboxAddress.Parse(m.To));
        msg.Subject = m.Subject;
        var text = new TextPart("plain") { Text = m.Body };
        msg.Body = m.Attachment is not { } a ? text : new Multipart("mixed")
        {
            text,
            new MimePart("application", "pdf")
            {
                Content = new MimeContent(new MemoryStream(a.Pdf)), ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                ContentTransferEncoding = ContentEncoding.Base64, FileName = a.FileName,
            },
        };
        return msg;
    }
}

/// <summary>Development: writes each message as an .eml file to a local folder instead of sending it.</summary>
public sealed class PickupMailer(MailOptions o) : IMailer
{
    public async Task SendAsync(MailMessage m, CancellationToken ct)
    {
        Directory.CreateDirectory(o.PickupDirectory!);
        var path = Path.Combine(o.PickupDirectory!, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.eml");
        await SmtpMailer.Build(o.From ?? "boekhouding@localhost", m, o.ReplyTo).WriteToAsync(path, ct);
    }
}

/// <summary>No mail configured: nothing is sent. Logs only that a message was dropped, never its content.</summary>
public sealed class NullMailer(ILogger<NullMailer> log) : IMailer
{
    public bool Enabled => false;
    public Task SendAsync(MailMessage m, CancellationToken ct)
    {
        log.LogWarning("E-mail not sent: Mail:SmtpHost and Mail:PickupDirectory are not configured.");
        return Task.CompletedTask;
    }
}

/// <summary>
/// Messages are sent in the background, so a request that sends mail takes as long as one that does not
/// (the forgot-password answer must not reveal whether an address has an account).
/// </summary>
public sealed class MailQueue
{
    readonly Channel<MailMessage> channel = Channel.CreateBounded<MailMessage>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite });
    public void Enqueue(MailMessage m) => channel.Writer.TryWrite(m);
    public ChannelReader<MailMessage> Reader => channel.Reader;
}

public sealed class MailSender(MailQueue queue, IMailer mailer, ILogger<MailSender> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var m in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try { await mailer.SendAsync(m, stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("E-mail could not be sent: {Type} {Message}", e.GetType().Name, e.Message); }
        }
    }
}
