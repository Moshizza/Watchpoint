using System.Text.Json;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Format;

/// <summary>Error codes a <see cref="LicenceDocument"/> parse/verify can return (spec LIC §12).</summary>
public static class LicenceFormatErrors
{
    /// <summary>The <c>format</c> field is missing, not <c>watchpoint-licence/&lt;n&gt;</c>, or major version &gt; 1.</summary>
    public const string FormatUnsupported = "licensing.licence.format_unsupported";

    /// <summary>The signature's <c>keyId</c> is not a key this build trusts, or not valid at <c>issuedAt</c>.</summary>
    public const string UnknownKey = "licensing.licence.unknown_key";

    /// <summary>The signature does not verify over the canonical payload, or the document is otherwise malformed.</summary>
    public const string InvalidSignature = "licensing.licence.invalid_signature";

    /// <summary>This build has no release key, so no licence can verify.</summary>
    public const string NoReleaseKey = "licensing.licence.no_release_key";
}

/// <summary>Customer reference (spec LIC §4); no personal data, only the portal account identifiers.</summary>
/// <param name="Id">The customer id.</param>
/// <param name="Name">The customer display name.</param>
public sealed record CustomerInfo(string Id, string Name);

/// <summary>Partner reference (spec LIC §4).</summary>
/// <param name="Id">The partner id.</param>
/// <param name="Name">The partner display name.</param>
public sealed record PartnerInfo(string Id, string Name);

/// <summary>Site reference (spec LIC §4).</summary>
/// <param name="Name">The site name.</param>
/// <param name="InstallationId">The installation id; for <see cref="LicenceType.OnlineValidated"/>, matched instead of footprints (spec LIC §7.3).</param>
public sealed record SiteInfo(string Name, string InstallationId);

/// <summary>How a licence's nodes are validated (spec LIC §4).</summary>
public enum LicenceType
{
    /// <summary>Validated by matching each node's hardware footprint.</summary>
    HardwareBound,

    /// <summary>Validated by installation id and periodic online check-in (spec LIC §9).</summary>
    OnlineValidated,
}

/// <summary>The commercial model of a licence (spec LIC §4).</summary>
public enum LicenceModelKind
{
    /// <summary>No expiry; <see cref="LicenceModel.SupportUntil"/> still limits which versions may run (spec LIC §7.4).</summary>
    Perpetual,

    /// <summary>Expires at <see cref="LicenceModel.TermEnd"/>.</summary>
    Subscription,

    /// <summary>A time-limited trial.</summary>
    Trial,

    /// <summary>A time-limited demonstration licence.</summary>
    Demo,

    /// <summary>Not for resale.</summary>
    Nfr,

    /// <summary>A developer licence, expiring at <see cref="LicenceModel.ExpiresAt"/>.</summary>
    Developer,
}

/// <summary>
/// The licence's commercial model (spec LIC §4). Only the field matching <see cref="Kind"/> is meaningful:
/// <see cref="SupportUntil"/> for <see cref="LicenceModelKind.Perpetual"/>, <see cref="TermEnd"/> for
/// <see cref="LicenceModelKind.Subscription"/>, <see cref="ExpiresAt"/> for the time-limited kinds.
/// </summary>
/// <param name="Kind">The model kind.</param>
/// <param name="SupportUntil">Perpetual: last supported version release date.</param>
/// <param name="TermEnd">Subscription: the term's end date.</param>
/// <param name="ExpiresAt">Trial/demo/developer: the expiry date.</param>
public sealed record LicenceModel(LicenceModelKind Kind, DateOnly? SupportUntil = null, DateTimeOffset? TermEnd = null, DateTimeOffset? ExpiresAt = null);

/// <summary>Numeric quotas of a licence (spec LIC §4, §6); a <see langword="null"/> quota is unlimited.</summary>
/// <param name="DeviceUnits">Device unit quota.</param>
/// <param name="DesktopSeats">Concurrent desktop session quota.</param>
/// <param name="WebSeats">Concurrent web session quota.</param>
/// <param name="MobileUsers">Distinct mobile named-user quota.</param>
/// <param name="Nodes">Cluster member quota.</param>
/// <param name="RemoteHosts">Paired remote host quota.</param>
public sealed record LicenceQuotas(
    decimal? DeviceUnits = null,
    int? DesktopSeats = null,
    int? WebSeats = null,
    int? MobileUsers = null,
    int? Nodes = null,
    int? RemoteHosts = null);

/// <summary>Licence constraints (spec LIC §4).</summary>
/// <param name="MaxVersion">The highest Watchpoint version allowed to run, or <see langword="null"/> for no limit.</param>
/// <param name="Countries">The countries the licence is restricted to, or <see langword="null"/> for no restriction.</param>
public sealed record LicenceConstraints(string? MaxVersion = null, IReadOnlyList<string>? Countries = null);

