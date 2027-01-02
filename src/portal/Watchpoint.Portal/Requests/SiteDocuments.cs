using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Requests;

/// <summary>What a site says at a check-in (spec LIC §9), without the signature.</summary>
internal sealed record CheckInDocument(string InstallationId, string LicenceId, int Version, string SentAt, string Nonce, RequestUsage Usage, string NodePublicKey);

/// <summary>
/// Reads what sites send. The signature says who wrote it, not that it is any good: every field must be known, there and of a
/// sensible size, because people see it and licences are made from it.
/// </summary>
internal static partial class SiteDocuments
{
    private const int MostNodes = 64;
    private const int MostFeatures = 200;
    private const int MostOfAnything = 1_000_000;

    private static readonly JsonSerializerOptions _strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter<RequestKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>The request in a <c>.wprq</c> with its signed text and key, or <see langword="null"/>.</summary>
    public static (LicenceRequestDocument Request, SignedLicenceRequest Signed)? ReadRequest(string file) =>
        LicenceRequestFile.Verify(file).TryGetValue(out var signed, out _)
        && Read<LicenceRequestDocument>(signed.Document) is { } request && IsGood(request) ? (request, signed) : null;

    /// <summary>A check-in with its time and key, or <see langword="null"/>.</summary>
    public static (CheckInDocument CheckIn, DateTimeOffset SentAt, SignedLicenceRequest Signed)? ReadCheckIn(string body) =>
        LicenceRequestFile.VerifyCheckIn(body).TryGetValue(out var signed, out _)
        && Read<CheckInDocument>(signed.Document) is { } checkIn
        && InstallationId().IsMatch(checkIn.InstallationId) && IsLine(checkIn.LicenceId, 100) && checkIn.Version >= 1 && IsGood(checkIn.Usage) && Nonce().IsMatch(checkIn.Nonce)
        && DateTimeOffset.TryParseExact(checkIn.SentAt, CheckInAnswerDocument.TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var sentAt)
            ? (checkIn, sentAt, signed) : null;

    /// <summary>A stored text, which was read this way when it came.</summary>
    public static LicenceRequestDocument Request(string document) => JsonSerializer.Deserialize<LicenceRequestDocument>(document, _strict)!;

    private static T? Read<T>(string document)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(document, _strict);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsGood(LicenceRequestDocument request) =>
        request.Format == LicenceRequestFile.DocumentFormat
        && request.RequestId != Guid.Empty
        && (request.ActivationCode is null || IsLine(request.ActivationCode, 100))
        && (request.CurrentLicenceId is null || IsLine(request.CurrentLicenceId, 100))
        && IsLine(request.Site.Name, 200) && InstallationId().IsMatch(request.Site.InstallationId) && IsLine(request.Site.Timezone, 100)
        && (request.Site.Country is null || (request.Site.Country.Length == 2 && request.Site.Country.All(char.IsAsciiLetterUpper)))
        && request.Nodes is { Count: >= 1 and <= MostNodes } && request.Nodes.All(IsGood)
        && request.Nodes.Select(n => n.NodeId).Distinct(StringComparer.Ordinal).Count() == request.Nodes.Count
        && IsGood(request.Usage)
        && IsLine(request.WatchpointVersion, 50)
        && (request.Message is null || (request.Message.Length <= 2000 && request.Message.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t')));

    private static bool IsGood(NodeFootprint? node) =>
        node is { Footprint: { V: Footprint.CurrentVersion, Components: { } components } } && IsLine(node.NodeId, 100)
        && (node.ChipKey is null || NodeFootprint.IsChipKey(node.ChipKey))
        && components.All(c => FootprintComponent.All.Any(kind => kind.WireName() == c.Key) && (c.Value is null || Hash().IsMatch(c.Value)));

    private static bool IsGood(RequestUsage usage) =>
        usage.DeviceUnits is >= 0 and <= MostOfAnything
        && new[] { usage.DesktopSeats, usage.WebSeats, usage.MobileUsers, usage.Nodes, usage.RemoteHosts ?? 0 }.All(n => n is >= 0 and <= MostOfAnything)
        && (usage.Features is null || (usage.Features.Count <= MostFeatures && usage.Features.All(f => IsLine(f, 100))));

    private static bool IsLine(string? text, int longest) => !string.IsNullOrWhiteSpace(text) && text.Length <= longest && !text.Any(char.IsControl);

    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,100}\z")]
    private static partial Regex InstallationId();

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")]
    private static partial Regex Hash();

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")]
    private static partial Regex Nonce();
}
