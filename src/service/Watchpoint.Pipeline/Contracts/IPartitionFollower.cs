namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// A partition subscriber that also shows the partitions of other nodes (spec PIP §7.5): in a cluster it receives the records of every
/// partition, from its own worker (<see cref="IPartitionSubscriber.OnRecords"/>) or, for a partition that runs elsewhere, from the event
/// log. The followed partitions share one thread. Nothing it does there may be written: follow-up records and side effects belong to the
/// owner and are ignored.
/// </summary>
public interface IPartitionFollower : IPartitionSubscriber
{
    /// <summary>
    /// Receives records that the owner of the partition appended, in sequence order, each once: those after
    /// <see cref="IPartitionSubscriber.GetRecoveryCheckpoint"/>, or without a checkpoint those after the start of this node.
    /// <see cref="PartitionContext.IsRecovering"/> is set for what is older than the start of this node.
    /// </summary>
    /// <param name="context">The partition context of this call.</param>
    /// <param name="records">The records, already durable.</param>
    void OnFollowed(PartitionContext context, IReadOnlyList<LogRecord> records);

    /// <summary>
    /// Called when partitions that run elsewhere have caught up with the log: at the start of the node, and after it lost them. Work for
    /// them (<see cref="IPartitionDispatcher.PostLocalAsync"/>) waited until now or was refused.
    /// </summary>
    /// <param name="partitions">The partitions.</param>
    void OnFollowing(IReadOnlyCollection<int> partitions)
    {
    }

    /// <summary>
    /// The last record of a partition that what this subscriber shows reflects: it gets the records after it. Different from
    /// <see cref="IPartitionSubscriber.GetRecoveryCheckpoint"/> when a part of its state is not kept up to date while the partition is
    /// followed: a recovery must go back to that part.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The sequence, or <see langword="null"/> without one: only what comes after the start is of interest.</returns>
    long? GetFollowedPosition(int partition) => GetRecoveryCheckpoint(partition);

    /// <summary>
    /// The log was replaced (spec PIP §5.6): positions of the earlier stream in what is shown of a followed partition are void. The state
    /// is kept; records after <paramref name="position"/> of the new stream follow.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="position">The position in the new stream that what is shown counts as reflecting.</param>
    void OnLogReplaced(int partition, long position)
    {
    }

    /// <summary>
    /// Called every <c>Ingest:TickInterval</c> for each followed partition, in turn with its records: only to forget what is too old to show.
    /// </summary>
    /// <param name="context">The partition context of this call.</param>
    void OnFollowedTick(PartitionContext context)
    {
    }
}
