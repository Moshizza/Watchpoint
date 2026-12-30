using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Commands.Internal.Dispatch;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// The partition subscriber of the commands module (spec CMD §6, PIP §7.3: order 200). The dispatch (CMD §7) posts work
/// through the pipeline, which owns its subscribers: it is resolved on the first call, not injected, to keep the
/// service graph acyclic; it registers itself as the processor's sink before any record is applied. Without a dispatch
/// (a composition that only keeps the pending store), records are applied and nothing is dispatched.
/// </summary>
internal sealed class CommandSubscriber(CommandProcessor processor, IServiceProvider services) : IPartitionFollower
{
    private readonly Lazy<CommandDispatch?> _dispatch = new(services.GetService<CommandDispatch>);

    public int Order => 200;

    public string Name => "commands";

    public void OnRecoveryStarting(int partition) => _ = _dispatch.Value;

    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);
        _ = _dispatch.Value;
        processor.OnRecords(context.Partition, records, context.IsRecovering, new PartitionEmitter(context));
    }

    /// <summary>The commands of a partition that another node runs, for the lists and group counters of this one (spec CMD §8.1); that node acts on them.</summary>
    public void OnFollowed(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Also a node without a partition can run a connection, and sends its commands.
        _ = _dispatch.Value;
        processor.OnRecords(context.Partition, records, recovering: true, followed: true);
    }

    public void OnLogReplaced(int partition, long position) => processor.Store(partition).Sequence = Math.Min(processor.Store(partition).Sequence, position);

    public void OnFollowedTick(PartitionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _ = _dispatch.Value;
        processor.OnFollowedTick(context.Partition, context.Now);
    }

    /// <summary>The sequence of the restored snapshot (STA §8.2): records after it are replayed.</summary>
    public long? GetRecoveryCheckpoint(int partition) => processor.Store(partition).Sequence;

    /// <summary>CMD §8: requeue or settle what the recovered pending store holds.</summary>
    public void OnRecoveryCompleted(int partition, long lastSequence)
    {
        processor.Settle(partition);
        processor.Directory.DropUnread(partition);
        _dispatch.Value?.Recovered(partition);
    }

    /// <summary>Also after a recovery that failed: the partition is followed again. What was accepted and not read stays: this node may only begin to read.</summary>
    public void OnFollowing(IReadOnlyCollection<int> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        foreach (var partition in partitions)
        {
            processor.Settle(partition);
        }
    }

    public void OnTick(PartitionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        processor.OnTick(new PartitionEmitter(context));
    }
}
