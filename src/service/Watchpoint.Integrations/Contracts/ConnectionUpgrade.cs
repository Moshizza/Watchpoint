using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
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

/// <summary>What a person may do with the upgrade of one connection.</summary>
public enum UpgradeRight
{
    /// <summary>Ask for it: <c>config.integrations.edit</c> and <c>config.publish</c>.</summary>
    Start,

    /// <summary>Approve or reject a request: <c>config.approve</c>.</summary>
    Approve,

    /// <summary>See its settings: <c>config.integrations.view</c>.</summary>
    View,
}

/// <summary>The rules of the configuration module that upgrades follow: rights per connection and the second person.</summary>
public interface IUpgradePolicy
{
    /// <summary>Gets a value indicating whether connections may only change once a second person approved.</summary>
    bool RequiresApproval { get; }

    /// <summary>Checks a right on one connection, as it stands now.</summary>
    /// <param name="user">The user.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="right">The right.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    ValueTask<bool> IsAllowedAsync(UserId user, ConnectionId connection, UpgradeRight right, CancellationToken ct);

    /// <summary>The display name of a user, for the person asked to approve; <see langword="null"/> when unknown.</summary>
    /// <param name="user">The user.</param>
    /// <returns>The name.</returns>
    string? NameOf(UserId user) => null;
}

/// <summary>Where a bulk upgrade, or a request for an upgrade, stands.</summary>
public enum UpgradeBatchStatus
{
    /// <summary>Waits for a second person.</summary>
    AwaitingApproval,

    /// <summary>Upgrades one connection after the other.</summary>
    Running,

    /// <summary>All connections run the new version.</summary>
    Completed,

    /// <summary>Stopped by itself; <see cref="UpgradeBatch.StoppedAt"/> says where.</summary>
    Stopped,

    /// <summary>Cancelled: no further connection is upgraded.</summary>
    Cancelled,

    /// <summary>The second person refused.</summary>
    Rejected,

    /// <summary>Nobody answered in time.</summary>
    Expired,
}

/// <summary>Where one connection of a batch stands.</summary>
public enum UpgradeItemStatus
{
    /// <summary>Not started.</summary>
    Pending,

    /// <summary>Under way.</summary>
    Running,

    /// <summary>Kept on the new version.</summary>
    Upgraded,

    /// <summary>Refused or rolled back: it runs the old version.</summary>
    Failed,
}

/// <summary>One connection of a batch.</summary>
/// <param name="Connection">The connection.</param>
/// <param name="Status">Where it stands.</param>
public sealed record UpgradeBatchItem(ConnectionId Connection, UpgradeItemStatus Status);

/// <summary>A bulk upgrade, or a request for one that waits for approval (IRT §11).</summary>
/// <param name="Id">The batch.</param>
/// <param name="ToVersion">The requested package version.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Items">The connections in the order they are upgraded; the first is the canary.</param>
/// <param name="RequestedBy">Who asked.</param>
/// <param name="RequestedAt">When.</param>
public sealed record UpgradeBatch(Guid Id, SemVersion ToVersion, UpgradeBatchStatus Status, IReadOnlyList<UpgradeBatchItem> Items, UserId RequestedBy, DateTimeOffset RequestedAt)
{
    /// <summary>Gets who approved.</summary>
    public UserId? ApprovedBy { get; init; }

    /// <summary>Gets until when a request can be approved.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Gets the connection where the batch stopped.</summary>
    public ConnectionId? StoppedAt { get; init; }

    /// <summary>Gets why it stopped or was rejected.</summary>
    public Message? Reason { get; init; }

    /// <summary>Gets when the next connection is started at the earliest.</summary>
    public DateTimeOffset? NextAt { get; init; }

    /// <summary>Gets when it ended.</summary>
    public DateTimeOffset? FinishedAt { get; init; }
}

