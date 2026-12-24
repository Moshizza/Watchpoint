using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>
/// Evaluates the system-scope rules (no device) on the records of the system stream (<c>WP_SYS</c>) and hands the requests to the partition of each rule
/// (spec ALM §5). A partition this node gains (at start: all it owns) is replayed first, from the last record applied to it, with the rules of ALM §9;
/// then it is live. The partitions of other nodes are left to them, and one that is lost meanwhile is left out: neither is an error. One caller at a time.
/// </summary>
/// <param name="rules">The rules in force.</param>
/// <param name="evaluators">The evaluators of the partitions (they hold the applied sequence of <c>WP_SYS</c>).</param>
/// <param name="runtime">The alarms.</param>
/// <param name="partitions">Runs work on partition workers.</param>
/// <param name="ownership">The partitions of this node; every one without a cluster.</param>
internal sealed class SystemAlarmProcessor(RuleSet rules, AlarmEvaluators evaluators, AlarmRuntime runtime, IAlarmPartitions partitions, IWorkOwnership? ownership = null)
{
    private readonly IWorkOwnership _ownership = ownership ?? new SingleNodeWorkOwnership();

    // The requests of replayed events, until the replay of the partition is complete. Kept when it is interrupted: the next one goes on.
    private readonly ConcurrentDictionary<int, ReplayedRequests> _replayed = AlarmSubscriber.Dropped(evaluators, new());

    // Partition → the lease it is held under, and which load of its state it has. Another lease than the one here means that
    // another node may have had it in between; another load means that a stored snapshot replaced what was applied to it.
    private readonly Dictionary<int, Hold> _live = [];
    private readonly Dictionary<int, Hold> _gained = [];

    /// <summary>A replay set alarms without a transition: the open live lists do not know them yet.</summary>
    private volatile bool _restored;

    /// <summary>Gets the partitions of the system-scope rules, disabled ones included: their sequence follows the stream too.</summary>
    private IReadOnlyList<int> Targets => [.. rules.Index.Rules.Where(r => r.Rule.Scope.System).Select(r => AlarmFunctions.SystemPartition(r.Rule.Id)).Distinct()];

    /// <summary>A stored snapshot replaced the state of a partition: the stream after it must be replayed onto it.</summary>
    public event Action<int>? Restored
    {
        add => evaluators.Restored += value;
        remove => evaluators.Restored -= value;
    }

    /// <summary>Gets a value indicating whether the rules are loaded: a system event read before would be lost for them.</summary>
    public bool Ready => rules.Loaded;

    /// <summary>Gets the lowest sequence applied to the partitions of the last completed replay; <see langword="null"/> when none had system rules.</summary>
    public long? AppliedSequence { get; private set; }

    /// <summary>Starts the replay of the partitions gained since the last one: finds the first sequence, after the oldest one applied to them.</summary>
    /// <param name="ct">Cancels waiting (for the partition workers to run).</param>
    /// <returns>The sequence, or <see langword="null"/> when no gained partition has system rules.</returns>
    public async Task<long?> ReplayFromAsync(CancellationToken ct)
    {
        _gained.Clear();
        for (var partition = 0; partition < Partitioning.PartitionCount; partition++)
        {
            if (!(_live.TryGetValue(partition, out var lease) && Holds(partition, lease)))
            {
                _live.Remove(partition);
                if (_ownership.OwnsPartition(partition))
                {
                    _gained[partition] = new Hold(_ownership.PartitionFence(partition), evaluators.Loads(partition));
                }
            }
        }

        return await LowestAppliedAsync(ct).ConfigureAwait(false) + 1;
    }

