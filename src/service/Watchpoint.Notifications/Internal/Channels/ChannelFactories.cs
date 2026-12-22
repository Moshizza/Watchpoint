using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels.Email;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Channels;

/// <summary>Creates SMTP channels.</summary>
internal sealed class EmailChannelFactory(Func<ISmtpSession> sessions, Func<HttpClient> http, Microsoft.Extensions.Options.IOptions<NotificationsOptions> options, TimeProvider time,
    ISecretVault? vault = null, IAttachmentSource? attachments = null) : IChannelFactory
{
    public ChannelKind Kind => ChannelKind.Email;

    public INotificationChannel Create(StoredChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var oauth = channel.Document.Email?.OAuth is not null && vault is not null
            ? new OAuthTokenProvider(http(), vault, new SecretOwner(NotificationsDbContext.ModuleName, channel.Id), time)
            : null;
        return new SmtpChannel(channel, sessions, vault, oauth, attachments, options.Value.MaxAttachmentBytes, time);
    }
}

/// <summary>Creates webhook channels, each with its own handler (TLS options of the endpoint).</summary>
internal sealed class WebhookChannelFactory(TimeProvider time, ISecretVault? vault = null, Func<StoredChannel, HttpClient>? http = null) : IChannelFactory
{
    public ChannelKind Kind => ChannelKind.Webhook;

    public INotificationChannel Create(StoredChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var client = http?.Invoke(channel) ?? Client(channel.Document.Webhook?.Tls);
        return new WebhookChannel(channel, client, vault, time);
    }

    private static HttpClient Client(TlsSettings? tls)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false };
        if (TlsValidation.Callback(tls) is { } callback)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = callback;
        }

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
