using Watchpoint.Kernel.Ids;

namespace Watchpoint.Maintenance.Contracts;

/// <summary>The scope of a maintenance period: the whole site, or a set of location subtrees (spec MNT §4).</summary>
/// <param name="WholeSite">Whether the period covers the whole site.</param>
/// <param name="Locations">The location subtrees; <see langword="null"/> when <paramref name="WholeSite"/>.</param>
public sealed record MaintenanceScope(bool WholeSite, IReadOnlyList<LocationId>? Locations)
{
    /// <summary>Creates a site-wide scope.</summary>
    public static MaintenanceScope Site { get; } = new(WholeSite: true, Locations: null);

    /// <summary>Creates a location-subtree scope.</summary>
    /// <param name="locations">The location subtrees.</param>
    /// <returns>The scope.</returns>
    public static MaintenanceScope OfLocations(IReadOnlyList<LocationId> locations) => new(WholeSite: false, locations);
}

/// <summary>How notifications behave while maintenance is active (spec MNT §4, §5.3).</summary>
public enum MaintenanceNotificationMode
{
    /// <summary>Notifications and alarm sounds/toasts behave as usual.</summary>
    Continue,

    /// <summary>No external notifications are sent.</summary>
    Suppress,

    /// <summary>Only notifications at or above the critical priority threshold are sent.</summary>
    CriticalOnly,
}

/// <summary>Why a maintenance period ended (spec MNT §4).</summary>
public enum MaintenanceEndReason
{
    /// <summary>Ended by a <c>config.maintenance</c> holder.</summary>
    Manual,

    /// <summary>Ended automatically at its expected end.</summary>
    AutoEnded,

    /// <summary>A location period was ended because a site-wide period started.</summary>
    Superseded,
}
