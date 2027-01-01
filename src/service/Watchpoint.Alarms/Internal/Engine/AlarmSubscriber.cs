using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>Receives what the evaluation engine asks of the alarm lifecycle (ALM §7); the lifecycle itself comes with T2.10.</summary>
internal interface IAlarmRequestSink
{
    /// <summary>Handles the requests of one batch of records of a partition, in order.</summary>
    /// <param name="context">The partition context (follow-up records are emitted through it).</param>
    /// <param name="requests">The requests.</param>
    void Handle(PartitionContext context, IReadOnlyList<AlarmRequest> requests);

    /// <summary>Time passed on a partition: shelvings expire.</summary>
    /// <param name="context">The partition context.</param>
    void Tick(PartitionContext context)
    {
    }

    /// <summary>An <c>alarm.*</c> record is replayed at recovery: the alarm is set to the state it records.</summary>
    /// <param name="context">The partition context.</param>
    /// <param name="record">The record.</param>
    void Replay(PartitionContext context, LogRecord record)
    {
    }

    /// <summary>Another node wrote an <c>alarm.*</c> record: the alarm is set to the state it records and shown.</summary>
    /// <param name="context">The partition context.</param>
    /// <param name="record">The record.</param>
    void Follow(PartitionContext context, LogRecord record)
    {
    }

    /// <summary>An <c>alarm.*</c> record this node made is in the log.</summary>
    /// <param name="context">The partition context.</param>
    /// <param name="record">The record.</param>
    void Written(PartitionContext context, LogRecord record)
    {
    }

    /// <summary>A partition another node runs is shown up to the present end of the log.</summary>
    /// <param name="partition">The partition.</param>
    void Following(int partition)
    {
    }

    /// <summary>Time passed on a partition another node runs.</summary>
    /// <param name="context">The partition context.</param>
    void FollowedTick(PartitionContext context)
    {
    }

    /// <summary>A recovery is complete: the alarms of its partitions changed without a transition.</summary>
    /// <param name="partitions">The partitions this node runs now; none when alarms of followed partitions were set.</param>
    void Recovered(IReadOnlyCollection<int> partitions)
    {
    }
}

/// <summary>The evaluation engines of the partitions and the log sequence each has processed (the recovery checkpoint of the <c>alarms</c> consumer).</summary>
/// <param name="factory">Creates the evaluator of a partition.</param>
internal sealed class AlarmEvaluators(Func<RuleEvaluator> factory)
{
    private readonly Dictionary<int, (RuleEvaluator Evaluator, long[] Sequence)> _partitions = [];
    private readonly int[] _loads = new int[Partitioning.PartitionCount];

    /// <summary>A stored snapshot replaced the state of a partition: what was derived from the former state is void.</summary>
    public event Action<int>? Restored;

    /// <summary>Gets the evaluator of a partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The evaluator.</returns>
    public RuleEvaluator For(int partition) => Entry(partition).Evaluator;

    /// <summary>Gets the sequence of the last record of a partition the alarms processed.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The sequence.</returns>
    public long Sequence(int partition) => Volatile.Read(ref Entry(partition).Sequence[0]);

    /// <summary>Raises the sequence of a partition (never lowers it).</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="sequence">The sequence.</param>
    public void Advance(int partition, long sequence)
    {
        var cell = Entry(partition).Sequence;
        if (sequence > Volatile.Read(ref cell[0]))
        {
            Volatile.Write(ref cell[0], sequence);
        }
    }

    /// <summary>Replaces the state of a partition by a stored one (recovery, before the replay).</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="snapshot">The stored state.</param>
    public void Restore(int partition, EvaluationSnapshot snapshot)
    {
        For(partition).Import(snapshot);
        Interlocked.Increment(ref _loads[partition]);
        Restored?.Invoke(partition);
    }

    /// <summary>How many stored states a partition got: tells whether what was applied to it is still there.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The number.</returns>
    public int Loads(int partition) => Volatile.Read(ref _loads[partition]);

    /// <summary>Sets the sequence of a partition to the one of a stored snapshot, also to a lower one.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="sequence">The sequence.</param>
    public void Reset(int partition, long sequence) => Volatile.Write(ref Entry(partition).Sequence[0], sequence);

