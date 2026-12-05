using System.Diagnostics.CodeAnalysis;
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

    /// <summary>Changes an active period's expected end (spec MNT §5.4).</summary>
    /// <param name="id">The period id.</param>
    /// <param name="newExpectedEnd">The new expected end; same bounds as starting.</param>
    /// <param name="reason">An optional reason for the audit record.</param>
    /// <param name="actor">The user extending the period; must hold <c>config.maintenance</c>.</param>
    /// <param name="expectedVersion">The period's expected <see cref="MaintenancePeriod.Version"/> (optimistic concurrency, API If-Match).</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Result<MaintenancePeriod>> ExtendAsync(Guid id, DateTimeOffset newExpectedEnd, string? reason, UserId actor, long expectedVersion, CancellationToken ct);

    /// <summary>Ends an active period before or at its expected end (spec MNT §5.4).</summary>
    /// <param name="id">The period id.</param>
    /// <param name="actor">The user ending the period; must hold <c>config.maintenance</c>.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Result<MaintenancePeriod>> EndAsync(Guid id, UserId actor, CancellationToken ct);

    /// <summary>Lists maintenance periods that started within a window, most recent first (reports, spec MNT §7).</summary>
    /// <param name="from">The window start.</param>
    /// <param name="to">The window end.</param>
    /// <param name="page">The page request.</param>
    /// <param name="ct">The cancellation token.</param>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec MNT §7 (?from=&to=).")]
    Task<Page<MaintenancePeriod>> HistoryAsync(DateTimeOffset from, DateTimeOffset to, PageRequest page, CancellationToken ct);
}

/// <summary>The site's current maintenance status: hot path, in-memory, updated from <c>WP_SYS</c> on every node (spec MNT §4, §5.2, §5.3).</summary>
public interface IMaintenanceStatus
{
    /// <summary>Gets the currently active periods.</summary>
    IReadOnlyList<MaintenancePeriod> Active { get; }

    /// <summary>Gets whether one of the active periods covers the whole site.</summary>
    bool IsSiteWide { get; }

    /// <summary>Gets whether <paramref name="location"/> falls under an active period's scope (subtree check via REG's location index).</summary>
    /// <param name="location">The location.</param>
    bool IsLocationSuspended(LocationId location);

    /// <summary>Gets whether <paramref name="device"/> falls under an active period's scope (the device's location is suspended).</summary>
    /// <param name="device">The device.</param>
    bool IsDeviceSuspended(DeviceId device);

    /// <summary>Raised whenever a period starts, is extended, or ends.</summary>
    event Action<MaintenanceChange>? Changed;
}

/// <summary>Describes what changed in <see cref="IMaintenanceStatus.Changed"/> (spec MNT §5.1, §5.3).</summary>
/// <param name="Period">The period that started, was extended, or ended.</param>
public sealed record MaintenanceChange(MaintenancePeriod Period);
