using Watchpoint.Storage.Contracts;

namespace Watchpoint.State.Contracts;

/// <summary>
/// A module with per-partition in-memory state (CMD pending commands, ALM active alarms and rule windows) that is
/// snapshotted on the cadence of the state module (spec STA §8.1) and restored inside its start-up task
/// <c>StateRestore</c> (spec STA §8.2). Registered in the service collection as <see cref="ISnapshotParticipant"/>.
/// </summary>
public interface ISnapshotParticipant
{
    /// <summary>Gets the checkpoint consumer of the participant, e.g. <c>commands</c>, <c>alarms</c>.</summary>
    string Consumer { get; }

    /// <summary>Gets the state item kind of the participant, e.g. <c>command</c>, <c>alarm</c>.</summary>
    string Kind { get; }

    /// <summary>
    /// Called on the partition worker: returns the items changed since the previous call (serialised) and the ones
    /// deleted. Must not do I/O.
    /// </summary>
    /// <param name="partition">The partition, 0…63.</param>
    /// <returns>The changes since the previous call.</returns>
    SnapshotContribution Collect(int partition);

    /// <summary>
    /// Called during recovery, before the replay, with every persisted item of the partition: they replace what the participant
    /// holds for it. That is nothing at the start of a node, and an older or a newer state when a running cluster node gains the
    /// partition (spec STA §8.3). The partition's worker does not run; the workers of other partitions may.
    /// </summary>
    /// <param name="partition">The partition, 0…63.</param>
    /// <param name="items">The persisted items of <see cref="Kind"/> in the partition.</param>
    void Restore(int partition, IReadOnlyList<StateItem> items);

    /// <summary>
    /// Called during recovery after <see cref="Restore"/> with the persisted checkpoint of <see cref="Consumer"/> for
    /// the partition (0 when none). It replaces the sequence the participant had, also by a lower one, so the participant's own partition subscriber can report it to the pipeline
    /// (<c>IPartitionSubscriber.GetRecoveryCheckpoint</c>).
    /// </summary>
    /// <param name="partition">The partition, 0…63.</param>
    /// <param name="checkpoint">The persisted checkpoint.</param>
    void RestoreCheckpoint(int partition, long checkpoint)
    {
    }

    /// <summary>
    /// How far the state in memory of a partition is (spec STA §8.3). A participant that keeps the default is always replaced by the
    /// stored snapshot. Participants with the same <see cref="Consumer"/> are decided together.
    /// </summary>
    /// <param name="partition">The partition; its worker does not run.</param>
    /// <returns>The position.</returns>
    SnapshotPosition Position(int partition) => default;

    /// <summary>How far a stored snapshot of a partition is (spec STA §8.3).</summary>
    /// <param name="checkpoint">Its checkpoint.</param>
    /// <param name="items">Its items.</param>
    /// <returns>The position.</returns>
    SnapshotPosition StoredPosition(long checkpoint, IReadOnlyList<StateItem> items) => new(checkpoint);

    /// <summary>Called after a stored snapshot was restored: where the partition goes on in the streams (spec STA §8.3, PIP §5.4).</summary>
    /// <param name="partition">The partition; its worker does not run.</param>
    /// <param name="position">The position.</param>
    /// <param name="reset">The stored position is one of a lost or restored stream: the given one replaces it, also when it is lower.</param>
    void GoOn(int partition, SnapshotPosition position, bool reset)
    {
    }
}

/// <summary>The changes of one partition of a snapshot participant (spec STA §8.1).</summary>
/// <param name="Upserts">The items to insert or replace.</param>
/// <param name="Deletes">The items to delete.</param>
public sealed record SnapshotContribution(IReadOnlyList<StateItem> Upserts, IReadOnlyList<StateItemKey> Deletes);

/// <summary>How far a state is in each log stream it follows (spec STA §8.3).</summary>
/// <param name="Log">The last <c>WP_LOG</c> sequence it reflects.</param>
/// <param name="System">The last <c>WP_SYS</c> sequence it reflects, 0 when it does not follow that stream.</param>
/// <param name="SystemStream">Which <c>WP_SYS</c> stream that sequence belongs to; <see langword="null"/> when unknown.</param>
public readonly record struct SnapshotPosition(long Log, long System = 0, long? SystemStream = null);
