using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Templates;

namespace Watchpoint.Notifications.Internal.Channels.Sms;

/// <summary>
/// Vonage, SMS API. It answers 200 also when it refuses a message: the code of each part says so. The signature of a report does not cover its
/// address, so the message id is read from <c>client-ref</c>, which is signed. Only HMAC-SHA-256 and -512: the MD5 of old accounts is refused.
/// </summary>
internal sealed class VonageSmsProvider : ISmsProvider
{
    private const string Service = "https://rest.nexmo.com";

    public HttpRequestMessage Request(SmsSettings settings, SmsOrder order, string? secret)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("api_key", settings.Account ?? string.Empty),
            new("api_secret", secret ?? string.Empty),
            new("from", settings.From ?? string.Empty),
            new("to", SmsProviders.Digits(order.To)),
            new("text", order.Text),
            new("client-ref", order.Id.ToString()),
        };
        if (SmsSegments.Of(order.Text).Encoding == "ucs2")
        {
            form.Add(new("type", "unicode"));
        }

        if (order.Callback is { } callback)
        {
            form.Add(new("status-report-req", "1"));
            form.Add(new("callback", callback));
        }

        return new HttpRequestMessage(HttpMethod.Post, (settings.Url ?? Service).TrimEnd('/') + "/sms/json") { Content = new FormUrlEncodedContent(form) };
    }

    public DeliveryResult Read(SmsSettings settings, int status, string body)
    {
        var outcome = RetryPolicy.Classify(status);
        if (outcome != DeliveryOutcome.Sent)
        {
            return new DeliveryResult(outcome, null, SmsChannel.Http(status));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            string? first = null;
            var parts = 0;
            foreach (var part in document.RootElement.GetProperty("messages").EnumerateArray())
            {
                parts++;
                var code = part.GetProperty("status").ToString();
                if (code != "0")
                {
                    var error = SmsChannel.Code("vonage", code) ?? "vonage";
                    return code is "1" or "5" ? DeliveryResult.Transient(error) : DeliveryResult.Permanent(error);
                }

                first ??= part.TryGetProperty("message-id", out var id) ? id.ToString() : null;
            }

            return parts > 0 ? DeliveryResult.Sent(first) : DeliveryResult.Transient("unreadable answer");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return DeliveryResult.Transient("unreadable answer");
        }
    }

    public SmsReport? Report(string url, Guid message, string body, string? signature, ReadOnlySpan<byte> secret, DateTimeOffset now)
    {
        var fields = SmsProviders.Fields(body);
        var signed = new StringBuilder();
        foreach (var (name, value) in fields.Where(f => f.Key != "sig").OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            signed.Append('&').Append(name).Append('=').Append(value.Replace('&', '_').Replace('=', '_'));
        }

        byte[] given;
        try
        {
            given = Convert.FromHexString(fields.GetValueOrDefault("sig") ?? string.Empty);
        }
        catch (FormatException)
        {
            return null;
        }

        var text = Encoding.UTF8.GetBytes(signed.ToString());
        var expected = given.Length switch
        {
            32 => HMACSHA256.HashData(secret, text),
            64 => HMACSHA512.HashData(secret, text),
            _ => null,
        };
        if (expected is null || !CryptographicOperations.FixedTimeEquals(given, expected))
        {
            return null;
        }

        return new SmsReport(Guid.TryParse(fields.GetValueOrDefault("client-ref"), out var id) ? id : Guid.Empty, fields.GetValueOrDefault("status") switch
        {
            "delivered" => true,
            "failed" or "rejected" or "expired" => false,
            _ => null,
        }, SmsChannel.Code("vonage", fields.GetValueOrDefault("err-code")));
    }
}
