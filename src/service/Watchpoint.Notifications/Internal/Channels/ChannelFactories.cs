using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels.Email;
using Watchpoint.Notifications.Internal.Channels.Sms;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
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
        var client = http?.Invoke(channel) ?? ChannelHttp.Client(channel.Document.Webhook?.Tls);
        return new WebhookChannel(channel, client, vault, time);
    }

}

/// <summary>Creates SMS channels: over HTTP, each with its own handler, or through a modem.</summary>
/// <param name="pins">The memory of the PINs that were tried; asked for late, because it needs the channels.</param>
/// <param name="time">The clock.</param>
/// <param name="vault">The vault.</param>
/// <param name="http">The client of a channel, for tests.</param>
internal sealed class SmsChannelFactory(Func<IPinMemory> pins, TimeProvider time, ISecretVault? vault = null, Func<StoredChannel, HttpClient>? http = null) : IChannelFactory
{
    public ChannelKind Kind => ChannelKind.Sms;

    public INotificationChannel Create(StoredChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return ModemDesk.IsModem(channel.Document) ? new GsmModemChannel(channel, pins(), time, vault) : new SmsChannel(channel, http?.Invoke(channel) ?? ChannelHttp.Client(channel.Document.Sms?.Tls), vault);
    }
}

/// <summary>HTTP clients of channels: with the TLS options of the endpoint, and no redirects (they could lead anywhere, with the message and the secret).</summary>
internal static class ChannelHttp
{
    public static HttpClient Client(TlsSettings? tls)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false };
        if (TlsValidation.Callback(tls) is { } callback)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = callback;
        }

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 64 * 1024 };
    }
}
