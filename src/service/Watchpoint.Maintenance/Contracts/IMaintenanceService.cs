using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Maintenance.Contracts;

/// <summary>Starts, extends, ends and previews maintenance periods (spec MNT §4, §5.1, §5.4).</summary>
public interface IMaintenanceService
{
    /// <summary>
    /// Computes what starting a maintenance period over <paramref name="scope"/> would affect, and returns a confirmation
    /// token that <see cref="StartAsync"/> accepts for the same actor and scope within 10 minutes.
    /// </summary>
    /// <param name="scope">The prospective scope.</param>
    /// <param name="actor">The user who would start the period.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Result<MaintenanceImpact>> PreviewImpactAsync(MaintenanceScope scope, UserId actor, CancellationToken ct);

    /// <summary>Starts a maintenance period (spec MNT §5.1).</summary>
    /// <param name="request">The request; <see cref="StartMaintenanceRequest.ImpactConfirmationToken"/> must match a token
    /// <see cref="PreviewImpactAsync"/> issued to <paramref name="actor"/> for the same scope.</param>
    /// <param name="actor">The user starting the period; must hold <c>config.maintenance</c>.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Result<MaintenancePeriod>> StartAsync(StartMaintenanceRequest request, UserId actor, CancellationToken ct);

    /// <summary>Changes an active period's expected end, auto-end, notification mode or notify group (spec MNT §5.4).</summary>
    /// <param name="id">The period id.</param>
    /// <param name="expectedEnd">The new expected end, or <see langword="null"/> to leave it unchanged.</param>
    /// <param name="autoEnd">The new auto-end, or <see langword="null"/> to leave it unchanged.</param>
    /// <param name="notifications">The new notification mode, or <see langword="null"/> to leave it unchanged.</param>
    /// <param name="actor">The user extending the period; must hold <c>config.maintenance</c>.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Result<MaintenancePeriod>> ExtendAsync(
        Guid id,
        DateTimeOffset? expectedEnd,
        bool? autoEnd,
        MaintenanceNotificationMode? notifications,
        UserId actor,
        CancellationToken ct);

    /// <summary>Ends an active period before or at its expected end (spec MNT §5.4).</summary>
    /// <param name="id">The period id.</param>
    /// <param name="actor">The user ending the period; must hold <c>config.maintenance</c>.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Result<MaintenancePeriod>> EndAsync(Guid id, UserId actor, CancellationToken ct);

    /// <summary>Lists past and active maintenance periods, most recent first.</summary>
    /// <param name="page">The page request.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Page<MaintenancePeriod>> HistoryAsync(PageRequest page, CancellationToken ct);
}

/// <summary>The site's current maintenance status, kept up to date in-process (spec MNT §5.2, §5.3).</summary>
public interface IMaintenanceStatus
{
    /// <summary>Gets whether any maintenance period is currently active.</summary>
    bool Active { get; }

    /// <summary>Gets whether the active period, if any, covers the whole site.</summary>
    bool IsSiteWide { get; }

    /// <summary>Gets whether <paramref name="location"/> falls under an active period's scope.</summary>
    /// <param name="location">The location.</param>
    bool IsLocationSuspended(LocationId location);

    /// <summary>Gets whether <paramref name="device"/> falls under an active period's scope.</summary>
    /// <param name="device">The device.</param>
    bool IsDeviceSuspended(DeviceId device);

    /// <summary>Raised whenever a period starts, is extended, or ends.</summary>
    event EventHandler<MaintenanceChange>? Changed;
}

/// <summary>Describes what changed in <see cref="IMaintenanceStatus.Changed"/> (spec MNT §5.1, §5.3).</summary>
/// <param name="Period">The period that started, was extended, or ended.</param>
public sealed record MaintenanceChange(MaintenancePeriod Period);