/// <summary>What the upgrade would change for one connection of a batch, as the server checks it now (IRT §11). Settings only.</summary>
/// <param name="Connection">The connection.</param>
/// <param name="Name">Its name, for who may approve but not read connections.</param>
/// <param name="PackageId">The package that provides its connector.</param>
/// <param name="ServerType">The server type.</param>
/// <param name="Current">Its settings.</param>
/// <param name="Next">The settings the new version would get; <see langword="null"/> when it would be refused.</param>
/// <param name="Problem">The code of that refusal.</param>
/// <param name="NewSecrets">The secret fields a new value is given for; never a value.</param>
/// <param name="ChangedSinceRequest">Whether <paramref name="Next"/> differs from what was asked for.</param>
public sealed record UpgradeChange(ConnectionId Connection, LocalizedName Name, string PackageId, string ServerType, JsonElement Current, JsonElement? Next, string? Problem, IReadOnlyList<string> NewSecrets, bool ChangedSinceRequest);

/// <summary>Bulk upgrades and the approval of upgrades (IRT §11).</summary>
public interface IUpgradeBatches
{
    /// <summary>
    /// Asks for the upgrade of connections of one package, one after the other. Everything is checked first: one refusal and
    /// nothing starts. Where approval is required the batch waits for a second person.
    /// </summary>
    /// <param name="toVersion">The requested package version.</param>
    /// <param name="connections">The connections.</param>
    /// <param name="canary">The one to try first (connected); the first connected one when <see langword="null"/>.</param>
    /// <param name="secretValues">Secrets the version needs, plain: only for a single connection.</param>
    /// <param name="ctx">Who asks.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The batch, or why it is refused.</returns>
    Task<Result<UpgradeBatch>> CreateBatchAsync(SemVersion toVersion, IReadOnlyList<ConnectionId> connections, ConnectionId? canary,
        IReadOnlyDictionary<string, string> secretValues, ChangeContext ctx, CancellationToken ct);

    /// <summary>The waiting requests that hold at least one connection <paramref name="user"/> may approve, newest first.</summary>
    /// <param name="user">The person who reads.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The requests.</returns>
    Task<IReadOnlyList<UpgradeBatch>> ListApprovableAsync(UserId user, CancellationToken ct);

    /// <summary>A second person approves a waiting request.</summary>
    /// <param name="id">The batch.</param>
    /// <param name="ctx">Who approves.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The batch, running.</returns>
    Task<Result<UpgradeBatch>> ApproveBatchAsync(Guid id, ChangeContext ctx, CancellationToken ct);

    /// <summary>A second person refuses a waiting request.</summary>
    /// <param name="id">The batch.</param>
    /// <param name="reason">Why.</param>
    /// <param name="ctx">Who refuses.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Success, or why not.</returns>
    Task<Result> RejectBatchAsync(Guid id, string? reason, ChangeContext ctx, CancellationToken ct);

    /// <summary>Cancels a batch: no further connection is upgraded; the one under way finishes.</summary>
    /// <param name="id">The batch.</param>
    /// <param name="ctx">Who cancels.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Success, or why not.</returns>
    Task<Result> CancelBatchAsync(Guid id, ChangeContext ctx, CancellationToken ct);

    /// <summary>Gets a batch.</summary>
    /// <param name="id">The batch.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The batch; <see langword="null"/> when there is none.</returns>
    Task<UpgradeBatch?> GetBatchAsync(Guid id, CancellationToken ct);

    /// <summary>Gets the newest batches.</summary>
    /// <param name="status">Only those in this status.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>At most 100, newest first.</returns>
    Task<IReadOnlyList<UpgradeBatch>> ListBatchesAsync(UpgradeBatchStatus? status, CancellationToken ct);

    /// <summary>Gets what an open batch would still change, for the connections <paramref name="user"/> may see or approve.</summary>
    /// <param name="id">The batch.</param>
    /// <param name="user">Who looks.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The changes of its pending connections; empty for a finished batch.</returns>
    Task<IReadOnlyList<UpgradeChange>> GetChangesAsync(Guid id, UserId user, CancellationToken ct);
}
