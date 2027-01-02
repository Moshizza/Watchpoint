using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Format;

/// <summary>What the portal answers to a check-in (spec LIC §9): the question again, and what it says to it.</summary>
/// <param name="InstallationId">The installation that asked.</param>
/// <param name="LicenceId">The licence it asked for.</param>
/// <param name="Version">The version it asked for.</param>
/// <param name="SentAt">When it asked, as it wrote it.</param>
/// <param name="Nonce">The number it made for this one question.</param>
/// <param name="Licence">A newer licence, or <see langword="null"/>.</param>
/// <param name="Revoked">Whether the licence was revoked.</param>
/// <param name="Duplicate">Whether somebody decided that the licence is used twice.</param>
public sealed record CheckInAnswer(string InstallationId, string LicenceId, int Version, string SentAt, string Nonce, string? Licence, bool Revoked, bool Duplicate);

/// <summary>
/// The signed answer: its fields with <c>format</c> and <c>keyId</c>, and the signature over their canonical JSON. The keys are not
/// those of licences (<see cref="EmbeddedKeys.AnswerKeys"/>).
/// </summary>
public static class CheckInAnswerDocument
{
    /// <summary>The <c>format</c> of an answer.</summary>
    public const string Format = "watchpoint-check-in-answer/1";

    /// <summary>How <c>sentAt</c> is written.</summary>
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>Signs an answer.</summary>
    /// <param name="answer">The answer.</param>
    /// <param name="keyId">The key id.</param>
    /// <param name="rawPrivateKey">The raw private key.</param>
    /// <returns>The text that is sent.</returns>
    public static string Sign(CheckInAnswer answer, string keyId, ReadOnlySpan<byte> rawPrivateKey)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var body = new JsonObject
        {
            ["format"] = Format,
            ["keyId"] = keyId,
            ["installationId"] = answer.InstallationId,
            ["licenceId"] = answer.LicenceId,
            ["version"] = answer.Version,
            ["sentAt"] = answer.SentAt,
            ["nonce"] = answer.Nonce,
            ["licence"] = answer.Licence,
            ["revoked"] = answer.Revoked,
            ["duplicate"] = answer.Duplicate,
        };
        body["signature"] = Convert.ToBase64String(Signatures.Sign(Bytes(body), rawPrivateKey));
        return body.ToJsonString();
    }

    /// <summary>Reads an answer and checks its signature with the keys of this build.</summary>
    /// <param name="body">The text.</param>
    /// <returns>The answer, or a refusal.</returns>
    public static Result<CheckInAnswer> Verify(string body) => Verify(body, TrustedKeys.EmbeddedAnswers);

    internal static Result<CheckInAnswer> Verify(string body, TrustedKeys keys)
    {
        try
        {
            using var parsed = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            return Verify(parsed.RootElement, keys);
        }
        catch (JsonException)
        {
            return Refused();
        }
    }

    internal static Result<CheckInAnswer> Verify(JsonElement root, TrustedKeys keys)
    {
        try
        {
            if (root.GetProperty("format").GetString() != Format)
            {
                return Refused();
            }

            var answer = new CheckInAnswer(Text(root, "installationId"), Text(root, "licenceId"), root.GetProperty("version").GetInt32(), Text(root, "sentAt"), Text(root, "nonce"),
                root.GetProperty("licence").GetString(), root.GetProperty("revoked").GetBoolean(), root.GetProperty("duplicate").GetBoolean());
            var sentAt = DateTimeOffset.ParseExact(answer.SentAt, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            var signature = Convert.FromBase64String(Text(root, "signature"));
            var signed = JsonObject.Create(root)!;
            signed.Remove("signature");
            return keys.Find(Text(root, "keyId"), sentAt) is { } key && Signatures.Verify(Bytes(signed), signature, key.PublicKey) ? answer : Refused();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return Refused();
        }
    }

    private static byte[] Bytes(JsonObject body) => CanonicalJson.CanonicalizeToUtf8(JsonSerializer.SerializeToElement(body));

    private static string Text(JsonElement root, string name) => root.GetProperty(name).GetString() ?? throw new JsonException(name);

    private static Error Refused() => Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature);
}
