using System.Globalization;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Issuance;

/// <summary>One thing in which two licences differ; <paramref name="From"/> is missing when it is new, <paramref name="To"/> when it is gone.</summary>
internal sealed record Difference(string What, string? From, string? To);

/// <summary>A licence as the reviewer sees it, next to the current one of the installation.</summary>
internal sealed record DraftView(
    string? LicenceId, int Version, LicenceType Type, LicenceModel Model, string Edition, LicenceQuotas Quotas, IReadOnlyList<string> Features, IReadOnlyList<string>? Countries,
    string? CurrentLicenceId, int? CurrentVersion, IReadOnlyList<Difference> Differences, IReadOnlyList<string> Replaces)
{
    /// <summary><paramref name="hasNumber"/>: a first licence gets its number only with the approval.</summary>
    public static DraftView Of(LicencePayload licence, LicencePayload? current, bool hasNumber) => new(
        hasNumber ? licence.LicenceId : null, licence.Version, licence.Type, licence.Model, licence.Edition, licence.Quotas, licence.Features, licence.Constraints.Countries,
        current?.LicenceId, current?.Version, current is null ? [] : [.. Compare(current, licence)], licence.Replaces ?? []);

    /// <summary>The last day of the support of a perpetual licence, or of the licence itself.</summary>
    public static DateOnly Until(LicenceModel model) => model.SupportUntil ?? DateOnly.FromDateTime((model.TermEnd ?? model.ExpiresAt)!.Value.UtcDateTime);

    private static IEnumerable<Difference> Compare(LicencePayload from, LicencePayload to)
    {
        foreach (var (before, after) in Fields(from).Zip(Fields(to)))
        {
            if (before.Value != after.Value)
            {
                yield return new Difference(before.Name, before.Value, after.Value);
            }
        }

        foreach (var gone in from.Features.Except(to.Features, StringComparer.Ordinal))
        {
            yield return new Difference("feature", gone, null);
        }

        foreach (var added in to.Features.Except(from.Features, StringComparer.Ordinal))
        {
            yield return new Difference("feature", null, added);
        }

        var nodes = to.Nodes.ToDictionary(n => n.NodeId, n => n.Footprint, StringComparer.Ordinal);
        foreach (var node in from.Nodes)
        {
            if (!nodes.Remove(node.NodeId, out var now))
            {
                yield return new Difference("node", node.NodeId, null);
            }
            else if (FootprintComponent.All.Count(kind => node.Footprint.Get(kind) == now.Get(kind)) is var same && same < FootprintComponent.All.Count)
            {
                // How many of the five hashes are the same; from three on it counts as the same hardware.
                yield return new Difference("hardware", node.NodeId, $"{same}/{FootprintComponent.All.Count}");
            }
        }

        foreach (var added in nodes.Keys)
        {
            yield return new Difference("node", null, added);
        }
    }

    private static IEnumerable<(string Name, string? Value)> Fields(LicencePayload licence) =>
    [
        ("customer", licence.Customer.Id), ("partner", licence.Partner?.Id), ("site", licence.Site.Name), ("type", Name(licence.Type)), ("model", Name(licence.Model.Kind)),
        ("until", Until(licence.Model).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        ("edition", licence.Edition), ("deviceUnits", Number(licence.Quotas.DeviceUnits)), ("desktopSeats", Number(licence.Quotas.DesktopSeats)), ("webSeats", Number(licence.Quotas.WebSeats)),
        ("mobileUsers", Number(licence.Quotas.MobileUsers)), ("nodes", Number(licence.Quotas.Nodes)), ("remoteHosts", Number(licence.Quotas.RemoteHosts)),
        ("countries", licence.Constraints.Countries is { } countries ? string.Join(' ', countries) : null),
    ];

    private static string? Number(decimal? number) => number?.ToString("0.#", CultureInfo.InvariantCulture);

    private static string Name<T>(T value)
        where T : struct, Enum => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}
