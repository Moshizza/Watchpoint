namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>Reports which feature/option keys (<c>int.*</c>/<c>opt.*</c>) are currently in use (spec LIC §6).</summary>
internal interface IFeatureUsageSource
{
    /// <summary>Gets the feature/option keys currently in use.</summary>
    /// <returns>The keys in use.</returns>
    IReadOnlySet<string> InUse();
}

/// <summary>
/// Package manifest feature-key lookup (which installed package a device type belongs to, and that package's
/// <c>licence.featureKey</c>) is not wired yet: returns an empty set until that lookup is available. Feature
/// entitlement itself (<see cref="Watchpoint.Licensing.Contracts.ILicenceGate.IsAllowed"/>) does not depend on it.
/// </summary>
internal sealed class NotYetAvailableFeatureUsageSource : IFeatureUsageSource
{
    /// <inheritdoc />
    public IReadOnlySet<string> InUse() => new HashSet<string>(StringComparer.Ordinal);
}
