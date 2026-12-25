using System.Threading.Channels;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Watchpoint.Portal.Notifications;

internal sealed record Mail(string To, string Subject, string Body);

/// <summary>Sends one e-mail.</summary>
internal interface IMailSender
{
    Task SendAsync(Mail mail, CancellationToken ct);
}

/// <summary>Sends with the company's mail server, encrypted or not at all.</summary>
internal sealed class SmtpMailSender(IOptions<PortalOptions> options) : IMailSender
{
    public async Task SendAsync(Mail mail, CancellationToken ct)
    {
        var settings = options.Value.Mail;
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(settings.From));
        message.To.Add(MailboxAddress.Parse(mail.To));
        message.Subject = mail.Subject;
        message.Body = new TextPart("plain") { Text = mail.Body };
        using var client = new SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync(settings.Host!, settings.Port, settings.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct);
        if (settings.User is { Length: > 0 } user)
        {
            await client.AuthenticateAsync(user, settings.Password ?? "", ct);
        }

        await client.SendAsync(new MailKit.SendRequest(message), ct);
        await client.DisconnectAsync(quit: true, ct);
    }
}

/// <summary>
/// Sends e-mails after the answer, so that how long an answer takes does not tell whether an account exists. What waits is lost when
/// the portal stops: whoever misses a link asks for a new one.
/// </summary>
internal sealed partial class MailQueue(IMailSender sender, IOptions<PortalOptions> options, ILogger<MailQueue> logger) : BackgroundService
{
    private readonly Channel<Mail> _waiting = Channel.CreateBounded<Mail>(1000);

    public void Send(MailKind kind, string language, string to, string pathAndQuery)
    {
        var (subject, body) = MailTexts.For(kind, language);
        var link = options.Value.PublicUrl.TrimEnd('/') + pathAndQuery;
        if (string.IsNullOrEmpty(options.Value.Mail.Host) || !_waiting.Writer.TryWrite(new Mail(to, subject, body.Replace("{0}", link, StringComparison.Ordinal))))
        {
            LogNotSent(kind);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var mail in _waiting.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await sender.SendAsync(mail, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // The type only: the server's answer can hold the address.
                LogFailed(e.GetType().Name);
            }
        }
    }

    [LoggerMessage(6044, LogLevel.Warning, "An e-mail ({Kind}) was not sent: no mail server is set, or too many are waiting")]
    private partial void LogNotSent(MailKind kind);

    [LoggerMessage(6045, LogLevel.Warning, "The mail server did not take an e-mail: {Error}")]
    private partial void LogFailed(string error);
}
