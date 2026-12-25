using System.Collections.Specialized;
using System.Text.Json;
using System.Web;
using Watchpoint.Notifications.Contracts.Channels;

namespace Watchpoint.Notifications.Internal.Channels.Sms;

/// <summary>A message for a provider.</summary>
/// <param name="Id">The message id.</param>
/// <param name="To">The number, E.164 with <c>+</c>.</param>
/// <param name="Text">The text.</param>
/// <param name="Callback">Where the provider reports the delivery; <see langword="null"/>: nowhere.</param>
internal sealed record SmsOrder(Guid Id, string To, string Text, string? Callback);

/// <summary>What a provider reports about a message.</summary>
/// <param name="MessageId">The message.</param>
/// <param name="Delivered"><see langword="true"/> delivered, <see langword="false"/> it will never be, <see langword="null"/> on its way.</param>
/// <param name="Error">The code of the failure. Never the provider's words: they repeat the number.</param>
internal sealed record SmsReport(Guid MessageId, bool? Delivered, string? Error);

/// <summary>An HTTP service that sends SMS (spec NOT §9.1). Without state.</summary>
internal interface ISmsProvider
{
    /// <summary>Makes the request that sends a message.</summary>
    HttpRequestMessage Request(SmsSettings settings, SmsOrder order, string? secret);

    /// <summary>Reads the answer. What it does not say for sure is not sent: twice rather than never.</summary>
    DeliveryResult Read(SmsSettings settings, int status, string body);

    /// <summary>Checks the signature of a delivery report and reads it; <see langword="null"/>: refused.</summary>
    /// <param name="url">The address the report was asked for at.</param>
    /// <param name="message">The message id in that address.</param>
    /// <param name="body">The body.</param>
    /// <param name="signature">The signature header.</param>
    /// <param name="secret">The signing secret.</param>
    /// <param name="now">The instant.</param>
    SmsReport? Report(string url, Guid message, string body, string? signature, ReadOnlySpan<byte> secret, DateTimeOffset now);
}

/// <summary>The providers by name, and what they share.</summary>
internal static class SmsProviders
{
    public const string Generic = "generic";
    public const string Twilio = "twilio";
    public const string Vonage = "vonage";

    /// <summary>Not an HTTP service: <see cref="Modem.GsmModemChannel"/>.</summary>
    public const string Modem = "modem";

    private static readonly GenericSmsProvider _generic = new();
    private static readonly TwilioSmsProvider _twilio = new();
    private static readonly VonageSmsProvider _vonage = new();

    public static ISmsProvider? Find(string? name) => name switch
    {
        Generic => _generic,
        Twilio => _twilio,
        Vonage => _vonage,
        _ => null,
    };

    /// <summary>The address a provider reports to. It is made from the settings, never from the request that comes in.</summary>
    public static string? Callback(SmsSettings settings, string instance, Guid message) => string.IsNullOrWhiteSpace(settings.CallbackUrl)
        ? null
        : $"{settings.CallbackUrl.TrimEnd('/')}/api/v1/notifications/callbacks/{settings.Provider}?instance={instance}&message={message}";

    /// <summary>The value at a path like <c>messages.0.status</c>.</summary>
    public static string? Value(string body, string path)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var current = document.RootElement;
            foreach (var part in path.Split('.'))
            {
                if (current.ValueKind == JsonValueKind.Array && int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) && index < current.GetArrayLength())
                {
                    current = current[index];
                }
                else if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
                {
                    return null;
                }
            }

            return Text(current);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The fields of a form or of a flat JSON object.</summary>
    public static Dictionary<string, string> Fields(string body)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    fields[property.Name] = Text(property.Value) ?? string.Empty;
                }
            }
            catch (JsonException)
            {
                fields.Clear();
            }

            return fields;
        }

        NameValueCollection form = HttpUtility.ParseQueryString(body);
        foreach (var key in form.AllKeys.OfType<string>())
        {
            fields[key] = form.GetValues(key)?[0] ?? string.Empty;
        }

        return fields;
    }

    public static string Digits(string number) => number.TrimStart('+');

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };
}
