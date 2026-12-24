using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Xml;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integration.Mqtt;

/// <summary>
/// Reads the connection's settings (C-MQTT §4). The API checks only the types of the top-level fields, so everything inside
/// <c>tls</c>, <c>auth</c> and <c>availability</c> is checked here. Values that are not given take the schema's defaults.
/// </summary>
internal static class MqttSettingsParser
{
    public const string PlainNotAllowedCode = "mqtt.settings.plain_not_allowed";
    private const int DefaultPort = 1883;
    private const int DefaultTlsPort = 8883;
    private const int PinLength = 64;

    private static readonly string[] _protocols = ["5.0", "3.1.1", "3.1"];
    private static readonly string[] _modes = ["system", "customCa", "pin"];

    public static Result<MqttSettings> Parse(JsonElement settings)
    {
        var errors = new List<FieldError>();
        var host = Text(settings, "host", "/host", errors);
        if (string.IsNullOrWhiteSpace(host))
        {
            errors.Add(CommonErrors.RequiredAt("/host"));
        }

        if (!settings.TryGetProperty("mappings", out var mappings) || mappings.ValueKind != JsonValueKind.Array || mappings.GetArrayLength() == 0)
        {
            errors.Add(CommonErrors.RequiredAt("/mappings"));
        }

        var protocol = Text(settings, "protocolVersion", "/protocolVersion", errors) ?? "5.0";
        if (!_protocols.Contains(protocol, StringComparer.Ordinal))
        {
            errors.Add(CommonErrors.NotAllowedAt("/protocolVersion", _protocols));
        }

        var allowPlain = Flag(settings, "allowPlain", "/allowPlain", false, errors);
        var port = Number(settings, "port", "/port", 1, 65535, errors);
        var tls = ParseTls(settings, errors);
        if (!tls.Enabled && !allowPlain)
        {
            errors.Add(FieldError.Create("/allowPlain", ErrorCode.FromTrusted(PlainNotAllowedCode)));
        }

        var clientId = Text(settings, "clientId", "/clientId", errors);
        if (clientId is { Length: > 64 })
        {
            errors.Add(CommonErrors.TooLongAt("/clientId", 64));
        }

        var cleanSession = Flag(settings, "cleanSession", "/cleanSession", false, errors);
        var keepAlive = Duration(settings, "keepAlive", "/keepAlive", TimeSpan.Zero, TimeSpan.FromSeconds(ushort.MaxValue), errors);
        var auth = ParseAuth(settings, errors);
        var availability = ParseAvailability(settings, errors);
        var maxMessages = Number(settings, "maxMessagesPerSecond", "/maxMessagesPerSecond", 1, int.MaxValue / 3, errors);
        var maxDevices = Number(settings, "maxDevices", "/maxDevices", 1, 50_000, errors);
        var maxPacketBytes = Number(settings, "maxPacketBytes", "/maxPacketBytes", 1024, 268_435_455, errors);
        var maxQueued = Number(settings, "maxQueuedMessages", "/maxQueuedMessages", 1, 1_000_000, errors);
        var staleAfter = Duration(settings, "staleAfter", "/staleAfter", TimeSpan.FromSeconds(1), TimeSpan.FromDays(365), errors);
        var offlineAfter = Duration(settings, "deviceOfflineAfter", "/deviceOfflineAfter", TimeSpan.FromSeconds(1), TimeSpan.FromDays(365), errors);

        if (errors.Count > 0)
        {
            return Result.Failure<MqttSettings>(CommonErrors.ValidationFailed(errors));
        }

        return Result.Success(new MqttSettings
        {
            Host = host!,
            Port = port ?? (tls.Enabled ? DefaultTlsPort : DefaultPort),
            ProtocolVersion = protocol,
            AllowPlain = allowPlain,
            Tls = tls,
            ClientId = string.IsNullOrEmpty(clientId) ? null : clientId,
            CleanSession = cleanSession,
            KeepAlive = keepAlive ?? TimeSpan.FromSeconds(30),
            Auth = auth,
            Availability = availability,
            MaxMessagesPerSecond = maxMessages ?? 5000,
            MaxDevices = maxDevices ?? 10_000,
            MaxPacketBytes = maxPacketBytes ?? (1024 * 1024),
            MaxQueuedMessages = maxQueued ?? 20_000,
            StaleAfter = staleAfter,
            DeviceOfflineAfter = offlineAfter,
        });
    }

