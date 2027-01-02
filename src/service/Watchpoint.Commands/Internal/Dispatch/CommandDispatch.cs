using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Watchpoint.Commands.Contracts;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal.Dispatch;

/// <summary>Receives the commands the processor moved to <c>Queued</c> and the end of a partition's recovery.</summary>
internal interface ICommandQueueSink
{
    /// <summary>A command became <c>Queued</c> (on the worker of its partition: must not block).</summary>
    /// <param name="command">The command.</param>
    /// <param name="followed">Whether another node runs the partition.</param>
    void Queued(Command command, bool followed);

    /// <summary>A queued command came from a snapshot (on the worker of its partition, before the replay: must not block).</summary>
    void Restored(Command command);

    /// <summary>The time passed in a partition this node runs (on its worker: must not block).</summary>
    void Tick(ICommandEmitter emitter);

    /// <summary>The partition is recovered (on its worker: must not block).</summary>
    void Recovered(int partition);
}

/// <summary>
/// Routes queued commands to the <see cref="ConnectionDispatcher"/> of their device's connection, one per connection,
/// created on first use (spec CMD §7), and applies the recovery rules of CMD §8 when a partition is recovered.
/// </summary>
internal sealed class CommandDispatch : ICommandQueueSink, IOutsideWork, IAsyncDisposable
{
    /// <summary>How long after its timeout an outcome may still come from the node that sent a command.</summary>
    private static readonly TimeSpan _outcomeGrace = TimeSpan.FromSeconds(60);

    /// <summary>How long after its expiry a queued command is left to the node with its queue.</summary>
    private static readonly TimeSpan _expiryGrace = TimeSpan.FromSeconds(10);

    /// <summary>How long a stop waits: as long as the connectors let the commands under way end (IRT §7.2), and 2 s for the notes.</summary>
    internal static readonly TimeSpan FinishWithin = TimeSpan.FromSeconds(7);

    private readonly ConcurrentDictionary<ConnectionId, ConnectionDispatcher> _dispatchers = new();
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatchServices _s;
    private readonly ITypeCatalog _types;
    private volatile bool _ending;
    private int _disposed;

    public CommandDispatch(DispatchServices services, ITypeCatalog types, CommandMetrics metrics)
    {
        _s = services;
        _types = types;
        _s.Connections.StateChanged += OnStateChanged;
        if (_s.Ownership.IsClustered)
        {
            _s.Ownership.Changed += OnOwnershipChanged;
        }

        _s.Processor.Sink = this;
        metrics.ObserveQueue(Measure);
    }

    public string Name => "Commands";

    /// <summary>No queued command is sent any more, and none ends because its connection stops with the node: it waits for the recovery (CMD §8).</summary>
    public void BeginNothing()
    {
        _ending = true;
        foreach (var dispatcher in _dispatchers.Values)
        {
            dispatcher.End();
        }
    }

    /// <summary>Waits until every command that was sent has its outcome in the pipeline.</summary>
    public async Task FinishAsync(CancellationToken ct)
    {
        BeginNothing(); // also one that was made just now
        using var over = new CancellationTokenSource(FinishWithin, _s.Time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, over.Token);
        await Task.WhenAll(_dispatchers.Values.Select(d => d.IdleAsync(either.Token))).ConfigureAwait(false);
    }

    /// <summary>The dispatcher of a connection, if it has one yet.</summary>
    public ConnectionDispatcher? Of(ConnectionId connection) => _dispatchers.GetValueOrDefault(connection);

    public void Queued(Command command, bool followed)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_ending || Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        if (_s.ConnectionOf(command.Target) is not { } connection)
        {
            if (!followed)
            {
                // The device (or its server) was deleted: the command can never be dispatched.
                Run(Partitioning.Of(command.Target), emitter => FailMissing(emitter, command.Id));
            }

            return;
        }