    private (RuleEvaluator Evaluator, long[] Sequence) Entry(int partition)
    {
        lock (_partitions)
        {
            if (!_partitions.TryGetValue(partition, out var entry))
            {
                _partitions[partition] = entry = (factory(), new long[1]);
            }

            return entry;
        }
    }
}

/// <summary>
/// The alarm subscriber of the partition pipeline, order 300 (spec ALM §5): maps the records of its partition to evaluation inputs and hands
/// the requests to the lifecycle. Every partition has its own evaluator (a partition is processed by one thread at a time).
/// </summary>
/// <param name="evaluators">The evaluators of the partitions.</param>
/// <param name="registry">The record body registry.</param>
/// <param name="sink">The lifecycle.</param>
/// <param name="devices">The devices, for their types.</param>
/// <param name="personal">What of an event is personal.</param>
internal sealed class AlarmSubscriber(AlarmEvaluators evaluators, ILogRecordTypeRegistry registry, IAlarmRequestSink sink, IRegistryReader devices, PersonalData personal) : IPartitionFollower
{
    private readonly ConcurrentDictionary<int, ReplayedRequests> _replayed = Dropped(evaluators, new());

    /// <summary>Followed partition → the last record its alarms reflect. Its evaluation state stays where this node stopped to evaluate.</summary>
    private readonly ConcurrentDictionary<int, long> _shown = Forgotten(evaluators, new());

    /// <summary>Alarms of followed partitions were set without telling the live lists.</summary>
    private volatile bool _restored;

    /// <inheritdoc />
    public int Order => 300;

    /// <inheritdoc />
    public string Name => "alarms";

    /// <inheritdoc />
    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(records);
        if (!context.IsRecovering)
        {
            ApplyLost(context);
        }

        _shown.TryRemove(context.Partition, out _);
        var evaluator = For(context.Partition);
        var requests = new List<AlarmRequest>();
        foreach (var record in records)
        {
            evaluators.Advance(context.Partition, record.Sequence);
            if (record.Envelope.Kind == History.Contracts.HistoryRecordKinds.AlarmNotificationStatus)
            {
                // Notification delivery status (NOT §7): timeline only, never part of the lifecycle.
                continue;
            }

            if (context.IsRecovering && record.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal))
            {
                Recorded(context, record);
                continue;
            }

