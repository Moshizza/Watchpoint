using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Sms;

/// <summary>SMS over the HTTP service of a provider (spec NOT §9.1).</summary>
internal sealed class SmsChannel(StoredChannel channel, HttpClient http, ISecretVault? vault) : INotificationChannel, IDisposable
{
    private readonly SmsSettings _settings = channel.Document.Sms ?? throw new ArgumentException("Not an SMS channel.", nameof(channel));

    public ChannelKind Kind => ChannelKind.Sms;

    public string InstanceId => channel.Document.InstanceId;

    public async ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (SmsProviders.Find(_settings.Provider) is not { } provider)
        {
            return DeliveryResult.Permanent(NotificationErrors.ChannelInvalid);
        }

        string? secret = null;
        if (_settings.Secret is { } secretId && vault is not null)
        {
            var read = await vault.ReadAsync(secretId, new SecretOwner(NotificationsDbContext.ModuleName, channel.Id), "notifications.sms.send", ct).ConfigureAwait(false);
            if (!read.TryGetValue(out var value, out var error))
            {
                return DeliveryResult.Transient("secret unavailable: " + error.Code.Value);
            }

            using (value)
            {
                secret = value.Use(s => Encoding.UTF8.GetString(s));
            }
        }

        using var request = provider.Request(_settings, new SmsOrder(message.MessageId, message.Address, message.Body, SmsProviders.Callback(_settings, InstanceId, message.MessageId)), secret);
        if (request.RequestUri is not { } url || (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && _settings.AllowHttp)))
        {
            return DeliveryResult.Permanent(NotificationErrors.ChannelInvalid);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 1, 60)));
        try
        {
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            return provider.Read(_settings, (int)response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return DeliveryResult.Transient("timeout");
        }
        catch (HttpRequestException ex)
        {
            return DeliveryResult.Transient("no connection: " + ex.HttpRequestError);
        }
    }

    public async ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct)
    {
        var result = await SendAsync(new ChannelMessage(Guid.CreateVersion7(), address, address, null, "Test message from Watchpoint.", null, "en", NotificationPriority.Normal), ct).ConfigureAwait(false);
        return new ChannelTestResult(result.Outcome == DeliveryOutcome.Sent, result.Error);
    }

    public void Dispose() => http.Dispose();

    internal static AuthenticationHeaderValue Basic(string? name, string? secret) => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(name + ":" + secret)));

    internal static string Http(int status) => "http " + status.ToString(CultureInfo.InvariantCulture);

    /// <summary>A code of a provider for the timeline and the log; anything longer or stranger than a code could be a text with the number in it.</summary>
    internal static string? Code(string provider, string? code) =>
        code is { Length: > 0 and <= 7 } && code.All(char.IsAsciiLetterOrDigit) ? provider + " " + code : null;
}
