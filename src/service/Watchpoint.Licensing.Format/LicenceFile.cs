using System.Globalization;
using System.Text.Json;

namespace Watchpoint.Licensing.Format;

/// <summary>Writes licence documents (spec LIC §4). Only the licensing portal and its signer do that; the product reads with <see cref="LicenceDocument"/>.</summary>
public static class LicenceFile
{
    /// <summary>The value of <c>format</c>.</summary>
    public const string DocumentFormat = "watchpoint-licence/1";

    private static readonly JsonDocumentOptions _strict = new() { MaxDepth = 16, AllowDuplicateProperties = false };

    /// <summary>The text of a payload that is signed: canonical JSON (RFC 8785).</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The canonical text.</returns>
    public static string Canonical(LicencePayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var model = new Dictionary<string, object?> { ["kind"] = Name(payload.Model.Kind) };
        Add(model, "supportUntil", payload.Model.SupportUntil?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add(model, "termEnd", payload.Model.TermEnd is { } end ? Time(end) : null);
        Add(model, "expiresAt", payload.Model.ExpiresAt is { } expiry ? Time(expiry) : null);
        var quotas = new Dictionary<string, object?>();
        Add(quotas, "deviceUnits", payload.Quotas.DeviceUnits);
        Add(quotas, "desktopSeats", payload.Quotas.DesktopSeats);
        Add(quotas, "webSeats", payload.Quotas.WebSeats);
        Add(quotas, "mobileUsers", payload.Quotas.MobileUsers);
        Add(quotas, "nodes", payload.Quotas.Nodes);
        Add(quotas, "remoteHosts", payload.Quotas.RemoteHosts);
        var fields = new Dictionary<string, object?>
        {
            ["licenceId"] = payload.LicenceId,
            ["version"] = payload.Version,
            ["issuedAt"] = Time(payload.IssuedAt),
            ["customer"] = new { id = payload.Customer.Id, name = payload.Customer.Name },
            ["partner"] = payload.Partner is { } partner ? new { id = partner.Id, name = partner.Name } : null,
            ["site"] = new { name = payload.Site.Name, installationId = payload.Site.InstallationId },
            ["type"] = Name(payload.Type),
            ["nodes"] = payload.Nodes.Select(Node).ToList(),
            ["model"] = model,
            ["edition"] = payload.Edition,
            ["quotas"] = quotas,
            ["features"] = payload.Features,
            ["constraints"] = new { maxVersion = payload.Constraints.MaxVersion, countries = payload.Constraints.Countries },
        };
        Add(fields, "replaces", payload.Replaces);
        return CanonicalJson.Canonicalize(JsonSerializer.SerializeToElement(fields));
    }

    // Without the field where the node has no key, so that a licence from before it reads as it was written.
    private static object Node(NodeFootprint node)
    {
        var footprint = new { v = node.Footprint.V, components = node.Footprint.Components };
        return node.ChipKey is { } key ? new { nodeId = node.NodeId, footprint, chipKey = key } : new { nodeId = node.NodeId, footprint };
    }

    /// <summary>Reads a payload strictly: only the text that <see cref="Canonical"/> writes, with no unknown field.</summary>
    /// <param name="canonical">The text.</param>
    /// <returns>The payload, or <see langword="null"/> when the text is anything else.</returns>
    public static LicencePayload? ReadPayload(string canonical)
    {
        if (canonical is null || canonical.Length > LicenceDocument.MaxLength)
        {
            return null;
        }

        try
        {
            using var parsed = JsonDocument.Parse(canonical, _strict);
            var payload = LicenceDocument.ParsePayload(parsed.RootElement);
            return string.Equals(Canonical(payload), canonical, StringComparison.Ordinal) ? payload : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The text of a <c>.wplic</c> from a payload and its signature.</summary>
    /// <param name="canonical">The payload as <see cref="Canonical"/> wrote it.</param>
    /// <param name="keyId">The id of the key that signed.</param>
    /// <param name="signature">The Ed25519 signature over the UTF-8 bytes of <paramref name="canonical"/>.</param>
    /// <returns>The document.</returns>
    public static string Write(string canonical, string keyId, ReadOnlySpan<byte> signature) =>
        $"{{\"format\":\"{DocumentFormat}\",\"payload\":{canonical},\"signature\":{{\"alg\":\"Ed25519\",\"keyId\":{JsonSerializer.Serialize(keyId)},\"value\":\"{Convert.ToBase64String(signature)}\"}}}}";

    private static void Add(Dictionary<string, object?> fields, string name, object? value)
    {
        if (value is not null)
        {
            fields[name] = value;
        }
    }

    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Name<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}