            if (record.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal))
            {
                sink.Written(context, record);
                continue;
            }

            if (Map(record, context.IsRecovering) is not { } input)
            {
                continue;
            }

            if (context.IsRecovering)
            {
                // The alarms follow the alarm records of the log, not a second evaluation (ALM §9).
                Replayed(context.Partition).Add(evaluator.Process(input));
            }
            else
            {
                requests.AddRange(evaluator.Process(input));
            }
        }

        if (requests.Count > 0)
        {
            sink.Handle(context, requests);
        }
    }

    /// <summary>
    /// The records of a partition that another node runs (spec ALM §9.1): its <c>alarm.*</c> records only. The rules are evaluated there. The
    /// position of the evaluation is not raised: a node that gains the partition replays from there, or from the stored snapshot.
    /// </summary>
    public void OnFollowed(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(records);
        _replayed.TryRemove(context.Partition, out _);
        foreach (var record in records)
        {
            _shown.AddOrUpdate(context.Partition, record.Sequence, (_, shown) => Math.Max(shown, record.Sequence));
            if (!record.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal) || record.Envelope.Kind == History.Contracts.HistoryRecordKinds.AlarmNotificationStatus)
            {
                continue;
            }

            if (context.IsRecovering)
            {
                sink.Replay(context, record);
                _restored = true;
            }
            else
            {
                sink.Follow(context, record);
            }
        }
    }

    /// <inheritdoc />
    public void OnFollowing(IReadOnlyCollection<int> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        foreach (var partition in partitions)
        {
            sink.Following(partition);
        }

        if (_restored)
        {
            _restored = false;
            sink.Recovered([]);
        }
    }

    /// <inheritdoc />
    public void OnLogReplaced(int partition, long position) => _shown.AddOrUpdate(partition, position, (_, shown) => Math.Min(shown, position));

    /// <inheritdoc />
    public void OnFollowedTick(PartitionContext context) => sink.FollowedTick(context);

    /// <inheritdoc />
    public long? GetRecoveryCheckpoint(int partition) => evaluators.Sequence(partition);

    /// <inheritdoc />
    public long? GetFollowedPosition(int partition) => _shown.TryGetValue(partition, out var shown) ? shown : evaluators.Sequence(partition);

    /// <inheritdoc />
    public void OnPartitionsRecovered(IReadOnlyCollection<int> partitions) => sink.Recovered(partitions);

    /// <inheritdoc />
    public void OnTick(PartitionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ApplyLost(context);
        sink.Tick(context);
        var requests = For(context.Partition).Process(new AlarmInput.TickInput(context.Now, context.IsRecovering));
        if (requests.Count > 0)
        {
            sink.Handle(context, requests);
        }
    }

    private static readonly IReadOnlyDictionary<string, Watchpoint.Kernel.Values.WpValue> _noPayload = new Dictionary<string, Watchpoint.Kernel.Values.WpValue>();

    /// <summary>The requests of a replay that belong to a state which was replaced are dropped with it.</summary>
    internal static ConcurrentDictionary<int, ReplayedRequests> Dropped(AlarmEvaluators evaluators, ConcurrentDictionary<int, ReplayedRequests> replayed)
    {
        evaluators.Restored += partition => replayed.TryRemove(partition, out _);
        return replayed;
    }

    private static ConcurrentDictionary<int, long> Forgotten(AlarmEvaluators evaluators, ConcurrentDictionary<int, long> shown)
    {
        evaluators.Restored += partition => shown.TryRemove(partition, out _);
        return shown;
    }

    private RuleEvaluator For(int partition) => evaluators.For(partition);

    private ReplayedRequests Replayed(int partition) => _replayed.GetOrAdd(partition, _ => new ReplayedRequests());

    /// <summary>An <c>alarm.*</c> record is replayed: the alarm and the evaluation state follow it, and the request that caused it is done.</summary>
    private void Recorded(PartitionContext context, LogRecord record)
    {
        sink.Replay(context, record);
        var body = record.BodyAs<History.Contracts.AlarmTransitionBody>(registry);
        var rule = AlarmRuleId.From(body.RuleId);
        DeviceId? source = body.SourceId is { } id ? DeviceId.From(id) : null;
        For(context.Partition).Recorded(record.Envelope.Kind, rule, source, record.Envelope.Ts);
        Replayed(context.Partition).Recorded(record.Envelope.Kind, rule, source, record.Envelope.Ts);
    }

    /// <summary>First call after a replay: applies the requests whose transitions the log does not hold (the node stopped before it wrote them).</summary>
    private void ApplyLost(PartitionContext context)
    {
        if (_replayed.TryRemove(context.Partition, out var replayed) && replayed.Take() is { Count: > 0 } lost)
        {
            sink.Handle(context, lost);
        }
    }

    private AlarmInput? Map(LogRecord record, bool replay)
    {
        var input = InputOf(record, replay);
        return record.Envelope.Corr.Script is { } script && input is not null ? input with { Script = script } : input;
    }

    private AlarmInput? InputOf(LogRecord record, bool replay)
    {
        var e = record.Envelope;
        switch (e.Kind)
        {
            case RecordKinds.Event when e.Dev is { } device:
                var body = record.BodyAs<EventRecordBody>(registry);
                return new AlarmInput.EventInput(body.Path, device, new PayloadObject(body.Path, body.Severity.ToString(), e.Src ?? e.Ts, body.Payload,
                    () => personal.OfEvent(devices.GetDevice(device).TryGetValue(out var known, out _) ? known.Type : null, body.Path, body.Payload.Keys)), e.Ts, replay, body.Replayed);
            case RecordKinds.Property when e.Dev is { } device && PropertyPath.Parse(record.BodyAs<PropertyRecordBody>(registry).Path).TryGetValue(out var path, out _):
                return new AlarmInput.StateInput(device, [path], e.Ts, replay);
            case RecordKinds.Health when e.Dev is { } device:
                var health = record.BodyAs<HealthRecordBody>(registry);
                return new AlarmInput.HealthInput(device, health.Connectivity, health.Faults, e.Ts, replay);
            // Command records are events of their kind for the rules (spec ALM §4.4 std.command.unverified): no payload.
            case var kind when kind.StartsWith("command.", StringComparison.Ordinal) && e.Dev is { } device:
                return new AlarmInput.EventInput(kind, device, new PayloadObject(kind, nameof(Watchpoint.Model.Contracts.Severity.Normal), e.Src ?? e.Ts, _noPayload, () => []), e.Ts, replay);
            default:
                return null;
        }
    }
}
