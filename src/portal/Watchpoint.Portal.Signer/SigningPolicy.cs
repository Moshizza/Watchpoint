using System.Text.RegularExpressions;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Signer;

/// <summary>What the signer signs whatever the portal says (spec LPT §7).</summary>
internal static partial class SigningPolicy
{
    private const int LongestYears = 10;
    private const int LongestText = 500;
    private const int LeastComponents = 3; // fewer never match (LIC §5.2)
    private static readonly TimeSpan _skew = TimeSpan.FromMinutes(5);

    /// <summary>Reads the payload; or says what is wrong with it.</summary>
    public static (LicencePayload? Payload, string? Refused) Check(string canonical, DateTimeOffset now)
    {
        if (LicenceFile.ReadPayload(canonical) is not { } payload)
        {
            return (null, "format");
        }

        var refused = Fields(payload, now).Where(field => !field.Good).Select(field => field.Name).FirstOrDefault();
        return refused is null ? (payload, null) : (null, refused);
    }

    private static IEnumerable<(string Name, bool Good)> Fields(LicencePayload licence, DateTimeOffset now)
    {
        yield return ("licenceId", LicenceId().IsMatch(licence.LicenceId));
        yield return ("version", licence.Version >= 1);
        yield return ("issuedAt", licence.IssuedAt <= now + _skew);
        yield return ("customer", IsText(licence.Customer.Id) && IsText(licence.Customer.Name));
        yield return ("partner", licence.Partner is null || (IsText(licence.Partner.Id) && IsText(licence.Partner.Name)));
        yield return ("site", IsText(licence.Site.Name) && IsText(licence.Site.InstallationId));
        yield return ("nodes", (licence.Nodes.Count > 0 || licence.Type != LicenceType.HardwareBound)
            && licence.Nodes.All(n => IsText(n.NodeId) && n.Footprint.V == Footprint.CurrentVersion
                && (licence.Type != LicenceType.HardwareBound || n.Footprint.Components.Values.Count(v => v is not null) >= LeastComponents)));
        yield return ("model", IsModel(licence.Model, licence.IssuedAt));
        yield return ("edition", Editions.Find(licence.Edition) is not null);
        var quotas = licence.Quotas;
        yield return ("quotas", new[] { quotas.DeviceUnits, quotas.DesktopSeats, quotas.WebSeats, quotas.MobileUsers, quotas.Nodes, quotas.RemoteHosts }.All(q => q >= 0));
        yield return ("features", licence.Features.All(IsText) && licence.Features.Distinct(StringComparer.Ordinal).Count() == licence.Features.Count);
        yield return ("replaces", licence.Replaces is null || (licence.Replaces.Count is > 0 and <= LicencePayload.MostReplaced && licence.Replaces.All(LicenceId().IsMatch)
            && licence.Replaces.Append(licence.LicenceId).Distinct(StringComparer.Ordinal).Count() == licence.Replaces.Count + 1));
        yield return ("constraints", licence.Constraints.Countries is null or { Count: > 0 });
    }

    // The one date of the kind and no other, not over at the start and not more than ten years away.
    private static bool IsModel(LicenceModel model, DateTimeOffset issuedAt)
    {
        var issued = DateOnly.FromDateTime(issuedAt.UtcDateTime);
        DateOnly? Day(DateTimeOffset? time) => time > issuedAt ? DateOnly.FromDateTime(time.Value.UtcDateTime) : null;
        var end = model switch
        {
            { Kind: LicenceModelKind.Perpetual, TermEnd: null, ExpiresAt: null } => model.SupportUntil,
            { Kind: LicenceModelKind.Subscription, SupportUntil: null, ExpiresAt: null } => Day(model.TermEnd),
            { Kind: not (LicenceModelKind.Perpetual or LicenceModelKind.Subscription), SupportUntil: null, TermEnd: null } => Day(model.ExpiresAt),
            _ => null,
        };
        return end <= issued.AddYears(LongestYears);
    }

    private static bool IsText(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= LongestText && !text.Any(char.IsControl);

    [GeneratedRegex(@"\ALIC-[0-9]{4}-[0-9]{6,12}\z")]
    private static partial Regex LicenceId();
}