/// <summary>The licence payload (spec LIC §4): everything the signature covers.</summary>
/// <param name="LicenceId">The licence id, e.g. <c>LIC-2026-000123</c>.</param>
/// <param name="Version">Incremented on every re-issue (modification, renewal).</param>
/// <param name="IssuedAt">When this version was issued; also used to pick the signing key's validity period.</param>
/// <param name="Customer">The customer reference.</param>
/// <param name="Partner">The partner reference, when sold through a partner.</param>
/// <param name="Site">The site reference.</param>
/// <param name="Type">How nodes are validated.</param>
/// <param name="Nodes">The licensed nodes and their footprints (one before M9).</param>
/// <param name="Model">The commercial model.</param>
/// <param name="Edition">The edition name (defaults looked up in <see cref="Editions"/>).</param>
/// <param name="Quotas">Explicit quotas; override the edition defaults where set.</param>
/// <param name="Features">Feature and option keys included (<c>int.*</c>, <c>opt.*</c>).</param>
/// <param name="Constraints">Additional constraints.</param>
public sealed record LicencePayload(
    string LicenceId,
    int Version,
    DateTimeOffset IssuedAt,
    CustomerInfo Customer,
    PartnerInfo? Partner,
    SiteInfo Site,
    LicenceType Type,
    IReadOnlyList<NodeFootprint> Nodes,
    LicenceModel Model,
    string Edition,
    LicenceQuotas Quotas,
    IReadOnlyList<string> Features,
    LicenceConstraints Constraints);

/// <summary>The signature block of a <see cref="LicenceDocument"/> (spec LIC §4).</summary>
/// <param name="Alg">The signature algorithm; only <c>Ed25519</c> is supported.</param>
/// <param name="KeyId">The id of the signing key (see <see cref="EmbeddedKeys"/>).</param>
/// <param name="Value">The base64-encoded signature bytes, over the canonical JSON of the payload.</param>
public sealed record LicenceSignature(string Alg, string KeyId, string Value);

/// <summary>
/// A parsed and signature-verified <c>.wplic</c> licence document (spec LIC §4). Construct only through
/// <see cref="Parse(string)"/>: a <see cref="LicenceDocument"/> instance always carries a verified signature.
/// </summary>
public sealed class LicenceDocument
{
    private const string FormatPrefix = "watchpoint-licence/";
    private const int SupportedMajorVersion = 1;

    private LicenceDocument(string format, LicencePayload payload, LicenceSignature signature)
    {
        Format = format;
        Payload = payload;
        Signature = signature;
    }

    /// <summary>Gets the format string, e.g. <c>watchpoint-licence/1</c>.</summary>
    public string Format { get; }

    /// <summary>Gets the parsed payload (unknown fields ignored).</summary>
    public LicencePayload Payload { get; }

    /// <summary>Gets the signature block.</summary>
    public LicenceSignature Signature { get; }

    /// <summary>
    /// Parses and verifies a <c>.wplic</c> document: checks the <c>format</c> major version, looks up the signing
    /// key (trusted and valid at <c>payload.issuedAt</c>), and verifies the Ed25519 signature over the canonical
    /// JSON (RFC 8785) of the payload. Unknown payload fields are ignored.
    /// </summary>
    /// <param name="json">The UTF-8 JSON text of the <c>.wplic</c> file.</param>
    /// <returns>The verified document, or an error (<see cref="LicenceFormatErrors"/>).</returns>
    public static Result<LicenceDocument> Parse(string json) => Parse(json, TrustedKeys.Embedded);

