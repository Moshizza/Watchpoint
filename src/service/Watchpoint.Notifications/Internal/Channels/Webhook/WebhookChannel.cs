using System.Net.Http.Headers;
using System.Text;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Webhook;

/// <summary>
/// A webhook endpoint (spec NOT §8.2): POSTs the rendered JSON body with the configured headers, the signature header when a secret is set,
/// and <c>X-Watchpoint-Message-Id</c> (receivers deduplicate on it); 10 s timeout. 2xx = sent; 408, 429, 5xx and timeouts = transient; other
/// 4xx = permanent.
/// </summary>
internal sealed class WebhookChannel(StoredChannel channel, HttpClient http, ISecretVault? vault, TimeProvider time) : INotificationChannel, IDisposable
{
    public const string MessageIdHeader = "X-Watchpoint-Message-Id";

    private readonly WebhookSettings _settings = channel.Document.Webhook ?? throw new ArgumentException("Not a webhook channel.", nameof(channel));

    public ChannelKind Kind => ChannelKind.Webhook;

    public string InstanceId => channel.Document.InstanceId;

    public async ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!Uri.TryCreate(_settings.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && _settings.AllowHttp)))
        {
            return DeliveryResult.Permanent(NotificationErrors.ChannelInvalid);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(message.Body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        foreach (var (name, value) in _settings.Headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        request.Headers.TryAddWithoutValidation(MessageIdHeader, message.MessageId.ToString());
        if (_settings.SigningSecret is { } secretId && vault is not null)
        {
            var read = await vault.ReadAsync(secretId, new SecretOwner(NotificationsDbContext.ModuleName, channel.Id), "notifications.webhook.sign", ct).ConfigureAwait(false);
            if (!read.TryGetValue(out var secret, out var error))
            {
                return DeliveryResult.Transient("signing secret unavailable: " + error.Code.Value);
            }

            using (secret)
            {
                var now = time.GetUtcNow();
                request.Headers.TryAddWithoutValidation(WebhookSignature.Header, secret.Use(s => WebhookSignature.Sign(s, message.Body, now)));
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 1, 120)));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var outcome = RetryPolicy.Classify(status);
            return outcome == DeliveryOutcome.Sent
                ? DeliveryResult.Sent(response.Headers.TryGetValues("X-Request-Id", out var ids) ? ids.FirstOrDefault() : null)
                : new DeliveryResult(outcome, null, "http " + status.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return DeliveryResult.Transient("timeout");
        }
        catch (HttpRequestException ex)
        {
            return DeliveryResult.Transient($"no connection: {ex.HttpRequestError}: {ex.Message}");
        }
    }

    public async ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct)
    {
        var body = "{\"kind\":\"test\",\"text\":\"This is a test message from Watchpoint.\"}";
        var result = await SendAsync(new ChannelMessage(Guid.CreateVersion7(), address, address, null, body, null, "en", NotificationPriority.Normal), ct).ConfigureAwait(false);
        return new ChannelTestResult(result.Outcome == DeliveryOutcome.Sent, result.Error);
    }

    public void Dispose() => http.Dispose();
}
