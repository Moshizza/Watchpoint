using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Format;

/// <summary>What a request asks for (spec LIC §8).</summary>
public enum RequestKind
{
    /// <summary>A first licence for an order.</summary>
    Activation,

    /// <summary>A change of the current licence (more units, another package).</summary>
    Modification,

    /// <summary>The licence moves to other hardware.</summary>
    Rehost,

    /// <summary>A later term or support date.</summary>
    Renewal,
}

/// <summary>The site a request is about.</summary>
/// <param name="Name">The site name.</param>
/// <param name="InstallationId">The installation id.</param>
/// <param name="Timezone">The IANA time zone of the site.</param>
/// <param name="Country">The two-letter country code the user gave, or <see langword="null"/>.</param>
public sealed record RequestSite(string Name, string InstallationId, string Timezone, string? Country);

/// <summary>What the site uses: counts and feature keys, no names.</summary>
/// <param name="DeviceUnits">Device units.</param>
/// <param name="DesktopSeats">Desktop seats in use.</param>
/// <param name="WebSeats">Web seats in use.</param>
/// <param name="MobileUsers">Mobile users of the last 30 days.</param>
/// <param name="Nodes">Cluster nodes.</param>
/// <param name="RemoteHosts">Remote integration hosts; left out when the site did not know them yet.</param>
/// <param name="Features">Feature keys in use; left out when the site did not know them all yet.</param>
public sealed record RequestUsage(decimal DeviceUnits, int DesktopSeats, int WebSeats, int MobileUsers, int Nodes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RemoteHosts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Features = null);

/// <summary>
/// A licence request (spec LIC §8): exactly what leaves a site that asks for a licence. A field added here must be named
/// in the specification first.
/// </summary>
/// <param name="Format">Always <see cref="LicenceRequestFile.DocumentFormat"/>.</param>
/// <param name="RequestId">The id of the request.</param>
/// <param name="Kind">What is asked for.</param>
/// <param name="ActivationCode">The code of the order, if there is one.</param>
/// <param name="CurrentLicenceId">The licence the site has, if any.</param>
/// <param name="Site">The site.</param>
/// <param name="Nodes">The hashed footprint of every node.</param>
/// <param name="Usage">What the site uses.</param>
/// <param name="WatchpointVersion">The product version.</param>
/// <param name="CreatedAt">When the request was made.</param>
/// <param name="Message">Free text to the licensing team.</param>
public sealed record LicenceRequestDocument(string Format, Guid RequestId, RequestKind Kind, string? ActivationCode, string? CurrentLicenceId,
    RequestSite Site, IReadOnlyList<NodeFootprint> Nodes, RequestUsage Usage, string WatchpointVersion, DateTimeOffset CreatedAt, string? Message);

/// <summary>A request file that verified: the signed document and the key that signed it.</summary>
/// <param name="Document">The canonical JSON of the request.</param>
/// <param name="PublicKey">The installation's raw Ed25519 public key.</param>
public sealed record SignedLicenceRequest(string Document, IReadOnlyList<byte> PublicKey);

/// <summary>
/// The offline request file <c>.wprq</c> (spec LIC §8): <c>{ format, publicKey, request, signature }</c>, the signature
/// over the canonical JSON of <c>request</c>. The portal verifies it with <see cref="Verify"/>.
/// </summary>
public static class LicenceRequestFile
{
    /// <summary>The <c>format</c> of a request document.</summary>
    public const string DocumentFormat = "watchpoint-licence-request/1";

    /// <summary>The <c>format</c> of a request file.</summary>
    public const string FileFormat = "watchpoint-licence-request-file/1";

