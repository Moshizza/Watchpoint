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
}
