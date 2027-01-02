namespace Watchpoint.Licensing.Contracts;

/// <summary>Current usage against the licence's quotas (spec LIC §6).</summary>
/// <param name="DeviceUnits">Sum of licence-class weights of enabled, non-orphaned devices (servers free).</param>
/// <param name="DesktopSeats">Distinct concurrent desktop client instances.</param>
/// <param name="WebSeats">Distinct concurrent web sessions.</param>
/// <param name="MobileUsers">Distinct users with a mobile session in the last 30 days.</param>
/// <param name="Nodes">Cluster member count (1 before M9).</param>
/// <param name="RemoteHosts">Enabled, paired remote hosts, or <see langword="null"/> while this node does not know them.</param>
/// <param name="Features">Feature/option keys (<c>int.*</c>/<c>opt.*</c>) known to be in use.</param>
/// <param name="EvaluatedAt">When this snapshot was computed.</param>
public sealed record Usage(
    decimal DeviceUnits,
    int DesktopSeats,
    int WebSeats,
    int MobileUsers,
    int Nodes,
    int? RemoteHosts,
    IReadOnlySet<string> Features,
    DateTimeOffset EvaluatedAt)
{
    /// <summary>Gets a value indicating whether <see cref="Features"/> are all: <see langword="false"/> while something could not be looked at.</summary>
    public bool FeaturesKnown { get; init; } = true;

    /// <summary>Gets <see cref="DeviceUnits"/> by licence class (<c>full</c>, <c>light</c>, <c>free</c>).</summary>
    public IReadOnlyList<UnitShare> UnitsByClass { get; init; } = [];

    /// <summary>Gets <see cref="DeviceUnits"/> by the category of the device type, <c>unknown</c> when the type is not known.</summary>
    public IReadOnlyList<UnitShare> UnitsByCategory { get; init; } = [];

    /// <summary>An empty usage snapshot, for a node with nothing configured yet.</summary>
    public static Usage Empty(DateTimeOffset at) => new(0m, 0, 0, 0, 1, null, new HashSet<string>(StringComparer.Ordinal), at) { FeaturesKnown = false };
}

/// <summary>A part of the device units (spec LIC §6).</summary>
/// <param name="Name">The class or category.</param>
/// <param name="Devices">The devices counted.</param>
/// <param name="Units">Their units.</param>
public sealed record UnitShare(string Name, int Devices, decimal Units);

/// <summary>The quotas a <see cref="Usage"/> value is checked against (spec LIC §6); a <see langword="null"/> limit is unlimited.</summary>
/// <param name="DeviceUnits">Device unit limit.</param>
/// <param name="DesktopSeats">Desktop seat limit.</param>
/// <param name="WebSeats">Web seat limit.</param>
/// <param name="MobileUsers">Mobile named-user limit.</param>
/// <param name="Nodes">Cluster member limit.</param>
/// <param name="RemoteHosts">Remote host limit.</param>
public sealed record UsageQuotas(
    decimal? DeviceUnits,
    int? DesktopSeats,
    int? WebSeats,
    int? MobileUsers,
    int? Nodes,
    int? RemoteHosts);

/// <summary>The name of one quota tracked in <see cref="Usage"/> / <see cref="UsageQuotas"/>.</summary>
public enum QuotaName
{
    /// <summary>See <see cref="Usage.DeviceUnits"/>.</summary>
    DeviceUnits,

    /// <summary>See <see cref="Usage.DesktopSeats"/>.</summary>
    DesktopSeats,

    /// <summary>See <see cref="Usage.WebSeats"/>.</summary>
    WebSeats,

    /// <summary>See <see cref="Usage.MobileUsers"/>.</summary>
    MobileUsers,

    /// <summary>See <see cref="Usage.Nodes"/>.</summary>
    Nodes,

    /// <summary>See <see cref="Usage.RemoteHosts"/>.</summary>
    RemoteHosts,
}

/// <summary>The result of checking a projected quota value (spec LIC §6, <see cref="ILicenceGate.CheckQuota"/>).</summary>
/// <param name="Quota">The quota checked.</param>
/// <param name="Used">The current usage.</param>
/// <param name="Projected">The projected usage after the pending change.</param>
/// <param name="Limit">The licence's limit, or <see langword="null"/> when unlimited.</param>
/// <param name="Allowed">Whether <paramref name="Projected"/> is within <paramref name="Limit"/>.</param>
public sealed record QuotaCheck(QuotaName Quota, decimal Used, decimal Projected, decimal? Limit, bool Allowed);