    internal static Result<LicenceDocument> Parse(string json, TrustedKeys keys)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature, ("reason", "malformed_json"));
        }

        using (document)
        {
            var root = document.RootElement;
            if (!root.TryGetProperty("format", out var formatElement) || formatElement.ValueKind != JsonValueKind.String)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.FormatUnsupported, ("format", null));
            }

            var format = formatElement.GetString()!;
            if (!format.StartsWith(FormatPrefix, StringComparison.Ordinal)
                || !int.TryParse(format.AsSpan(FormatPrefix.Length), out var major)
                || major > SupportedMajorVersion)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.FormatUnsupported, ("format", format));
            }

            if (!root.TryGetProperty("payload", out var payloadElement) || payloadElement.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("signature", out var signatureElement) || signatureElement.ValueKind != JsonValueKind.Object)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature, ("reason", "missing_section"));
            }

            LicenceSignature signature;
            LicencePayload payload;
            try
            {
                signature = new LicenceSignature(
                    signatureElement.GetProperty("alg").GetString()!,
                    signatureElement.GetProperty("keyId").GetString()!,
                    signatureElement.GetProperty("value").GetString()!);
                payload = ParsePayload(payloadElement);
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature, ("reason", "malformed_payload"));
            }

            if (!string.Equals(signature.Alg, "Ed25519", StringComparison.Ordinal))
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature, ("reason", "unsupported_algorithm"));
            }

            if (keys.IsEmpty)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.NoReleaseKey);
            }

            var key = keys.Find(signature.KeyId, payload.IssuedAt);
            if (key is null)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.UnknownKey, ("keyId", signature.KeyId));
            }

            byte[] signatureBytes;
            try
            {
                signatureBytes = Convert.FromBase64String(signature.Value);
            }
            catch (FormatException)
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature, ("reason", "malformed_signature"));
            }

            var canonicalPayload = CanonicalJson.CanonicalizeToUtf8(payloadElement);
            if (!Signatures.Verify(canonicalPayload, signatureBytes, key.PublicKey))
            {
                return Error.Create(ErrorKind.Validation, LicenceFormatErrors.InvalidSignature, ("reason", "mismatch"));
            }

            return new LicenceDocument(format, payload, signature);
        }
    }

    private static LicencePayload ParsePayload(JsonElement payload)
    {
        var customerElement = payload.GetProperty("customer");
        var customer = new CustomerInfo(customerElement.GetProperty("id").GetString()!, customerElement.GetProperty("name").GetString()!);

        PartnerInfo? partner = null;
        if (payload.TryGetProperty("partner", out var partnerElement) && partnerElement.ValueKind == JsonValueKind.Object)
        {
            partner = new PartnerInfo(partnerElement.GetProperty("id").GetString()!, partnerElement.GetProperty("name").GetString()!);
        }

        var siteElement = payload.GetProperty("site");
        var site = new SiteInfo(siteElement.GetProperty("name").GetString()!, siteElement.GetProperty("installationId").GetString()!);

        var type = payload.GetProperty("type").GetString() switch
        {
            "hardwareBound" => LicenceType.HardwareBound,
            "onlineValidated" => LicenceType.OnlineValidated,
            var other => throw new FormatException($"Unknown licence type '{other}'."),
        };

        var nodes = payload.GetProperty("nodes").EnumerateArray().Select(ParseNode).ToList();
        var model = ParseModel(payload.GetProperty("model"));
        var edition = payload.GetProperty("edition").GetString()!;
        var quotas = payload.TryGetProperty("quotas", out var quotasElement) ? ParseQuotas(quotasElement) : new LicenceQuotas();
        var features = payload.TryGetProperty("features", out var featuresElement) && featuresElement.ValueKind == JsonValueKind.Array
            ? featuresElement.EnumerateArray().Select(e => e.GetString()!).ToList()
            : [];
        var constraints = payload.TryGetProperty("constraints", out var constraintsElement) ? ParseConstraints(constraintsElement) : new LicenceConstraints();

        return new LicencePayload(
            payload.GetProperty("licenceId").GetString()!,
            payload.GetProperty("version").GetInt32(),
            payload.GetProperty("issuedAt").GetDateTimeOffset(),
            customer, partner, site, type, nodes, model, edition, quotas, features, constraints);
    }

    private static NodeFootprint ParseNode(JsonElement node)
    {
        var footprintElement = node.GetProperty("footprint");
        var v = footprintElement.GetProperty("v").GetInt32();
        var componentsElement = footprintElement.GetProperty("components");
        var components = componentsElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.GetString());
        return new NodeFootprint(node.GetProperty("nodeId").GetString()!, new Footprint(v, components));
    }

    private static LicenceModel ParseModel(JsonElement model)
    {
        var kind = model.GetProperty("kind").GetString() switch
        {
            "perpetual" => LicenceModelKind.Perpetual,
            "subscription" => LicenceModelKind.Subscription,
            "trial" => LicenceModelKind.Trial,
            "demo" => LicenceModelKind.Demo,
            "nfr" => LicenceModelKind.Nfr,
            "developer" => LicenceModelKind.Developer,
            var other => throw new FormatException($"Unknown licence model kind '{other}'."),
        };
        var supportUntil = model.TryGetProperty("supportUntil", out var supportElement) && supportElement.ValueKind == JsonValueKind.String
            ? DateOnly.Parse(supportElement.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            : (DateOnly?)null;
        var termEnd = model.TryGetProperty("termEnd", out var termElement) && termElement.ValueKind == JsonValueKind.String
            ? termElement.GetDateTimeOffset()
            : (DateTimeOffset?)null;
        var expiresAt = model.TryGetProperty("expiresAt", out var expiresElement) && expiresElement.ValueKind == JsonValueKind.String
            ? expiresElement.GetDateTimeOffset()
            : (DateTimeOffset?)null;
        return new LicenceModel(kind, supportUntil, termEnd, expiresAt);
    }

    private static LicenceQuotas ParseQuotas(JsonElement quotas) => new(
        quotas.TryGetProperty("deviceUnits", out var du) ? du.GetDecimal() : null,
        quotas.TryGetProperty("desktopSeats", out var ds) ? ds.GetInt32() : null,
        quotas.TryGetProperty("webSeats", out var ws) ? ws.GetInt32() : null,
        quotas.TryGetProperty("mobileUsers", out var mu) ? mu.GetInt32() : null,
        quotas.TryGetProperty("nodes", out var n) ? n.GetInt32() : null,
        quotas.TryGetProperty("remoteHosts", out var rh) ? rh.GetInt32() : null);

    private static LicenceConstraints ParseConstraints(JsonElement constraints) => new(
        constraints.TryGetProperty("maxVersion", out var mv) && mv.ValueKind == JsonValueKind.String ? mv.GetString() : null,
        constraints.TryGetProperty("countries", out var c) && c.ValueKind == JsonValueKind.Array
            ? c.EnumerateArray().Select(e => e.GetString()!).ToList()
            : null);
}
