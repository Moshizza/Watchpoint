using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>What a licence allows.</summary>
/// <param name="Quotas">The limits, or <see langword="null"/> when none are known.</param>
/// <param name="Features">The features.</param>
/// <param name="Signed">The signed licence they come from; none for a trial, and for limits that are only remembered.</param>
internal sealed record LicenceLimits(UsageQuotas? Quotas, IReadOnlySet<string> Features, string? Signed = null)
{
    public static readonly LicenceLimits None = new(null, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>The limits of a licence: those of its edition, and what it says itself.</summary>
    public static LicenceLimits Of(LicencePayload licence, string? signed = null)
    {
        var quotas = Editions.ResolveQuotas(licence.Edition, licence.Quotas);
        return new LicenceLimits(
            new UsageQuotas(quotas.DeviceUnits, quotas.DesktopSeats, quotas.WebSeats, quotas.MobileUsers, quotas.Nodes, quotas.RemoteHosts),
            new HashSet<string>(Editions.ResolveFeatures(licence.Edition, licence.Features), StringComparer.Ordinal), signed);
    }

    /// <summary>These limits read again from the signed licence, for who asks.</summary>
    /// <returns>The limits, or <see langword="null"/> when there is no licence to read or its signature does not fit.</returns>
    public LicenceLimits? ReadAgain(TrustedKeys keys) =>
        Signed is { } text && LicenceDocument.Parse(text, keys).TryGetValue(out var document, out _) ? Of(document.Payload, text) : null;
}
