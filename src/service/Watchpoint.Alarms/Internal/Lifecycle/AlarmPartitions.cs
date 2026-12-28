using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>What the lifecycle needs from a partition worker: its number, the time, and a way to append follow-up records.</summary>
internal interface IAlarmEmitter
{
    /// <summary>Gets the partition.</summary>
    int Partition { get; }

    /// <summary>Gets the time of the call.</summary>
    DateTimeOffset Now { get; }

    /// <summary>Appends a record to the partition after the current batch.</summary>
    /// <param name="record">The record.</param>
    void Emit(LogEnvelope record);

    /// <summary>Gets a value indicating whether the partition replays its log (recovery): no side effects then.</summary>
    bool IsRecovering => false;

    /// <summary>Enqueues slow work after the records of this call (spec PIP §9); ignored during a replay.</summary>
    /// <param name="effect">The side effect.</param>
    void EnqueueSideEffect(SideEffect effect)
    {
    }
}

/// <summary>Runs work on the worker of a partition (spec ALM §7.2: operator actions are serialised with the evaluation).</summary>
internal interface IAlarmPartitions
{
    /// <summary>Runs <paramref name="work"/> on the partition worker.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="partition">The partition.</param>
    /// <param name="work">The work.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>The result.</returns>
    Task<T> RunAsync<T>(int partition, Func<IAlarmEmitter, T> work, CancellationToken ct);

    /// <summary>Runs work on the alarms this node holds of a partition, whichever node runs it (spec PIP §7.5); it emits nothing.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="work">The work.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    Task RunLocalAsync(int partition, Action work, CancellationToken ct) => RunAsync(partition, _ =>
    {
        work();
        return true;
    }, ct);
}

/// <summary>An emitter over a pipeline partition context.</summary>
/// <param name="context">The context.</param>
internal sealed class PartitionEmitter(PartitionContext context) : IAlarmEmitter
{
    /// <inheritdoc />
    public int Partition => context.Partition;

    /// <inheritdoc />
    public DateTimeOffset Now => context.Now;

    /// <inheritdoc />
    public void Emit(LogEnvelope record) => context.Emit(record);

    /// <inheritdoc/>
    public bool IsRecovering => context.IsRecovering;

    public void EnqueueSideEffect(SideEffect effect) => context.EnqueueSideEffect(effect);
}

/// <summary><see cref="IAlarmPartitions"/> over the pipeline's partition dispatcher.</summary>
/// <param name="dispatcher">The dispatcher.</param>
internal sealed class PipelineAlarmPartitions(IPartitionDispatcher dispatcher) : IAlarmPartitions
{
    /// <inheritdoc />
    public async Task<T> RunAsync<T>(int partition, Func<IAlarmEmitter, T> work, CancellationToken ct) =>
        await dispatcher.InvokeAsync(partition, context => ValueTask.FromResult(work(new PartitionEmitter(context))), ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task RunLocalAsync(int partition, Action work, CancellationToken ct) =>
        await dispatcher.PostLocalAsync(partition, _ =>
        {
            work();
            return ValueTask.CompletedTask;
        }, ct).ConfigureAwait(false);
}

/// <summary>The sink of the alarm subscriber: hands the partition worker's calls to the <see cref="AlarmRuntime"/>.</summary>
/// <param name="runtime">The alarms.</param>
internal sealed class RuntimeSink(AlarmRuntime runtime) : IAlarmRequestSink
{
    /// <inheritdoc />
    public void Handle(PartitionContext context, IReadOnlyList<AlarmRequest> requests) => runtime.Handle(new PartitionEmitter(context), requests);

    /// <inheritdoc />
    public void Tick(PartitionContext context) => runtime.Tick(new PartitionEmitter(context));

    /// <inheritdoc />
    public void Replay(PartitionContext context, LogRecord record) => runtime.Replay(context.Partition, record);

    /// <inheritdoc />
    public void Follow(PartitionContext context, LogRecord record) => runtime.Follow(context.Partition, record);

    /// <inheritdoc />
    public void Written(PartitionContext context, LogRecord record) => runtime.Written(context.Partition, record.Envelope);

    /// <inheritdoc />
    public void Following(int partition)
    {
        runtime.TakeBack(partition);
        runtime.Complete(partition);
    }

    /// <inheritdoc />
    public void FollowedTick(PartitionContext context) => runtime.Partition(context.Partition).Forget(context.Now - AlarmRuntime.ClosedCache);

    /// <inheritdoc />
    public void Recovered(IReadOnlyCollection<int> partitions)
    {
        runtime.OnRecovered();
        foreach (var partition in partitions)
        {
            runtime.Complete(partition);
        }
    }
}