    /// <summary>The largest request file that is read.</summary>
    public const int MaxLength = 256 * 1024;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<RequestKind>(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The canonical JSON of a request: what is shown, stored, signed and sent, byte for byte.</summary>
    /// <param name="document">The request.</param>
    /// <returns>The text.</returns>
    public static string Canonical(LicenceRequestDocument document) =>
        CanonicalJson.Canonicalize(JsonSerializer.SerializeToElement(document, _json));

    /// <summary>Reads a text of <see cref="Canonical"/>.</summary>
    /// <param name="document">The text.</param>
    /// <returns>The request.</returns>
    public static LicenceRequestDocument Read(string document) =>
        JsonSerializer.Deserialize<LicenceRequestDocument>(document, _json) ?? throw new JsonException("No request.");

    /// <summary>Signs a canonical request and writes the file around it.</summary>
    /// <param name="document">The canonical text of <see cref="Canonical"/>.</param>
    /// <param name="rawPublicKey">The installation's public key.</param>
    /// <param name="rawPrivateKey">The installation's private key.</param>
    /// <returns>The file.</returns>
    public static string Write(string document, ReadOnlySpan<byte> rawPublicKey, ReadOnlySpan<byte> rawPrivateKey)
    {
        ArgumentNullException.ThrowIfNull(document);
        var signature = Signatures.Sign(Encoding.UTF8.GetBytes(document), rawPrivateKey);
        return $"{{\"format\":\"{FileFormat}\",\"publicKey\":\"{Convert.ToBase64String(rawPublicKey)}\",\"request\":{document}," +
            $"\"signature\":\"{Convert.ToBase64String(signature)}\"}}";
    }

    /// <summary>
    /// The body of a check-in (spec LIC §9): <paramref name="fields"/> with the installation's public key, signed over
    /// their canonical JSON.
    /// </summary>
    /// <param name="fields">The fields of the check-in.</param>
    /// <param name="rawPublicKey">The installation's public key.</param>
    /// <param name="rawPrivateKey">The installation's private key.</param>
    /// <returns>The body.</returns>
    public static string SignCheckIn(JsonElement fields, ReadOnlySpan<byte> rawPublicKey, ReadOnlySpan<byte> rawPrivateKey)
    {
        var body = System.Text.Json.Nodes.JsonObject.Create(fields)!;
        body["nodePublicKey"] = Convert.ToBase64String(rawPublicKey);
        var canonical = CanonicalJson.Canonicalize(JsonSerializer.SerializeToElement(body));
        body["signature"] = Convert.ToBase64String(Signatures.Sign(Encoding.UTF8.GetBytes(canonical), rawPrivateKey));
        return CanonicalJson.Canonicalize(JsonSerializer.SerializeToElement(body));
    }

    /// <summary>Reads the body of a check-in (<see cref="SignCheckIn"/>) and verifies its signature with the key it carries.</summary>
    /// <param name="body">The body.</param>
    /// <returns>The canonical JSON of the signed fields and the key, or a refusal.</returns>
    public static Result<SignedLicenceRequest> VerifyCheckIn(string body)
    {
        if (body is null || body.Length > MaxLength)
        {
            return Error.Create(ErrorKind.Validation, LicenceFormatErrors.TooLarge);
        }

        try
        {
            using var parsed = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
            var publicKey = Convert.FromBase64String(parsed.RootElement.GetProperty("nodePublicKey").GetString()!);
            var signature = Convert.FromBase64String(parsed.RootElement.GetProperty("signature").GetString()!);
            var fields = System.Text.Json.Nodes.JsonObject.Create(parsed.RootElement)!;
            fields.Remove("signature");
            var document = CanonicalJson.Canonicalize(JsonSerializer.SerializeToElement(fields));
            return Signatures.Verify(Encoding.UTF8.GetBytes(document), signature, publicKey)
                ? new SignedLicenceRequest(document, publicKey)
                : Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature);
        }
    }

    /// <summary>Reads a request file and verifies its signature with the key it carries.</summary>
    /// <param name="file">The file.</param>
    /// <returns>The request, or a refusal.</returns>
    public static Result<SignedLicenceRequest> Verify(string file)
    {
        if (file is null || file.Length > MaxLength)
        {
            return Error.Create(ErrorKind.Validation, LicenceFormatErrors.TooLarge);
        }

        try
        {
            using var parsed = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
            var root = parsed.RootElement;
            if (root.GetProperty("format").GetString() != FileFormat)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.FormatUnsupported);
            }

            var publicKey = Convert.FromBase64String(root.GetProperty("publicKey").GetString()!);
            var signature = Convert.FromBase64String(root.GetProperty("signature").GetString()!);
            var document = CanonicalJson.Canonicalize(root.GetProperty("request"));
            if (!Signatures.Verify(Encoding.UTF8.GetBytes(document), signature, publicKey))
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature);
            }

            return new SignedLicenceRequest(document, publicKey);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature);
        }
    }
}
