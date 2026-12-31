using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using ConnectorPriority = Watchpoint.Integration.Abstractions.Model.CommandPriority;

namespace Watchpoint.Commands.Internal.Dispatch;

/// <summary>
/// Dispatches the queued commands of one connection (spec CMD §7): highest priority first, one in-flight command per
/// device, at most <c>Commands:MaxInFlightPerConnection</c> in flight, <c>NotBefore</c> and expiry respected, fail fast
/// while the connection is down. Every record is written by the node that runs the target's partition (§7.2), which looks at the
/// command there, so a command cancelled or expired meanwhile is never sent. A partition without an owner holds up only its own commands.
/// </summary>
internal sealed class ConnectionDispatcher : IAsyncDisposable
{
    /// <summary>How often a queue whose commands wait for the rights looks again.</summary>
    private static readonly TimeSpan _rightsRetry = TimeSpan.FromSeconds(2);

    /// <summary>After this time a partition that does not answer holds no place among the commands in flight any more.</summary>
    internal static readonly TimeSpan AnswerWithin = TimeSpan.FromMilliseconds(500);

    /// <summary>How long after the first question a command may still be sent; its owner gives it up later than that (CMD §8).</summary>
    internal static readonly TimeSpan SendWithin = TimeSpan.FromSeconds(30);

    /// <summary>The pause before a partition that did not answer is asked again.</summary>
    internal static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(1);

    private readonly DispatchServices _s;
    private readonly Lock _gate = new();
    private readonly PriorityCommandQueue _queue = new();
    private readonly DeviceLocks _locks = new();
    private readonly HashSet<Task> _running = [];

    /// <summary>The commands taken from the queue, by their attempt.</summary>
    private readonly Dictionary<CommandId, int> _taken = [];

    /// <summary>The question whose answer did not come: it is asked again with the same id, so that it is answered once.
    /// Not with another token: what the old one began is settled by the owner (CMD §8).</summary>
    private readonly Dictionary<CommandId, (Guid Id, ulong? Fence, DateTimeOffset At)> _asked = [];

    /// <summary>The partitions that did not answer, and when to ask them again; one command at a time, <see langword="null"/> while it is asked.</summary>
    private readonly Dictionary<int, DateTimeOffset?> _silent = [];

    /// <summary>The commands that may be sent and wait for a place, because the answer came late.</summary>
    private readonly Queue<Dispatched> _late = [];
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _inFlight;
    private int _starting;
    private volatile bool _ending;

