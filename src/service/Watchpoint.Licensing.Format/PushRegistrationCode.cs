using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Format;

/// <summary>
/// What the licensing portal says to the push relay about one installation (spec PSH §3.1). The administrator of the site carries it over, so it
/// names the key of the installation: nobody else can use it.
/// </summary>
/// <param name="LicenceId">The licence that the installation has.</param>
/// <param name="InstallationId">The installation.</param>
/// <param name="PublicKey">The raw Ed25519 key with which the installation signs.</param>
/// <param name="IssuedAt">When the portal made the code, to the second.</param>
/// <param name="ExpiresAt">From when on it is good for nothing, to the second.</param>
public sealed record PushRegistration(string LicenceId, string InstallationId, byte[] PublicKey, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

/// <summary>The text of a registration code: <c>WPPUSH1.</c>, the fields and the signature, both in base64url.</summary>
public static class PushRegistrationCode
{
    /// <summary>The longest text that is read.</summary>
    public const int MaxLength = 2048;

    private const string Prefix = "WPPUSH1.";
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>Makes a code.</summary>
    /// <param name="registration">What it says.</param>
    /// <param name="keyId">The id under which the relay knows the key.</param>
    /// <param name="rawPrivateKey">The portal's raw private key for registrations.</param>
    /// <returns>The code.</returns>
    public static string Sign(PushRegistration registration, string keyId, ReadOnlySpan<byte> rawPrivateKey)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var fields = new JsonObject
        {
            ["keyId"] = keyId,
            ["licenceId"] = registration.LicenceId,
            ["installationId"] = registration.InstallationId,
            ["publicKey"] = Convert.ToBase64String(registration.PublicKey),
            ["issuedAt"] = Text(registration.IssuedAt),
            ["expiresAt"] = Text(registration.ExpiresAt),
        };
        var payload = Prefix + Base64Url.EncodeToString(CanonicalJson.CanonicalizeToUtf8(JsonSerializer.SerializeToElement(fields)));
        return $"{payload}.{Base64Url.EncodeToString(Signatures.Sign(Encoding.ASCII.GetBytes(payload), rawPrivateKey))}";
    }

    /// <summary>Reads a code and checks its signature. Whether its time is over is for the caller, who has the clock.</summary>
    /// <param name="code">The text, as somebody pasted it.</param>
    /// <param name="keys">The public keys of the portal by their ids.</param>
    /// <returns>What it says, or a refusal.</returns>
    public static Result<PushRegistration> Verify(string code, IReadOnlyDictionary<string, byte[]> keys)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(keys);
        var text = code.Trim();
        var end = text.LastIndexOf('.');
        if (text.Length > MaxLength || end <= Prefix.Length || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return Refused();
        }

        try
        {
            using var parsed = JsonDocument.Parse(Base64Url.DecodeFromChars(text.AsSpan(Prefix.Length, end - Prefix.Length)), new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 2 });
            var root = parsed.RootElement;
            return keys.TryGetValue(Field(root, "keyId"), out var key)
                && Signatures.Verify(Encoding.ASCII.GetBytes(text[..end]), Base64Url.DecodeFromChars(text.AsSpan(end + 1)), key)
                    ? new PushRegistration(Field(root, "licenceId"), Field(root, "installationId"), Convert.FromBase64String(Field(root, "publicKey")), Time(root, "issuedAt"), Time(root, "expiresAt"))
                    : Refused();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return Refused();
        }
    }

    private static string Text(DateTimeOffset time) => time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(JsonElement root, string name) => DateTimeOffset.ParseExact(Field(root, name), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string Field(JsonElement root, string name) => root.GetProperty(name).GetString() ?? throw new JsonException(name);

    private static Error Refused() => Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature);
}
