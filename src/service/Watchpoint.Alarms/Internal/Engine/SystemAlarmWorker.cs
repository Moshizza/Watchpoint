using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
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
    private readonly ConcurrentDictionary<int, Hold> _live = [];
    private readonly ConcurrentDictionary<int, Hold> _gained = [];

    // Partition → the last alarm record of the system stream shown of it. Set by the work on the partition itself: that work also runs when the round that
    // queued it has ended, and the next round reads the record again.
    private readonly ConcurrentDictionary<int, long> _shown = new();

    /// <summary>A replay set alarms without a transition: the open live lists do not know them yet.</summary>
    private volatile bool _restored;

    /// <summary>Gets the partitions of the system-scope rules, disabled ones included: their sequence follows the stream too.</summary>
    private IReadOnlyList<int> Targets => 
        [.. rules.Index.Rules.Select(r => r.Rule).Concat(AutomationRules.All).Where(r => r.Scope.System).Select(r => AlarmFunctions.SystemPartition(r.Id)).Distinct()];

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
                _live.TryRemove(partition, out _);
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
        var payload = new PayloadObject(kind, (body.Severity ?? Watchpoint.Model.Contracts.Severity.Normal).ToString(), at, body.Payload, () => body.PersonalFields ?? []);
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

    /// <summary>
    /// The system stream was replaced (spec PIP §5.6): the positions of the earlier one are void. The alarms stay as they are, and the
    /// records of the new stream after <paramref name="position"/> are applied.
    /// </summary>
    /// <param name="position">The position in the new stream.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <param name="stream">Which stream it is, for the snapshot.</param>
    /// <returns>A task.</returns>
    public async Task OnLogReplacedAsync(long position, CancellationToken ct, long? stream = null)
    {
        foreach (var partition in Targets)
        {
            if (_shown.ContainsKey(partition))
            {
                await partitions.RunLocalAsync(partition, () => _shown.AddOrUpdate(partition, position, (_, shown) => Math.Min(shown, position)), ct).ConfigureAwait(false);
            }

            foreach (var held in (ConcurrentDictionary<int, Hold>[])[_gained, _live])
            {
                await RunAsync(held, partition, _ =>
                {
                    var evaluator = evaluators.For(partition);
                    evaluator.SystemSequence = Math.Min(evaluator.SystemSequence, position);
                    evaluator.SystemStream = stream ?? evaluator.SystemStream;
                    return 0;
                }, ct).ConfigureAwait(false);
            }
        }

        AppliedSequence = position;
    }

    /// <summary>Whether this node knows the system alarms of a partition it runs: what was in the stream when it gained the partition is read. Any thread.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>Whether it does.</returns>
    public bool IsLive(int partition) => _live.TryGetValue(partition, out var hold) && Holds(partition, hold);

    /// <summary>Gets a value indicating whether other nodes can have system alarms.</summary>
    public bool Shared => _ownership.IsClustered;

    /// <summary>
    /// The first sequence to read for the system alarms of the partitions that run on other nodes, after what their stored snapshots hold.
    /// Asked at the start of the node, again when that is interrupted; later their records come with the stream.
    /// </summary>
    /// <returns>The sequence, or <see langword="null"/> when this node runs every partition with system rules.</returns>
    public long? ShowFrom()
    {
        if (!Shared)
        {
            return null;
        }

        var others = Targets.Where(p => !_ownership.OwnsPartition(p)).ToList();
        foreach (var partition in others)
        {
            _shown.AddOrUpdate(partition, _ => evaluators.For(partition).SystemSequence, (p, shown) => Math.Max(shown, evaluators.For(p).SystemSequence));
        }

        return others.Count == 0 ? null : others.Min(Shown) + 1;
    }

    /// <summary>Shows an alarm record of the system stream that another node wrote; one of a partition of this node is left out.</summary>
    /// <param name="record">The record.</param>
    /// <param name="old">Whether it was in the stream when the start of this node began: no popup, the live lists get a fresh snapshot.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public async Task ShowAsync(LogRecord record, bool old, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var partition = SystemPartitionOf(record);
        if ((old && _ownership.OwnsPartition(partition)) || (_live.TryGetValue(partition, out var hold) && Holds(partition, hold)) || record.Sequence <= Shown(partition))
        {
            return;
        }

        await partitions.RunLocalAsync(partition, () =>
        {
            if (record.Sequence <= Shown(partition))
            {
                return; // The round before had queued it.
            }

            if (old)
            {
                runtime.Replay(partition, record);
                _restored = true;
            }
            else
            {
                runtime.Follow(partition, record);
            }

            _shown[partition] = record.Sequence;
        }, ct).ConfigureAwait(false);
    }

    private long Shown(int partition) => _shown.GetValueOrDefault(partition);

    /// <summary>A record of a system alarm of this node is in the stream, or will not be: another node runs its partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="record">The record.</param>
    /// <param name="end">What became of it.</param>
    /// <returns>A task.</returns>
    public Task SettledAsync(int partition, LogEnvelope record, SystemRecordEnd end)
    {
        ArgumentNullException.ThrowIfNull(record);
        return partitions.RunLocalAsync(partition, () =>
        {
            switch (end)
            {
                case SystemRecordEnd.Written:
                    runtime.Written(partition, record);
                    break;
                case SystemRecordEnd.Refused:
                    runtime.Refused(partition, record.Id);
                    break;
                default:
                    runtime.TakeBack(partition, record.Id);
                    break;
            }
        }, CancellationToken.None);
    }

    private int SystemPartitionOf(LogRecord record) =>
        AlarmFunctions.SystemPartition(Kernel.Ids.AlarmRuleId.From(record.BodyAs<AlarmTransitionBody>(runtime.Registry).RuleId));

    /// <summary>Applies an alarm record of the system stream written by an earlier run.</summary>
    /// <param name="record">The record.</param>
    /// <param name="isNew">It came after what this node followed, or after its start began: it is shown like one of another node, popup included.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public Task ReplayAsync(LogRecord record, bool isNew, CancellationToken ct)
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
                if (isNew && record.Sequence > Shown(partition))
                {
                    runtime.Follow(partition, record);
                }
                else
                {
                    runtime.Replay(partition, record);
                    _restored = true;
                }

                _shown[partition] = Math.Max(Shown(partition), record.Sequence);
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

        int[] gained = [.. _gained.Keys];
        _gained.Clear();
        if (_restored)
        {
            _restored = false;
            runtime.OnRecovered();
        }

        runtime.CompleteSystem(gained);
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
    private async Task RunAsync(ConcurrentDictionary<int, Hold> held, int partition, Func<IAlarmEmitter, int> work, CancellationToken ct)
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

        held.TryRemove(partition, out _);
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
    IWorkOwnership? ownership = null, IEventLogIdentity? identity = null)
    : BackgroundService
{
    private int? _generation;
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);
    private readonly Lock _gate = new();
    private CancellationTokenSource? _round;
    private long? _position;

    // The end of the stream when the start of this node began: only what is older is not announced.
    private long? _start;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (ownership is not null)
        {
            ownership.Changed += OnOwnershipChanged;
        }

        processor.Restored += OnRestored;
        log.Settled = processor.SettledAsync;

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
        // A reader that cannot tell: everything there is counts as old.
        _start ??= (await reader.GetEndAsync(LogStream.Sys, ct).ConfigureAwait(false))?.LastSequence ?? long.MaxValue;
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
                else if (IsAlarmOfOthers(record))
                {
                    await processor.ReplayAsync(record, processor.Shared && record.Sequence > (_position ?? _start), ct).ConfigureAwait(false);
                }
            }
        }

        var end = _position is null ? await ShowOthersAsync(ct).ConfigureAwait(false) : null;
        await processor.CompleteReplayAsync(ct).ConfigureAwait(false);
        _position ??= Lowest(processor.AppliedSequence, end);
    }

    /// <summary>
    /// The start of a node: the system alarms of the partitions that run on other nodes, up to the present end of the stream. What came since the start began is
    /// announced: somebody may be connected already.
    /// </summary>
    /// <returns>The last sequence read, or <see langword="null"/> when there was nothing to read for.</returns>
    private async Task<long?> ShowOthersAsync(CancellationToken ct)
    {
        if (processor.ShowFrom() is not { } from)
        {
            return null;
        }

        var end = from - 1;
        await foreach (var record in reader.ReadGlobalAsync(LogStream.Sys, from, ct).ConfigureAwait(false))
        {
            if (registry.CanRead(record) && IsAlarmOfOthers(record))
            {
                await processor.ShowAsync(record, old: record.Sequence <= _start, ct).ConfigureAwait(false);
            }

            end = record.Sequence;
        }

        return end;
    }

    /// <summary>
    /// Whether it is an alarm record this node has not applied. With <paramref name="inStream"/>, one it made is only left out when it knows that
    /// it is in the stream: the next owner of the partition can write the same one (the ids are derived from what happened).
    /// </summary>
    private bool IsAlarmOfOthers(LogRecord record, bool inStream = false) =>
        record.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal) && record.Envelope.Kind != HistoryRecordKinds.AlarmNotificationStatus
        && !(inStream ? log.IsWritten(record.Envelope.Id) : log.WroteHere(record.Envelope.Id));

    private static long? Lowest(long? a, long? b) => a is { } x && b is { } y ? Math.Min(x, y) : a ?? b;

    private async Task FollowAsync(CancellationToken ct)
    {
        // A single node wrote every alarm record itself.
        string[] kinds = processor.Shared ? [] : [HistoryRecordKinds.SysEvent];
        _generation ??= identity?.Generation(LogStream.Sys);
        if (identity is not null && identity.Generation(LogStream.Sys) is var now && now != _generation)
        {
            await ReplacedAsync(now, identity.ResumeFrom(LogStream.Sys) - 1, ct).ConfigureAwait(false);
        }

        await foreach (var batch in consumers.FollowAsync(LogStream.Sys, kinds, _position + 1, 100, _pollInterval, ct).ConfigureAwait(false))
        {
            if (identity is not null && batch.Generation != _generation)
            {
                await ReplacedAsync(batch.Generation, batch.Position, ct).ConfigureAwait(false);
            }

            foreach (var record in batch.Records.Where(registry.CanRead))
            {
                if (record.Envelope.Kind == HistoryRecordKinds.SysEvent)
                {
                    await processor.ProcessAsync(record, replay: false, ct).ConfigureAwait(false);
                }
                else if (IsAlarmOfOthers(record, inStream: true))
                {
                    await processor.ShowAsync(record, old: false, ct).ConfigureAwait(false);
                }
            }

            _position = batch.Position;
        }
    }

    private async Task ReplacedAsync(int generation, long position, CancellationToken ct)
    {
        await processor.OnLogReplacedAsync(position, ct, identity?.Stream(LogStream.Sys)).ConfigureAwait(false);
        _position = position;
        _generation = generation;
    }
}