    public ConnectionDispatcher(ConnectionId connection, DispatchServices services)
    {
        Connection = connection;
        _s = services;
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    public ConnectionId Connection { get; }

    public int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _inFlight;
            }
        }
    }

    /// <summary>The number of queued commands of a priority (metric <c>watchpoint.commands.queue</c>).</summary>
    public int Queued(Contracts.CommandPriority priority)
    {
        lock (_gate)
        {
            return _queue.CountOf(priority);
        }
    }

    /// <summary>Queues a command (a <c>command.queued</c> or <c>command.approved</c> record was applied, or recovery).</summary>
    public void Enqueue(Command command)
    {
        lock (_gate)
        {
            if (_taken.TryGetValue(command.Id, out var attempt) && attempt >= command.Attempt)
            {
                return;
            }

            _queue.Enqueue(command);
        }

        Signal();
    }

    /// <summary>Wakes the loop: the queue, a lock or the connection state changed.</summary>
    public void Signal()
    {
        try
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
        catch (ObjectDisposedException)
        {
            // Stopped.
        }
    }

    /// <summary>The node stops: nothing is taken from the queue any more, and a command that is written down as sent and was not goes back into it.</summary>
    public void End()
    {
        _ending = true;
        Signal();
    }

    /// <summary>Waits until no command is under way and every outcome is handed over. Call <see cref="End"/> first.</summary>
    public async Task IdleAsync(CancellationToken ct)
    {
        while (true)
        {
            Task[] running;
            lock (_gate)
            {
                if (_running.Count == 0 && Volatile.Read(ref _starting) == 0 && _late.Count == 0)
                {
                    return;
                }

                running = [.. _running];
            }

            if (running.Length > 0)
            {
                await Task.WhenAll(running).WaitAsync(ct).ConfigureAwait(false);
            }

            await Task.Delay(1, ct).ConfigureAwait(false); // one that ends may start another
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        while (true)
        {
            Task[] running;
            lock (_gate)
            {
                running = [.. _running];
            }

            if (running.Length == 0)
            {
                break;
            }

            await Task.WhenAll(running).ConfigureAwait(false); // one that ends may have started another
        }

        _stop.Dispose();
        _signal.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            DateTimeOffset? wake;
            try
            {
                wake = Pump(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CommandsLog.DispatchFailed(_s.Logger, ex, Connection.Value);
                wake = _s.Time.GetUtcNow() + TimeSpan.FromSeconds(1);
            }

            try
            {
                if (wake is { } at)
                {
                    var delay = at - _s.Time.GetUtcNow();
                    if (delay > TimeSpan.Zero)
                    {
                        await WaitSignalAsync(_s.Time, delay, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>Waits for a signal or for <paramref name="delay"/> on <paramref name="time"/>, whichever comes first.</summary>
    private async Task WaitSignalAsync(TimeProvider time, TimeSpan delay, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signalled = _signal.WaitAsync(linked.Token);
        var elapsed = Task.Delay(delay, time, linked.Token);
        await Task.WhenAny(signalled, elapsed).ConfigureAwait(false);
        await linked.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(signalled, elapsed).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The other wait, cancelled.
        }

        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Starts what can start now; returns when to look again if nothing signals before (a <c>NotBefore</c> or an expiry).</summary>
    private DateTimeOffset? Pump(CancellationToken ct)
    {
        var now = _s.Time.GetUtcNow();
        var state = _s.Connections.State(Connection);
        var connected = state is ConnectionState.Connected or ConnectionState.Degraded;
        var upgrading = !connected && _s.Connections.Upgrading(Connection);
        DateTimeOffset? wake = null;
        var starts = new List<Func<Task>>();
        lock (_gate)
        {
            while (_inFlight < _s.Options.MaxInFlightPerConnection && _late.TryDequeue(out var late))
            {
                _inFlight++;
                starts.Add(() => SendAsync([late], ct));
            }

            if (_ending)
            {
                // Node stopping: what waits is settled by the recovery (CMD §8).
            }
            else if (!_s.Ownership.OwnsConnection(Connection))
            {
                // Another node has the connection now, and the queue (§7.2).
                _queue.Clear();
                _asked.Clear();
                _silent.Clear();
            }
            else if (!connected)
            {
                // CMD §7 steps 2–3 while the connection is down: expire, fail fast, or keep waiting until expiry.
                foreach (var command in _queue.ToList())
                {
                    if (command.ExpiresAt > now && !_s.FailsFast(command, state, upgrading))
                    {
                        wake = Earliest(wake, command.ExpiresAt);
                    }
                    else if (_silent.TryGetValue(Partitioning.Of(command.Target), out var again) && (again is null || again > now))
                    {
                        wake = again is { } at ? Earliest(wake, at) : wake;
                    }
                    else
                    {
                        // The device is not needed: it may still have another command in flight.
                        _queue.Remove(command.Id);
                        _taken[command.Id] = command.Attempt;
                        starts.Add(() => EndQueuedAsync(command, state, upgrading, ct));
                    }
                }
            }
            else
            {
                var unconfirmed = _s.Rights.Unconfirmed; // once: what waits now is looked at again
                Start(now, unconfirmed, starts, ct);
                wake = NextWake(now, unconfirmed);
            }

            Interlocked.Add(ref _starting, starts.Count);
        }

        // Started outside the lock: posted work may complete synchronously and call back into this dispatcher.
        foreach (var start in starts)
        {
            Track(Task.Run(start, CancellationToken.None));
            Interlocked.Decrement(ref _starting);
        }

        return wake;
    }

    private void Start(DateTimeOffset now, bool unconfirmed, List<Func<Task>> starts, CancellationToken ct)
    {
        // One that waits for the rights still goes on when its time is over: then it expires (Begin).
        bool Ready(Command c) => !_locks.IsLocked(c.Target) && (c.NotBefore is not { } notBefore || notBefore <= now) && (!unconfirmed || c.ExpiresAt <= now || !CommandRights.OfAPerson(c));
        bool Heard(Command c) => !_silent.ContainsKey(Partitioning.Of(c.Target)) && Ready(c);
        foreach (var partition in _silent.Where(s => s.Value <= now).Select(s => s.Key).ToList())
        {
            if (_queue.TakeFirst(c => Partitioning.Of(c.Target) == partition && Ready(c)) is { } probe)
            {
                _silent[partition] = null;
                Take(probe);
                starts.Add(() => LateAsync(probe, BeginAsync(probe, ct), ct));
            }
        }

        while (_inFlight < _s.Options.MaxInFlightPerConnection && _queue.TakeFirst(Heard) is { } next)
        {
            Take(next);
            _inFlight++;
            var batch = new List<Command> { next };

            // CMD §10: the queued children of the same group go in one batch (one in-flight slot) when the command is
            // batchable and the connector executes batches.
            if (next.GroupId is { } group && _s.Options.BatchSize > 1 && !DispatchServices.MovesCamera(next) && _s.Batchable(next) && _s.Channel.SupportsBatch(Connection))
            {
                while (batch.Count < _s.Options.BatchSize
                    && _queue.TakeFirst(c => c.GroupId == group && c.Path == next.Path && Heard(c)) is { } mate)
                {
                    Take(mate);
                    batch.Add(mate);
                }
            }

            starts.Add(() => DispatchAsync(batch, ct));
        }
    }

    /// <summary>Marks a command as in work (under the lock).</summary>
    private void Take(Command command)
    {
        _queue.Remove(command.Id);
        _locks.TryLock(command.Target);
        _taken[command.Id] = command.Attempt;
    }

    /// <summary>When something in the queue may start that nothing signals: its <c>NotBefore</c>, or the rights that could not be read.</summary>
    private DateTimeOffset? NextWake(DateTimeOffset now, bool unconfirmed)
    {
        DateTimeOffset? wake = null;
        foreach (var waiting in _queue.ToList())
        {
            if (_silent.TryGetValue(Partitioning.Of(waiting.Target), out var again) && again is { } at && at > now)
            {
                wake = Earliest(wake, at);
            }

            if (waiting.NotBefore is { } notBefore && notBefore > now)
            {
                wake = Earliest(wake, notBefore);
            }
            else if (unconfirmed && CommandRights.OfAPerson(waiting))
            {
                wake = Earliest(wake, now + _rightsRetry); // nothing signals when the rights are read again
            }
        }

        return wake;
    }

    private static DateTimeOffset Earliest(DateTimeOffset? current, DateTimeOffset candidate) =>
        current is { } c && c <= candidate ? c : candidate;

    private void Track(Task task)
    {
        lock (_gate)
        {
            _running.Add(task);
        }

        _ = task.ContinueWith(
            t =>
            {
                lock (_gate)
                {
                    _running.Remove(t);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Expires or fails a command that was not sent, while the connection is down.</summary>
    private async Task EndQueuedAsync(Command queued, ConnectionState state, bool upgrading, CancellationToken ct)
    {
        var ended = false;
        try
        {
            var expired = queued.ExpiresAt <= _s.Time.GetUtcNow();
            await AskAsync(queued, Guid.NewGuid(), Step(queued, expired ? CommandRecordKinds.Expired : CommandRecordKinds.Failed) with
            {
                Failure = expired ? null : DispatchServices.Failure(FailureCategory.ConnectionDown,
                    upgrading ? CommandErrors.ConnectionUpgrading() : CommandErrors.ConnectionDown(state.ToString())),
            }, ct).ConfigureAwait(false);
            ended = true;
        }
        catch (PipelineException ex) when (CommandWaiters.IsUnanswered(ex))
        {
            HandedOver(queued);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Node stopping: the command stays queued for the recovery (CMD §8).
        }
        catch (Exception ex)
        {
            ended = true;
            CommandsLog.DispatchFailed(_s.Logger, ex, Connection.Value);
        }
        finally
        {
            Release(queued, ended, locked: false);
        }
    }

    /// <summary>CMD §7 steps 2 and 4–6 for commands whose devices are locked for them: one, or a batch of children of one group (CMD §10).</summary>
    private async Task DispatchAsync(List<Command> batch, CancellationToken ct)
    {
        var begins = batch.ConvertAll(c => BeginAsync(c, ct));
        await Task.WhenAny(Task.WhenAll(begins), PatienceAsync(ct)).ConfigureAwait(false);
        var started = new List<Dispatched>();
        for (var i = 0; i < batch.Count; i++)
        {
            if (!begins[i].IsCompleted)
            {
                // Its owner is slow or gone: the others do not wait for it.
                var (command, begin) = (batch[i], begins[i]);
                lock (_gate)
                {
                    _silent[Partitioning.Of(command.Target)] = null;
                }

                Track(LateAsync(command, begin, ct));
            }
            else
            {
                var (answered, go) = await begins[i].ConfigureAwait(false);
                if (go is null)
                {
                    Release(batch[i], answered);
                }
                else
                {
                    started.Add(go);
                }
            }
        }

        await SendAsync(started, ct).ConfigureAwait(false);
    }

    /// <summary>A command whose partition answers late: it is sent when there is a place.</summary>
    private async Task LateAsync(Command command, Task<(bool Answered, Dispatched? Go)> begin, CancellationToken ct)
    {
        var (answered, go) = await begin.ConfigureAwait(false);
        if (go is null || ct.IsCancellationRequested)
        {
            Release(command, answered);
            return;
        }

        lock (_gate)
        {
            _silent.Remove(Partitioning.Of(command.Target));
            _late.Enqueue(go);
        }

        Signal();
    }

    /// <summary>Gives the place of commands in flight back, after sending those that may be sent.</summary>
    private async Task SendAsync(List<Dispatched> started, CancellationToken ct)
    {
        try
        {
            var now = _s.Time.GetUtcNow();
            var ended = started.FindAll(d => d.Unsent is not null || d.SendBefore <= now);
            var toSend = started.Except(ended).Select(d => d with { At = now }).ToList();
            await Task.WhenAll(ended.Select(d => RecordAsync(d, d.Unsent ?? Step(d.Command, CommandRecordKinds.TimedOut), ct))).ConfigureAwait(false);
            if (_ending)
            {
                // Node stopping: written down as sent, and not sent.
                await Task.WhenAll(toSend.Select(d => RecordAsync(d, Step(d.Command, CommandRecordKinds.Queued), ct))).ConfigureAwait(false);
            }
            else if (toSend.Count == 1)
            {
                await RecordAsync(toSend[0], await ExecuteAsync(toSend[0], ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            }
            else if (toSend.Count > 1)
            {
                var outcomes = await ExecuteBatchAsync(toSend, ct).ConfigureAwait(false);
                await Task.WhenAll(toSend.Select((dispatched, i) => RecordAsync(dispatched, outcomes[i], ct))).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Node stopping: a command without outcome is settled by the recovery (CMD §8).
        }
        catch (Exception ex)
        {
            CommandsLog.DispatchFailed(_s.Logger, ex, Connection.Value);
        }
        finally
        {
            lock (_gate)
            {
                _inFlight--;
            }

            started.ForEach(d => Release(d.Command, answered: true));
            Signal();
        }
    }

    /// <summary>Ends the work on a command; one whose partition did not answer goes back to where it was in the queue.</summary>
    private void Release(Command command, bool answered, bool locked = true)
    {
        lock (_gate)
        {
            var partition = Partitioning.Of(command.Target);
            if (locked)
            {
                _locks.Unlock(command.Target);
            }

            _taken.Remove(command.Id);
            if (answered)
            {
                _asked.Remove(command.Id);
                _silent.Remove(partition);
            }
            else
            {
                _silent[partition] = _s.Time.GetUtcNow() + AskAgain;
                _queue.EnqueueFirst(command);
            }
        }

        Signal();
    }

    /// <summary>CMD §7 step 4: asks the node that runs the partition whether the command may be sent. It writes <c>command.dispatched</c> first.</summary>
    private async Task<(bool Answered, Dispatched? Go)> BeginAsync(Command queued, CancellationToken ct)
    {
        var fence = _s.Ownership.ConnectionFence(Connection);
        if (!_s.Ownership.OwnsConnection(Connection))
        {
            return (false, null); // it moved just now: the queue is emptied next
        }

        (Guid Id, ulong? Fence, DateTimeOffset At) asked;
        lock (_gate)
        {
            if (!_asked.TryGetValue(queued.Id, out asked) || asked.Fence != fence)
            {
                _asked[queued.Id] = asked = (Guid.NewGuid(), fence, _s.Time.GetUtcNow());
            }
        }

        try
        {
            var handle = _s.Handle(queued.Target);
            var refusal = handle is null ? null : _s.Rights.RefusalOf(queued);
            var step = Step(queued, CommandRecordKinds.Dispatched) with
            {
                Fence = fence,
                Failure = handle is null ? DispatchServices.Failure(FailureCategory.InvalidState, CommandErrors.TargetNotFound(queued.Target)) : null,
                Refusal = refusal is null ? null : OperationError.From(refusal),
            };
            if (!await AskAsync(queued, asked.Id, step, ct).ConfigureAwait(false))
            {
                return (true, null);
            }

            // An earlier question was answered with yes, and since then the device or the right is gone.
            var failure = step.Failure ?? (refusal is null ? null : DispatchServices.Failure(FailureCategory.InvalidState, refusal));
            var until = asked.At + SendWithin;
            return (true, new Dispatched(queued, handle!, asked.At, fence, queued.ExpiresAt < until ? queued.ExpiresAt : until)
            {
                Unsent = failure is null ? null : Step(queued, CommandRecordKinds.Failed) with { Failure = failure },
            });
        }
        catch (PipelineException ex) when (CommandWaiters.IsUnanswered(ex))
        {
            HandedOver(queued);
            return (false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, null); // node stopping: the recovery goes on with it (CMD §8)
        }
        catch (Exception ex)
        {
            CommandsLog.DispatchFailed(_s.Logger, ex, Connection.Value);
            return (true, null);
        }
    }

    /// <summary>Ends when a partition has been silent for too long. A single node runs them all: there is nobody else to go on with.</summary>
    private Task PatienceAsync(CancellationToken ct) => Task.Delay(_s.Ownership.IsClustered ? AnswerWithin : Timeout.InfiniteTimeSpan, _s.Time, ct);

    private void HandedOver(Command command)
    {
        var partition = Partitioning.Of(command.Target);
        CommandsLog.HandedOver(_s.Logger, command.Id.Value, partition);
    }

    private DispatchStep Step(Command command, string kind) => new(command.Id, Connection, _s.Ownership.ConnectionFence(Connection), command.Attempt, kind);

    /// <summary>One step at the node that runs the partition; when it may be sent, that is in the log.</summary>
    private async Task<bool> AskAsync(Command command, Guid id, DispatchStep step, CancellationToken ct)
    {
        var record = DispatchOperationHandler.SentRecord(id, command.Id);
        var written = _s.Waiters.Register(record);
        try
        {
            var result = await _s.Operations.InvokeAsync(Partitioning.Of(command.Target), DispatchOperationHandler.OperationName, id,
                JsonSerializer.SerializeToUtf8Bytes(step, CommandRecordCodec.Info<DispatchStep>()), ct).ConfigureAwait(false);
            var go = JsonSerializer.Deserialize(result.Body.Span, CommandRecordCodec.Info<DispatchAnswer>())!.Go;
            if (go && !_s.Ownership.IsClustered)
            {
                await written.WaitAsync(ct).ConfigureAwait(false); // on a single node the answer comes before the record is stored
            }

            return go;
        }
        finally
        {
            _s.Waiters.Forget(record);
        }
    }

    /// <summary>
    /// Has the outcome of a command recorded. Without an answer it is repeated for as long as a repeat is recognised, but the next commands do not
    /// wait for that.
    /// </summary>
    private async Task RecordAsync(Dispatched dispatched, DispatchStep outcome, CancellationToken ct)
    {
        var recorded = RecordUntilAnsweredAsync(dispatched, outcome with { Fence = dispatched.Fence, Sent = true }, ct);
        if (await Task.WhenAny(recorded, PatienceAsync(ct)).ConfigureAwait(false) != recorded)
        {
            Track(recorded);
        }
    }

    private async Task RecordUntilAnsweredAsync(Dispatched dispatched, DispatchStep outcome, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var started = _s.Time.GetTimestamp();
        try
        {
            while (_s.Time.GetElapsedTime(started) < PartitionOperation.Remembered)
            {
                try
                {
                    await AskAsync(dispatched.Command, id, outcome, ct).ConfigureAwait(false);
                    return;
                }
                catch (PipelineException ex) when (CommandWaiters.IsUnanswered(ex))
                {
                    HandedOver(dispatched.Command);
                }

                await Task.Delay(AskAgain, _s.Time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Node stopping: settled by the recovery (CMD §8).
        }
        catch (Exception ex)
        {
            CommandsLog.DispatchFailed(_s.Logger, ex, Connection.Value);
        }
    }

    /// <summary>One connector call for a batch; the deadline is the earliest of the children's.</summary>
    private async Task<IReadOnlyList<DispatchStep>> ExecuteBatchAsync(List<Dispatched> batch, CancellationToken ct)
    {
        var started = _s.Time.GetTimestamp();
        var requests = batch.Select(Request).ToList();
        var timeout = batch.Min(d => d.Command.Timeout);
        using var deadline = new CancellationTokenSource(timeout, _s.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        IReadOnlyList<ConnectorCommandResult> results;
        try
        {
            var call = _s.Channel.ExecuteBatchAsync(Connection, requests, batch.Min(d => d.Fence), linked.Token).AsTask();
            ObserveLate(call);
            results = await call.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [.. batch.Select(d => Step(d.Command, CommandRecordKinds.TimedOut))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CommandsLog.ConnectorThrew(_s.Logger, ex, batch[0].Command.Id.Value);
            return [.. batch.Select(d => ConnectorThrew(d.Command))];
        }

        if (results.Count != batch.Count)
        {
            CommandsLog.ConnectorThrew(_s.Logger, new InvalidOperationException($"{results.Count} results for {batch.Count} commands"), batch[0].Command.Id.Value);
            return [.. batch.Select(d => ConnectorThrew(d.Command))];
        }

        var duration = (long)_s.Time.GetElapsedTime(started).TotalMilliseconds;
        return [.. batch.Select((d, i) => Map(d.Command, results[i], duration))];
    }

    private ConnectorCommand Request(Dispatched dispatched)
    {
        var command = dispatched.Command;
        return new ConnectorCommand(command.Id.Value, dispatched.Handle, command.Path.Value, command.Arguments,
            dispatched.At + command.Timeout, command.Attempt, (ConnectorPriority)(int)command.Priority);
    }

    private DispatchStep ConnectorThrew(Command command) =>
        Step(command, CommandRecordKinds.Failed) with { Failure = DispatchServices.Failure(FailureCategory.InternalError, CommandErrors.ConnectorFailed()) };

    /// <summary>Calls the connector with the command's deadline and maps the result to the outcome record (CMD §7 step 5).</summary>
    private async Task<DispatchStep> ExecuteAsync(Dispatched dispatched, CancellationToken ct)
    {
        var command = dispatched.Command;
        var started = _s.Time.GetTimestamp();
        var request = Request(dispatched);
        using var deadline = new CancellationTokenSource(command.Timeout, _s.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        ConnectorCommandResult result;
        try
        {
            // The deadline also ends a connector call that ignores its token; its late result is dropped.
            if (DispatchServices.MovesCamera(command))
            {
                var move = _s.Channel.MoveCameraAsync(Connection, request, dispatched.Fence, _s.CallerOf(command), linked.Token);
                ObserveLate(move);
                if (!(await move.WaitAsync(linked.Token).ConfigureAwait(false)).TryGetValue(out result!, out var refused))
                {
                    return Step(command, CommandRecordKinds.Failed) with { Failure = DispatchServices.Failure(FailureCategory.Conflict, refused) };
                }
            }
            else
            {
                var call = _s.Channel.ExecuteAsync(Connection, request, dispatched.Fence, linked.Token).AsTask();
                ObserveLate(call);
                result = await call.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Step(command, CommandRecordKinds.TimedOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CommandsLog.ConnectorThrew(_s.Logger, ex, command.Id.Value);
            return ConnectorThrew(command);
        }

        return Map(command, result, (long)_s.Time.GetElapsedTime(started).TotalMilliseconds);
    }

    /// <summary>CMD §7 step 5: a connector result as the outcome record.</summary>
    private DispatchStep Map(Command command, ConnectorCommandResult result, long duration) =>
        result.Outcome switch
        {
            CommandOutcome.Succeeded => Step(command, CommandRecordKinds.Succeeded) with { DurationMs = duration },
            CommandOutcome.NotSupported => Step(command, CommandRecordKinds.Failed) with
            {
                Failure = DispatchServices.Failure(FailureCategory.NotSupported, CommandErrors.NotSupported(command.Path.Value)),
            },
            _ when result.Failure == FailureCategory.Timeout => Step(command, CommandRecordKinds.TimedOut),
            // It was written down as sent and was not: the connection moved in between. The node that runs it now sends it.
            _ when result is { Failure: FailureCategory.ConnectionDown, Message.Key: CommandNotDone.NotGiven } => Step(command, CommandRecordKinds.Queued),
            _ when result is { Failure: FailureCategory.ConnectionDown, Message.Key: CommandNotDone.Interrupted } => Step(command, CommandRecordKinds.Failed) with
            {
                Failure = DispatchServices.Failure(FailureCategory.Conflict, CommandErrors.OutcomeUnknown()),
            },
            _ when result is { Failure: FailureCategory.InvalidState, Message.Key: CommandNotDone.NotImported } => Step(command, CommandRecordKinds.Failed) with
            {
                Failure = DispatchServices.Failure(FailureCategory.InvalidState, CommandErrors.TargetNotReady()),
            },
            _ => Step(command, CommandRecordKinds.Failed) with { Failure = ConnectorFailure(result) },
        };

    private CommandFailure ConnectorFailure(ConnectorCommandResult result)
    {
        var message = result.Message!;
        var key = _s.Connections.PackageOf(Connection) is { } package
            ? message.ToMessage(package).Key
            : "packages.connector." + message.Key;
        var args = message.Args.ToDictionary(a => a.Key, a => CommandRecordCodec.Text(a.Value), StringComparer.Ordinal);
        return new CommandFailure(result.Failure!.Value, key, args, result.VendorCode);
    }

    /// <summary>A connector call abandoned at its deadline may still fail later: observe it.</summary>
    private static void ObserveLate(Task call) =>
        _ = call.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>A command that is written down as sent.</summary>
    private sealed record Dispatched(Command Command, DeviceHandle Handle, DateTimeOffset At, ulong? Fence, DateTimeOffset SendBefore)
    {
        /// <summary>Gets its end, when it must not be sent any more.</summary>
        public DispatchStep? Unsent { get; init; }
    }
}

/// <summary>What the dispatchers share: the partitions, the pending stores, the connector channel and the settings.</summary>
internal sealed class DispatchServices(
    CommandProcessor processor,
    ICommandPartitions partitions,
    IPartitionOperations operations,
    CommandWaiters waiters,
    CommandRecordCodec codec,
    IConnectionCommandChannel channel,
    ICommandConnections connections,
    IRegistryReader registry,
    Model.Contracts.ITypeCatalog types,
    CommandsOptions options,
    TimeProvider time,
    ILogger<CommandDispatch> logger,
    CommandRights rights,
    ICommandAuthorizer authorizer,
    CommandAudit audit,
    IWorkOwnership? ownership = null,
    IUserNames? names = null)
{
    private static readonly CapabilityId _ptz = CapabilityId.FromTrusted("ptz");

    /// <summary>Whether a command goes to the lock of a camera first (spec VID §7), and so never in a batch.</summary>
    public static bool MovesCamera(Command command) => command.Path.Capability == _ptz;

    /// <summary>Who moves a camera with a command, and how much they count.</summary>
    public PtzCaller CallerOf(Command command)
    {
        var priority = command.Issuer switch
        {
            CommandIssuer.User or CommandIssuer.Federation => authorizer.PtzPriorityOf(command.Issuer.Identity, command.Target, time.GetUtcNow()),
            CommandIssuer.Automation { LifeSafety: true } => PtzCaller.SafetyPriority,
            _ => PtzCaller.AutomationPriority,
        };
        var actor = audit.ActorOf(command.Issuer);
        return new PtzCaller(actor, names?.NameOf(command.Issuer.Identity) ?? actor.DisplayName, priority, command.Id.Value, command.Attempt);
    }

    /// <summary>Gets the ownership: dispatch carries the connection's lease token (spec CLU §5; none on a single node).</summary>
    public IWorkOwnership Ownership { get; } = ownership ?? new SingleNodeWorkOwnership();

    public CommandProcessor Processor => processor;

    public CommandRights Rights => rights;

    public ICommandPartitions Partitions => partitions;

    /// <summary>Gets the way to the node that runs a partition (CMD §7.2).</summary>
    public IPartitionOperations Operations => operations;

    public CommandWaiters Waiters => waiters;

    public CommandRecordCodec Codec => codec;

    public IConnectionCommandChannel Channel => channel;

    public ICommandConnections Connections => connections;

    public IRegistryReader Registry => registry;

    public CommandsOptions Options => options;

    public TimeProvider Time => time;

    public ILogger Logger => logger;

    /// <summary>The node in <c>command.dispatched</c> records (M1–M8: one node, not recorded).</summary>
    public static NodeId? Node => null;

    /// <summary>
    /// Whether a command fails at once while its connection is down (CMD §7 step 3): <c>Commands:FailFastWhenDisconnected</c>
    /// applies to commands of people (users, federation users); automations, scripts and alarm actions wait until expiry.
    /// </summary>
    /// <remarks>
    /// A connection that is about to run (<see cref="ConnectionState.Configured"/> before the <c>Connections</c> start-up
    /// phase, <see cref="ConnectionState.Starting"/>) is not down: its commands wait, so commands requeued by the recovery
    /// (which runs before the connections start) are dispatched once the connection is up.
    /// </remarks>
    /// <remarks>During an upgrade no state counts as about to run: a door that opens minutes later is worse than a refusal.</remarks>
    public bool FailsFast(Command command, ConnectionState state, bool upgrading = false) =>
        options.FailFastWhenDisconnected
        && command.Issuer is CommandIssuer.User or CommandIssuer.Federation
        && (upgrading || state is not (ConnectionState.Configured or ConnectionState.Starting));

    /// <summary>Whether the command's definition is batchable (CMD §10).</summary>
    public bool Batchable(Command command) =>
        registry.GetDevice(command.Target).TryGetValue(out var device, out _)
        && types.Get(device.Type).TryGetValue(out var type, out _)
        && type.Commands.TryGetValue(command.Path, out var definition)
        && definition.Batchable;

    /// <summary>The connection of a device's server, or <see langword="null"/> when the device or its server is gone.</summary>
    public ConnectionId? ConnectionOf(DeviceId device) =>
        registry.GetDevice(device).TryGetValue(out var found, out _) && registry.GetServer(found.ServerId).TryGetValue(out var server, out _)
            ? server.ConnectionId
            : null;

    /// <summary>The connector's view of a device, or <see langword="null"/> when the device or its server is gone.</summary>
    public DeviceHandle? Handle(DeviceId device)
    {
        if (!registry.GetDevice(device).TryGetValue(out var found, out _) || !registry.GetServer(found.ServerId).TryGetValue(out var server, out _))
        {
            return null;
        }

        return new DeviceHandle(new DeviceKey(server.NativeId, found.NativeId), found.Type.Id.Value,
            found.Type.Version.ToString(), found.Attributes, [.. found.UnsupportedCaps.Select(c => c.Value)]);
    }

    /// <summary>A failure from a commands error: key <c>errors.&lt;code&gt;</c>, arguments as invariant-culture text.</summary>
    public static CommandFailure Failure(FailureCategory category, Error error)
    {
        var record = CommandRecordCodec.ToRecord(error);
        return new CommandFailure(category, "errors." + record.Code, record.Args, VendorCode: null);
    }
}
