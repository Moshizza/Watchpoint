using System.Threading.Channels;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using Watchpoint.Portal.Accounts;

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
/// Does what an e-mail needs after the answer, so that how long an answer takes does not tell whether an account exists. What waits is
/// lost when the portal stops: whoever misses a link asks for a new one.
/// </summary>
internal sealed partial class MailQueue(IServiceScopeFactory scopes, IMailSender sender, IOptions<PortalOptions> options, PortalMeter meter, ILogger<MailQueue> logger) : BackgroundService
{
    private readonly Channel<Func<CancellationToken, Task>> _waiting = Channel.CreateBounded<Func<CancellationToken, Task>>(1000);

    public void Send(MailKind kind, string language, string to, string pathAndQuery)
    {
        var (subject, body) = MailTexts.For(kind, language);
        var mail = new Mail(to, subject, body.Replace("{0}", options.Value.PublicUrl.TrimEnd('/') + pathAndQuery, StringComparison.Ordinal));
        if (string.IsNullOrEmpty(options.Value.Mail.Host) || !_waiting.Writer.TryWrite(ct => sender.SendAsync(mail, ct)))
        {
            meter.MailNotSent();
            LogNotSent(kind);
        }
    }

    /// <summary>Looks for the account of somebody who forgot the password, and sends the link.</summary>
    public void Forgotten(string email)
    {
        if (!_waiting.Writer.TryWrite(async ct =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AccountService>().ForgottenAsync(email, ct);
        }))
        {
            meter.MailNotSent();
            LogNotSent(MailKind.PasswordForgotten);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var work in _waiting.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await work(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // The type only: the message can hold the address.
                meter.MailNotSent();
                LogFailed(e.GetType().Name);
            }
        }
    }

    [LoggerMessage(6044, LogLevel.Warning, "An e-mail ({Kind}) was not sent: no mail server is set, or too many are waiting")]
    private partial void LogNotSent(MailKind kind);

    [LoggerMessage(6045, LogLevel.Warning, "An e-mail was not sent: {Error}")]
    private partial void LogFailed(string error);
}