    /// <summary>Processes a system event.</summary>
    /// <param name="record">The <c>sysevent</c> record.</param>
    /// <param name="replay">Whether the record is replayed at start: its requests wait for the alarm records that follow.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public async Task ProcessAsync(LogRecord record, bool replay, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var body = record.BodyAs<SysEventBody>(runtime.Registry);
        var at = record.Envelope.Src ?? record.Envelope.Ts;
        var kind = "sysevent:" + body.Kind;
        var payload = new PayloadObject(kind, (body.Severity ?? Watchpoint.Model.Contracts.Severity.Normal).ToString(), at, body.Payload);
        foreach (var partition in Targets)
        {
            await RunAsync(replay ? _gained : _live, partition, emitter =>
            {
                var evaluator = evaluators.For(partition);
                if (record.Sequence <= evaluator.SystemSequence)
                {
                    return 0;
                }

                evaluator.SystemSequence = record.Sequence;
                var requests = evaluator.Process(new AlarmInput.EventInput(kind, null, payload, at, replay));
                if (replay)
                {
                    Replayed(partition).Add(requests);
                }
                else if (requests.Count > 0)
                {
                    runtime.Handle(emitter, requests);
                }

                return 0;
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Applies an alarm record of the system stream written by an earlier run.</summary>
    /// <param name="record">The record.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public Task ReplayAsync(LogRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var body = record.BodyAs<AlarmTransitionBody>(runtime.Registry);
        var rule = Kernel.Ids.AlarmRuleId.From(body.RuleId);
        var partition = AlarmFunctions.SystemPartition(rule);
        return RunAsync(_gained, partition, _ =>
        {
            var evaluator = evaluators.For(partition);
            if (record.Sequence > evaluator.SystemSequence)
            {
                evaluator.SystemSequence = record.Sequence;
                runtime.Replay(partition, record);
                _restored = true;
                evaluator.Recorded(record.Envelope.Kind, rule, null, record.Envelope.Ts);
                Replayed(partition).Recorded(record.Envelope.Kind, rule, null, record.Envelope.Ts);
            }

            return 0;
        }, ct);
    }

    /// <summary>
    /// Ends the replay: applies the requests no alarm record was found for. The event came while the node was down or starting, or the node
    /// stopped before it wrote the record: it was not handled before, so its actions run.
    /// </summary>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public async Task CompleteReplayAsync(CancellationToken ct)
    {
        foreach (var partition in Targets)
        {
            await RunAsync(_gained, partition, emitter =>
            {
                if (_replayed.TryRemove(partition, out var replayed) && replayed.Take() is { Count: > 0 } left)
                {
                    runtime.Handle(emitter, [.. left.Select(r => r with { Replay = false })]);
                }

                return 0;
            }, ct).ConfigureAwait(false);
        }

        AppliedSequence = await LowestAppliedAsync(ct).ConfigureAwait(false);
        foreach (var (partition, lease) in _gained)
        {
            _live[partition] = lease;
        }

        _gained.Clear();
        if (_restored)
        {
            _restored = false;
            runtime.OnRecovered();
        }
    }

    private bool Holds(int partition, Hold hold) =>
        _ownership.OwnsPartition(partition) && _ownership.PartitionFence(partition) == hold.Lease && evaluators.Loads(partition) == hold.Load;

    private async Task<long?> LowestAppliedAsync(CancellationToken ct)
    {
        long? lowest = null;
        foreach (var partition in Targets)
        {
            await RunAsync(_gained, partition, _ =>
            {
                lowest = Math.Min(lowest ?? long.MaxValue, evaluators.For(partition).SystemSequence);
                return 0;
            }, ct).ConfigureAwait(false);
        }

        return lowest;
    }

    /// <summary>Runs work on a partition that is in <paramref name="held"/>; when it is lost meanwhile, it leaves the set and nothing fails.</summary>
    private async Task RunAsync(Dictionary<int, Hold> held, int partition, Func<IAlarmEmitter, int> work, CancellationToken ct)
    {
        if (!held.TryGetValue(partition, out var hold))
        {
            return;
        }

        if (Holds(partition, hold))
        {
            try
            {
                // Checked again on the worker: the work may have waited while a stored snapshot was loaded.
                if (await partitions.RunAsync(partition, emitter =>
                    {
                        if (evaluators.Loads(partition) != hold.Load)
                        {
                            return false;
                        }

                        work(emitter);
                        return true;
                    }, ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (PipelineException) when (!Holds(partition, hold))
            {
                // Lost while the work waited: the next owner does it.
            }
        }

        held.Remove(partition);
    }

    private ReplayedRequests Replayed(int partition) => _replayed.GetOrAdd(partition, _ => new ReplayedRequests());

    private readonly record struct Hold(ulong? Lease, int Load);
}

/// <summary>
/// Reads the system stream (<c>WP_SYS</c>). The partitions this node gains are replayed (system events and the alarm records they caused); then the node
/// follows the system events for all its partitions. Every node reads the whole stream; the position is in the snapshot of each partition.
/// </summary>
internal sealed class SystemAlarmWorker(
    ILogConsumerFactory consumers, IEventLogReader reader, ILogRecordTypeRegistry registry, SystemAlarmProcessor processor, ISystemAlarmLog log, ILogger<SystemAlarmWorker> logger,
    IWorkOwnership? ownership = null)
    : BackgroundService
{
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);
    private readonly Lock _gate = new();
    private CancellationTokenSource? _round;
    private long? _position;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (ownership is not null)
        {
            ownership.Changed += OnOwnershipChanged;
        }

        processor.Restored += OnRestored;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RoundAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The node stops.
        }
        finally
        {
            if (ownership is not null)
            {
                ownership.Changed -= OnOwnershipChanged;
            }

            processor.Restored -= OnRestored;
        }
    }

    /// <summary>Replays the gained partitions and follows the stream until partitions are gained or lost, or the log is unavailable. Applied sequences make the next round go on.</summary>
    private async Task RoundAsync(CancellationToken stoppingToken)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (_gate)
        {
            _round = round;
        }

        try
        {
            await ReplayAsync(round.Token).ConfigureAwait(false);
            await FollowAsync(round.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (round.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            // Partitions were gained or lost.
        }
        catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
        {
            AlarmsLog.SystemStreamStopped(logger, ex);
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _round = null;
            }
        }
    }

    private void OnOwnershipChanged(WorkOwnershipChange change)
    {
        if (change.Work.IsPartition)
        {
            EndRound();
        }
    }

    private void OnRestored(int partition) => EndRound();

    private void EndRound()
    {
        lock (_gate)
        {
            // The continuations run on the thread pool: this is the ownership loop, or the load of a gained partition.
            _ = _round?.CancelAsync();
        }
    }

    /// <summary>Replays the stream for the gained partitions. A second attempt goes on where the first one stopped.</summary>
    private async Task ReplayAsync(CancellationToken ct)
    {
        while (!processor.Ready)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
        }

        if (await processor.ReplayFromAsync(ct).ConfigureAwait(false) is { } from)
        {
            await foreach (var record in reader.ReadGlobalAsync(LogStream.Sys, from, ct).ConfigureAwait(false))
            {
                if (!registry.CanRead(record))
                {
                    continue;
                }

                if (record.Envelope.Kind == HistoryRecordKinds.SysEvent)
                {
                    await processor.ProcessAsync(record, replay: true, ct).ConfigureAwait(false);
                }
                else if (record.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal) && record.Envelope.Kind != HistoryRecordKinds.AlarmNotificationStatus
                    && !log.WroteHere(record.Envelope.Id))
                {
                    await processor.ReplayAsync(record, ct).ConfigureAwait(false);
                }
            }
        }

        await processor.CompleteReplayAsync(ct).ConfigureAwait(false);
        _position ??= processor.AppliedSequence;
    }

    private async Task FollowAsync(CancellationToken ct)
    {
        await foreach (var batch in consumers.FollowAsync(LogStream.Sys, [HistoryRecordKinds.SysEvent], _position + 1, 100, _pollInterval, ct).ConfigureAwait(false))
        {
            foreach (var record in batch.Records.Where(registry.CanRead))
            {
                await processor.ProcessAsync(record, replay: false, ct).ConfigureAwait(false);
            }

            _position = batch.Position;
        }
    }
}