    /// <summary>TLS is on unless <c>tls.enabled</c> is <c>false</c>; without it, <c>allowPlain</c> is needed too.</summary>
    private static MqttTlsSettings ParseTls(JsonElement settings, List<FieldError> errors)
    {
        if (!Object(settings, "tls", "/tls", ["enabled", "mode", "customCaCertificate", "pinnedCertificateThumbprint"], errors, out var tls))
        {
            return new MqttTlsSettings { Enabled = true };
        }

        var enabled = Flag(tls, "enabled", "/tls/enabled", true, errors);
        var mode = Text(tls, "mode", "/tls/mode", errors) ?? "system";
        var ca = Text(tls, "customCaCertificate", "/tls/customCaCertificate", errors);
        var pin = Text(tls, "pinnedCertificateThumbprint", "/tls/pinnedCertificateThumbprint", errors)?
            .Replace(":", "", StringComparison.Ordinal).Trim();
        if (!_modes.Contains(mode, StringComparer.Ordinal))
        {
            errors.Add(CommonErrors.NotAllowedAt("/tls/mode", _modes));
        }
        else if (enabled && mode == "customCa" && !IsCertificateBundle(ca))
        {
            errors.Add(string.IsNullOrWhiteSpace(ca)
                ? CommonErrors.RequiredAt("/tls/customCaCertificate")
                : CommonErrors.InvalidFormatAt("/tls/customCaCertificate", "PEM certificates"));
        }
        else if (enabled && mode == "pin" && (pin is not { Length: PinLength } || !pin.All(char.IsAsciiHexDigit)))
        {
            errors.Add(string.IsNullOrEmpty(pin)
                ? CommonErrors.RequiredAt("/tls/pinnedCertificateThumbprint")
                : CommonErrors.InvalidFormatAt("/tls/pinnedCertificateThumbprint", "SHA-256 fingerprint (64 hexadecimal digits)"));
        }

        return new MqttTlsSettings
        {
            Enabled = enabled,
            Mode = mode,
            CustomCaCertificate = string.IsNullOrWhiteSpace(ca) ? null : ca,
            PinnedCertificateThumbprint = string.IsNullOrEmpty(pin) ? null : pin,
        };
    }

    private static bool IsCertificateBundle(string? pem)
    {
        // A private key is a secret: it has no place in the settings.
        if (string.IsNullOrWhiteSpace(pem) || pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            return false;
        }

        var certificates = new X509Certificate2Collection();
        try
        {
            certificates.ImportFromPem(pem);
        }
        catch (CryptographicException)
        {
            return false;
        }

        return certificates.Count > 0;
    }

    private static MqttAuthSettings ParseAuth(JsonElement settings, List<FieldError> errors)
    {
        if (!Object(settings, "auth", "/auth", ["username", "clientCertificate"], errors, out var auth))
        {
            return new MqttAuthSettings();
        }

        var userName = Text(auth, "username", "/auth/username", errors);
        return new MqttAuthSettings
        {
            Username = string.IsNullOrEmpty(userName) ? null : userName,
            ClientCertificate = Flag(auth, "clientCertificate", "/auth/clientCertificate", false, errors),
        };
    }

    private static MqttAvailabilitySettings? ParseAvailability(JsonElement settings, List<FieldError> errors)
    {
        if (!Object(settings, "availability", "/availability", ["topic", "onlinePayload", "offlinePayload"], errors, out var availability)
            || !availability.EnumerateObject().Any())
        {
            return null;
        }

        var topic = Text(availability, "topic", "/availability/topic", errors);
        var online = Text(availability, "onlinePayload", "/availability/onlinePayload", errors);
        var offline = Text(availability, "offlinePayload", "/availability/offlinePayload", errors);
        if (string.IsNullOrWhiteSpace(topic))
        {
            errors.Add(CommonErrors.RequiredAt("/availability/topic"));
        }

        if (string.IsNullOrEmpty(online))
        {
            errors.Add(CommonErrors.RequiredAt("/availability/onlinePayload"));
        }

        if (string.IsNullOrEmpty(offline))
        {
            errors.Add(CommonErrors.RequiredAt("/availability/offlinePayload"));
        }

        return new MqttAvailabilitySettings { Topic = topic ?? "", OnlinePayload = online ?? "", OfflinePayload = offline ?? "" };
    }

    private static bool Present(JsonElement o, string name, out JsonElement value) =>
        o.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    /// <summary>A nested object with the given members only, so that nothing else (a password, say) is stored in it.</summary>
    private static bool Object(JsonElement o, string name, string path, string[] members, List<FieldError> errors, out JsonElement value)
    {
        if (!Present(o, name, out value))
        {
            return false;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "object"));
            return false;
        }

        errors.AddRange(value.EnumerateObject()
            .Where(member => !members.Contains(member.Name, StringComparer.Ordinal))
            .Select(member => CommonErrors.NotAllowedAt(path + "/" + member.Name, members)));
        return true;
    }

    private static string? Text(JsonElement o, string name, string path, List<FieldError> errors)
    {
        if (!Present(o, name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        errors.Add(CommonErrors.InvalidFormatAt(path, "string"));
        return null;
    }

    private static bool Flag(JsonElement o, string name, string path, bool fallback, List<FieldError> errors)
    {
        if (!Present(o, name, out var value))
        {
            return fallback;
        }

        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        errors.Add(CommonErrors.InvalidFormatAt(path, "boolean"));
        return fallback;
    }

    private static int? Number(JsonElement o, string name, string path, int min, int max, List<FieldError> errors)
    {
        if (!Present(o, name, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "integer"));
            return null;
        }

        if (number < min || number > max)
        {
            errors.Add(CommonErrors.OutOfRangeAt(path, min, max));
            return null;
        }

        return number;
    }

    private static TimeSpan? Duration(JsonElement o, string name, string path, TimeSpan min, TimeSpan max, List<FieldError> errors)
    {
        var text = Text(o, name, path, errors);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        TimeSpan value;
        try
        {
            value = XmlConvert.ToTimeSpan(text);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "ISO 8601 duration"));
            return null;
        }

        if (value < min || value > max)
        {
            errors.Add(FieldError.Create(path, CommonErrorCodes.ValueOutOfRange, ("min", XmlConvert.ToString(min)), ("max", XmlConvert.ToString(max))));
            return null;
        }

        return value;
    }
}
