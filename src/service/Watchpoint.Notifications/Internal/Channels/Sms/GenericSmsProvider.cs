using System.Net.Http.Headers;
using System.Text;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Outbox;

namespace Watchpoint.Notifications.Internal.Channels.Sms;

/// <summary>Any gateway with an HTTP interface: address, method, body and the sign of success are settings. It reports like a webhook receiver.</summary>
internal sealed class GenericSmsProvider : ISmsProvider
{
    public HttpRequestMessage Request(SmsSettings settings, SmsOrder order, string? secret)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["to"] = order.To,
            ["toDigits"] = SmsProviders.Digits(order.To),
            ["from"] = settings.From ?? string.Empty,
            ["text"] = order.Text,
            ["id"] = order.Id.ToString(),
            ["callback"] = order.Callback ?? string.Empty,
            ["username"] = settings.Username ?? string.Empty,
        };

        // The secret goes into the body or a header, never into the address: addresses end up in logs.
        var request = new HttpRequestMessage(new HttpMethod(settings.Method), SmsText.Fill(settings.Url!, values, json: false));
        values["secret"] = secret ?? string.Empty;
        if (settings.Method != "GET")
        {
            var json = settings.Format == "json";
            request.Content = new StringContent(SmsText.Fill(settings.BodyTemplate ?? string.Empty, values, json), Encoding.UTF8,
                new MediaTypeHeaderValue(json ? "application/json" : "application/x-www-form-urlencoded"));
        }

        foreach (var (name, value) in settings.Headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        switch (settings.Authentication)
        {
            case "basic":
                request.Headers.Authorization = SmsChannel.Basic(settings.Username, secret);
                break;
            case "header":
                request.Headers.TryAddWithoutValidation(settings.AuthHeader, settings.AuthScheme is { Length: > 0 } scheme ? scheme + " " + secret : secret);
                break;
        }

        return request;
    }

    public DeliveryResult Read(SmsSettings settings, int status, string body)
    {
        var outcome = RetryPolicy.Classify(status);
        if (outcome != DeliveryOutcome.Sent)
        {
            return new DeliveryResult(outcome, null, SmsChannel.Http(status));
        }

        if (settings.SuccessPath is { Length: > 0 } path)
        {
            var value = SmsProviders.Value(body, path);
            var good = settings.SuccessValues is { Count: > 0 } values ? value is not null && values.Contains(value, StringComparer.OrdinalIgnoreCase) : value is not (null or "" or "false");
            if (!good)
            {
                return DeliveryResult.Transient("not accepted by the provider");
            }
        }

        return DeliveryResult.Sent(settings.IdPath is { Length: > 0 } id ? SmsProviders.Value(body, id) : null);
    }

    public SmsReport? Report(string url, Guid message, string body, string? signature, ReadOnlySpan<byte> secret, DateTimeOffset now)
    {
        if (!WebhookSignature.Verify(secret, body, signature, now, DeliveryReports.Tolerance))
        {
            return null;
        }

        var fields = SmsProviders.Fields(body);
        return new SmsReport(Guid.TryParse(fields.GetValueOrDefault("messageId"), out var id) ? id : Guid.Empty,
            fields.GetValueOrDefault("status") switch { "delivered" => true, "failed" => false, _ => null }, SmsChannel.Code("provider", fields.GetValueOrDefault("error")));
    }
}
