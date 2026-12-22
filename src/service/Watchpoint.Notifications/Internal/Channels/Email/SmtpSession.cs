using System.Net.Security;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Watchpoint.Notifications.Internal.Channels.Email;

/// <summary>An SMTP connection (MailKit's <see cref="SmtpClient"/> in production, a fake in tests).</summary>
internal interface ISmtpSession : IDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(string host, int port, SecureSocketOptions options, RemoteCertificateValidationCallback? validation, CancellationToken ct);

    Task AuthenticateAsync(string user, string password, CancellationToken ct);

    Task AuthenticateOAuth2Async(string user, string accessToken, CancellationToken ct);

    Task<string> SendAsync(MimeMessage message, CancellationToken ct);

    Task DisconnectAsync(CancellationToken ct);
}

/// <summary>The MailKit session.</summary>
internal sealed class MailKitSmtpSession : ISmtpSession
{
    private readonly SmtpClient _client = new();

    public bool IsConnected => _client.IsConnected;

    public Task ConnectAsync(string host, int port, SecureSocketOptions options, RemoteCertificateValidationCallback? validation, CancellationToken ct)
    {
        _client.ServerCertificateValidationCallback = validation;
        _client.Timeout = 30_000;
        return _client.ConnectAsync(host, port, options, ct);
    }

    public Task AuthenticateAsync(string user, string password, CancellationToken ct) => _client.AuthenticateAsync(user, password, ct);

    public Task AuthenticateOAuth2Async(string user, string accessToken, CancellationToken ct) =>
        _client.AuthenticateAsync(new SaslMechanismOAuth2(user, accessToken), ct);

    public async Task<string> SendAsync(MimeMessage message, CancellationToken ct) => (await _client.SendAsync(new MailKit.SendRequest(message), ct).ConfigureAwait(false)).ResponseText;

    public Task DisconnectAsync(CancellationToken ct) => _client.DisconnectAsync(true, ct);

    public void Dispose() => _client.Dispose();
}
