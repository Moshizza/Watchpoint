using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations.Contracts;

/// <summary>Where an upgrade stands (IRT §11).</summary>
public enum UpgradePhase
{
    /// <summary>Asked for; the node that runs the connection has not started it.</summary>
    Requested,

    /// <summary>The old version stops; the stored connection still names it.</summary>
    Switching,

    /// <summary>The stored connection names the new version, which has to prove itself.</summary>
    Canary,

    /// <summary>The new version stops; the old one comes back.</summary>
    RollingBack,

    /// <summary>Finished: the connection runs the new version.</summary>
    Upgraded,

    /// <summary>Finished: the connection runs the old version again, with the settings it had.</summary>
    RolledBack,

    /// <summary>Finished before anything was touched.</summary>
    Refused,
}

/// <summary>An upgrade of a connection (IRT §11).</summary>
/// <param name="Connection">The connection.</param>
/// <param name="FromVersion">The version it ran.</param>
/// <param name="ToVersion">The requested version.</param>
/// <param name="Phase">Where it stands.</param>
/// <param name="Reason">Why it was rolled back or refused.</param>
/// <param name="StartedBy">Who asked.</param>
/// <param name="StartedAt">When.</param>
/// <param name="FinishedAt">When it ended.</param>
public sealed record ConnectionUpgrade(ConnectionId Connection, SemVersion FromVersion, SemVersion ToVersion, UpgradePhase Phase, Message? Reason,
    UserId? StartedBy, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt)
{
    /// <summary>Gets from when events may be missing after a rollback: a connector could not read its cursor.</summary>
    public DateTimeOffset? EventsMissingSince { get; init; }

    /// <summary>Gets a value indicating whether a version on trial did not stop and was left behind.</summary>
    public bool InstanceAbandoned { get; init; }
}

/// <summary>Whether a change to a connection needs a second person (CFG <c>Configuration:ApprovalRequiredFor</c>).</summary>
public interface IUpgradeApproval
{
    /// <summary>Gets a value indicating whether connections may only change through an approved publication.</summary>
    bool RequiresApproval { get; }
}
