using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// Tells the other nodes what is stale and when things were last seen in the partitions of this node, and applies what they tell of theirs
/// (spec STA §8.5). Each partition is told completely every <see cref="Interval"/>; a stale mark that comes or goes is told at the next tick.
/// A lost message is made good by the next complete one. A single node does nothing.
/// </summary>
/// <param name="store">The state.</param>
/// <param name="work">Runs work in turn with the records of a partition.</param>
/// <param name="ownership">The partitions of this node.</param>
/// <param name="broadcast">The way to the other nodes.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed class StateSharing(StateStore store, IPartitionWork work, IWorkOwnership ownership, IPartitionBroadcast broadcast, TimeProvider time, ILogger<StateSharing> logger) : BackgroundService
{
    /// <summary>How often a partition is told completely.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>The topic of the messages.</summary>
    public const string Topic = "state";

    // Below the limit of a message: the entity that reaches it is still in it.
    private const int ClosedAt = IPartitionBroadcast.MaxMessageBytes * 3 / 4;

    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(1);

    // While the nodes cannot be reached the oldest messages go: the next complete ones say it again.
    private readonly Channel<(int Partition, byte[] Message)> _outgoing =
        Channel.CreateBounded<(int, byte[])>(new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

    // Per partition, in turn with its records: the lease and the time of the last complete message, and the highest lease heard of.
    private readonly ulong[] _told = new ulong[Partitioning.PartitionCount];
    private readonly DateTimeOffset[] _due = new DateTimeOffset[Partitioning.PartitionCount];
    private readonly ulong[] _highest = new ulong[Partitioning.PartitionCount];

    /// <summary>Time passed on a partition of this node.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="now">The time.</param>
    public void OnTick(int partition, DateTimeOffset now)
    {
        if (!ownership.IsClustered || ownership.PartitionFence(partition) is not { } fence)
        {
            return;
        }

        _highest[partition] = Math.Max(_highest[partition], fence);
        var changed = store.TakeStaleChanges(partition);
        if (_told[partition] != fence || now >= _due[partition])
        {
            // Spread over the interval, so that not every partition is told at once.
            _told[partition] = fence;
            var phase = Interval * partition / Partitioning.PartitionCount;
            _due[partition] = new DateTimeOffset((now - phase).UtcTicks / Interval.Ticks * Interval.Ticks, TimeSpan.Zero) + phase + Interval;
            Send(partition, SharedState.Write(fence, store.GetShared(partition), ClosedAt));
        }
        else if (changed.Count > 0)
        {
            Send(partition, SharedState.Write(fence, store.GetShared(partition, changed), ClosedAt));
        }
    }

    /// <summary>A message arrived.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="message">The message.</param>
    public void OnMessage(int partition, ReadOnlyMemory<byte> message)
    {
        if (ownership.OwnsPartition(partition) || SharedState.Read(message) is not { } shared)
        {
            return;
        }

        _ = ApplyAsync(partition, shared);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ownership.IsClustered)
        {
            return;
        }

        try
        {
            await using var subscription = await SubscribeAsync(stoppingToken).ConfigureAwait(false);
            await foreach (var (partition, message) in _outgoing.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await broadcast.PublishAsync(Topic, partition, message, stoppingToken).ConfigureAwait(false);
                }
                catch (PipelineException ex)
                {
                    StateLog.NotShared(logger, partition, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task<IAsyncDisposable> SubscribeAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return await broadcast.SubscribeAsync(Topic, OnMessage, ct).ConfigureAwait(false);
            }
            catch (PipelineException)
            {
                await Task.Delay(_retry, time, ct).ConfigureAwait(false);
            }
        }
    }

    private void Send(int partition, IEnumerable<byte[]> messages)
    {
        foreach (var message in messages)
        {
            _outgoing.Writer.TryWrite((partition, message));
        }
    }

    private async Task ApplyAsync(int partition, SharedState shared)
    {
        // A partition that moves is told again by its next owner: nothing waits for it.
        using var limit = new CancellationTokenSource(Interval, time);
        try
        {
            await work.RunAsync(partition, () =>
            {
                if (shared.Fence >= _highest[partition])
                {
                    _highest[partition] = shared.Fence;
                    store.ApplyShared(partition, shared, time.GetUtcNow());
                }
            }, limit.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The next complete message says it again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            StateLog.SharedNotApplied(logger, partition, ex);
        }
    }
}
