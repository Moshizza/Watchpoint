using Watchpoint.Kernel.Ids;

namespace Watchpoint.Automations.Contracts;

/// <summary>The maintenance periods as the automations need them (spec AUT §6, §7.5); the host connects it to the maintenance module.</summary>
public interface IAutomationMaintenance
{
    /// <summary>Raised when a period started, changed or ended and <see cref="Pauses"/> says so already.</summary>
    event Action? Changed;

    /// <summary>Whether a period that pauses automations covers a place now.</summary>
    /// <param name="place">The place of the automation; <see langword="null"/>: the whole site, which only a period for the whole site covers.</param>
    /// <returns>Whether one does.</returns>
    bool Pauses(LocationId? place);

    /// <summary>What happened to the periods, as they are stored. A change <see cref="Pauses"/> does not know yet is left out: <see cref="Changed"/> comes for it.</summary>
    /// <param name="since">Not before this time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The changes.</returns>
    Task<IReadOnlyList<MaintenanceHappened>> RecentAsync(DateTimeOffset since, CancellationToken ct);
}

/// <summary>What can happen to a maintenance period.</summary>
public enum MaintenanceEdge
{
    /// <summary>It started.</summary>
    Started,

    /// <summary>It ended, whoever or whatever ended it.</summary>
    Ended,
}

/// <summary>A maintenance period started or ended.</summary>
/// <param name="Period">The period.</param>
/// <param name="Change">What happened.</param>
/// <param name="At">When.</param>
/// <param name="Locations">The places it covers, with all in them; empty: the whole site.</param>
public sealed record MaintenanceHappened(Guid Period, MaintenanceEdge Change, DateTimeOffset At, IReadOnlyList<LocationId> Locations);
