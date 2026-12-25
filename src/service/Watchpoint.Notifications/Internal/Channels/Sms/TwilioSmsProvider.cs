using System.Security.Cryptography;
using System.Text;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Outbox;

namespace Watchpoint.Notifications.Internal.Channels.Sms;

/// <summary>Twilio, Messages API. The signature of a report covers its whole address, so the message id stands there.</summary>
internal sealed class TwilioSmsProvider : ISmsProvider
{
    public const string SignatureHeader = "X-Twilio-Signature";

    private const string Service = "https://api.twilio.com";

    public HttpRequestMessage Request(SmsSettings settings, SmsOrder order, string? secret)
    {
        var from = settings.From ?? string.Empty;
        var form = new List<KeyValuePair<string, string>>
        {
            new("To", order.To),
            new(from.StartsWith("MG", StringComparison.Ordinal) && from.Length == 34 ? "MessagingServiceSid" : "From", from),
            new("Body", order.Text),
        };
        if (order.Callback is { } callback)
        {
            form.Add(new("StatusCallback", callback));
        }

        var request = new HttpRequestMessage(HttpMethod.Post, (settings.Url ?? Service).TrimEnd('/') + "/2010-04-01/Accounts/" + Uri.EscapeDataString(settings.Account ?? string.Empty) + "/Messages.json")
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = SmsChannel.Basic(settings.Username ?? settings.Account, secret);
        return request;
    }

    public DeliveryResult Read(SmsSettings settings, int status, string body)
    {
        var outcome = RetryPolicy.Classify(status);
        if (outcome != DeliveryOutcome.Sent)
        {
            return new DeliveryResult(outcome, null, SmsChannel.Code("twilio", SmsProviders.Value(body, "code")) ?? SmsChannel.Http(status));
        }

        return SmsProviders.Value(body, "status") is "failed" or "undelivered"
            ? DeliveryResult.Permanent(SmsChannel.Code("twilio", SmsProviders.Value(body, "error_code")) ?? "twilio")
            : DeliveryResult.Sent(SmsProviders.Value(body, "sid"));
    }

    public SmsReport? Report(string url, Guid message, string body, string? signature, ReadOnlySpan<byte> secret, DateTimeOffset now)
    {
        var fields = SmsProviders.Fields(body);
        var signed = new StringBuilder(url);
        foreach (var (name, value) in fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            signed.Append(name).Append(value);
        }

#pragma warning disable CA5350 // Twilio signs with HMAC-SHA1; there is no other choice.
        var expected = HMACSHA1.HashData(secret, Encoding.UTF8.GetBytes(signed.ToString()));
#pragma warning restore CA5350
        Span<byte> given = stackalloc byte[64];
        if (signature is null || !Convert.TryFromBase64String(signature, given, out var length) || !CryptographicOperations.FixedTimeEquals(given[..length], expected))
        {
            return null;
        }

        return new SmsReport(message, (fields.GetValueOrDefault("MessageStatus") ?? fields.GetValueOrDefault("SmsStatus")) switch
        {
            "delivered" => true,
            "undelivered" or "failed" => false,
            _ => null,
        }, SmsChannel.Code("twilio", fields.GetValueOrDefault("ErrorCode")));
    }
}