        // The queue is where the connection runs (CMD §7.2), whichever node runs the partition.
        if (_s.Ownership.OwnsConnection(connection))
        {
            _dispatchers.GetOrAdd(connection, c => new ConnectionDispatcher(c, _s)).Enqueue(command);
        }
    }

    public void Restored(Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_s.Ownership.IsClustered && !_s.Ownership.OwnsPartition(Partitioning.Of(command.Target)))
        {
            Queued(command, followed: true);
        }
    }

    /// <summary>
    /// In a cluster the queue of a command and its partition can be on different nodes. The one with the partition looks after the commands
    /// that no node with the connection looks after any more (CMD §8).
    /// </summary>
    public void Tick(ICommandEmitter emitter)
    {
        ArgumentNullException.ThrowIfNull(emitter);
        if (!_s.Ownership.IsClustered)
        {
            return;
        }

        var store = _s.Processor.Store(emitter.Partition);
        foreach (var command in store.Commands)
        {
            if (command.State == CommandState.Dispatched)
            {
                Settle(emitter, store, command);
            }
            else if (command.State == CommandState.Queued)
            {
                EndUnattended(emitter, store, command);
            }
        }
    }

    /// <summary>
    /// CMD §8 on a recovered partition: <c>Queued</c> commands are queued again in priority order; a <c>Dispatched</c>
    /// command without outcome is queued again as attempt 2 when its definition is idempotent and it was the first attempt,
    /// otherwise it fails with <c>commands.outcome_unknown</c>; <c>AwaitingApproval</c> commands keep waiting (expiry applies).
    /// A <c>Requested</c> command, whose node ended between its two first records, gets the second one.
    /// </summary>
    public void Recovered(int partition) => Run(partition, emitter =>
    {
        var store = _s.Processor.Store(partition);
        var queued = new List<Command>();
        foreach (var command in store.Commands)
        {
            if (command.State == CommandState.Queued)
            {
                queued.Add(command);
            }
            else if (command.State == CommandState.Dispatched)
            {
                Settle(emitter, store, command);
            }
            else if (command.State == CommandState.Requested)
            {
                emitter.Emit(_s.Codec.FirstState(command, emitter.Now));
            }
        }

        foreach (var command in queued.OrderBy(c => c.Priority).ThenBy(c => c.QueuedAt ?? c.RequestedAt))
        {
            Queued(command, followed: false);
        }

        // CMD §9: an expected effect that became visible while the node was down or during the replay.
        _s.Processor.CheckWatchers(emitter);
    });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _s.Connections.StateChanged -= OnStateChanged;
        if (_s.Ownership.IsClustered)
        {
            _s.Ownership.Changed -= OnOwnershipChanged;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_background.Keys).ConfigureAwait(false);
        foreach (var dispatcher in _dispatchers.Values)
        {
            await dispatcher.DisposeAsync().ConfigureAwait(false);
        }

        _stop.Dispose();
    }

    /// <summary>
    /// CMD §8 for a command that was sent and has no outcome. In a cluster the node that sent it may be there and report it: it is left
    /// alone while the connection has the token it was sent with, unless its time is over by far.
    /// </summary>
    private void Settle(ICommandEmitter emitter, PendingCommandStore store, Command command)
    {
        var again = Idempotent(command) && command.Attempt == 1;
        if (_s.Ownership.IsClustered)
        {
            var moved = _s.ConnectionOf(command.Target) is { } connection && _s.Ownership.ConnectionFence(connection) > (command.Fence ?? 0);
            var overdue = command.DispatchedAt + command.Timeout + _outcomeGrace <= emitter.Now;
            if (!moved && !overdue)
            {
                return;
            }

            again &= moved && !overdue;
            if (!store.TryEnd(command.Id, emitter.Now))
            {
                return;
            }
        }

        emitter.Emit(again
            ? _s.Codec.Envelope(CommandRecordKinds.Queued, command, new CommandQueuedBody(command.Id, command.Priority, 2), emitter.Now)
            : _s.Codec.Envelope(CommandRecordKinds.Failed, command,
                new CommandFailedBody(command.Id, DispatchServices.Failure(FailureCategory.Conflict, CommandErrors.OutcomeUnknown())), emitter.Now));
    }

    /// <summary>A queued command whose connection no node runs, or is not looked after in time: CMD §7 steps 2 and 3.</summary>
    private void EndUnattended(ICommandEmitter emitter, PendingCommandStore store, Command command)
    {
        if (_s.ConnectionOf(command.Target) is not { } connection)
        {
            FailMissing(emitter, command.Id);
            return;
        }

        var attended = _s.Ownership.ConnectionFence(connection) is not null;
        var state = _s.Connections.State(connection);
        if (command.ExpiresAt + (attended ? _expiryGrace : TimeSpan.Zero) <= emitter.Now)
        {
            if (store.TryEnd(command.Id, emitter.Now))
            {
                emitter.Emit(_s.Codec.Envelope(CommandRecordKinds.Expired, command, new CommandByBody(command.Id, null), emitter.Now));
            }
        }
        else if (!attended && state == Integrations.Contracts.ConnectionState.Disabled && _s.FailsFast(command, state) && store.TryEnd(command.Id, emitter.Now))
        {
            var failure = DispatchServices.Failure(FailureCategory.ConnectionDown, CommandErrors.ConnectionDown(state.ToString()));
            emitter.Emit(_s.Codec.Envelope(CommandRecordKinds.Failed, command, new CommandFailedBody(command.Id, failure), emitter.Now));
        }
    }

    private bool Idempotent(Command command) =>
        _s.Registry.GetDevice(command.Target).TryGetValue(out var device, out _)
        && _types.Get(device.Type).TryGetValue(out var type, out _)
        && type.Commands.TryGetValue(command.Path, out var definition)
        && definition.Idempotent;

    private void FailMissing(ICommandEmitter emitter, CommandId id)
    {
        if (_s.Processor.Find(emitter.Partition, id) is { State: CommandState.Queued } command)
        {
            var failure = DispatchServices.Failure(FailureCategory.InvalidState, CommandErrors.TargetNotFound(command.Target));
            emitter.Emit(_s.Codec.Envelope(CommandRecordKinds.Failed, command, new CommandFailedBody(command.Id, failure), emitter.Now));
        }
    }

    /// <summary>Posted work started from a partition worker: never awaited there, tracked until it ends.</summary>
    private void Run(int partition, Action<ICommandEmitter> work)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await _s.Partitions.RunAsync(partition, emitter =>
                {
                    work(emitter);
                    return true;
                }, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // Node stopping.
            }
            catch (PipelineException ex) when (ex.Error.Code.Value == PipelineErrors.PartitionNotOwnedCode)
            {
                // The partition moved to another node meanwhile: its recovery there does this work (spec CLU §7).
            }
            catch (Exception ex)
            {
                CommandsLog.DispatchFailed(_s.Logger, ex, Guid.Empty);
            }
        });
        _background.TryAdd(task, 0);
        _ = task.ContinueWith(t => _background.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void OnStateChanged(object? sender, ConnectionId connection) => Of(connection)?.Signal();

    /// <summary>The queue follows the connection: a gained one gets every queued command of its devices, a lost one is emptied.</summary>
    private void OnOwnershipChanged(WorkOwnershipChange change)
    {
        if (change.Work.IsPartition)
        {
            return; // PIP recovers a gained one; the commands of a lost one stay in the queue of their connection
        }

        var connection = change.Work.Connection;
        if (!change.Gained)
        {
            Of(connection)?.Signal();
            return;
        }

        var now = _s.Time.GetUtcNow();
        foreach (var command in _s.Processor.Directory.All(now).Where(c => c.State == CommandState.Queued && _s.ConnectionOf(c.Target) == connection)
            .OrderBy(c => c.Priority).ThenBy(c => c.QueuedAt ?? c.RequestedAt))
        {
            Queued(command, followed: true);
        }
    }

    private IEnumerable<Measurement<int>> Measure()
    {
        foreach (var dispatcher in _dispatchers.Values)
        {
            foreach (var priority in Enum.GetValues<Contracts.CommandPriority>())
            {
                yield return new Measurement<int>(dispatcher.Queued(priority),
                    new KeyValuePair<string, object?>("connection", dispatcher.Connection.Value),
                    new KeyValuePair<string, object?>("priority", priority.ToString()));
            }
        }
    }
}
