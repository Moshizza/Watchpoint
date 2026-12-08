using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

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
}

/// <summary>
/// The alarm subscriber of the partition pipeline, order 300 (spec ALM §5): maps the records of its partition to evaluation inputs and hands
/// the requests to the lifecycle. Every partition has its own evaluator (a partition is processed by one thread at a time).
/// </summary>
/// <param name="evaluators">Creates the evaluator of a partition.</param>
/// <param name="registry">The record body registry.</param>
/// <param name="sink">The lifecycle.</param>
internal sealed class AlarmSubscriber(Func<RuleEvaluator> evaluators, ILogRecordTypeRegistry registry, IAlarmRequestSink sink) : IPartitionSubscriber
{
    private readonly Dictionary<int, RuleEvaluator> _evaluators = [];

    /// <inheritdoc />
    public int Order => 300;

    /// <inheritdoc />
    public string Name => "alarms";

    /// <inheritdoc />
    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(records);
        var evaluator = For(context.Partition);
        var requests = new List<AlarmRequest>();
        foreach (var record in records)
        {
            if (context.IsRecovering && record.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal))
            {
                sink.Replay(context, record);
                continue;
            }

            if (Map(record, context.IsRecovering) is { } input)
            {
                requests.AddRange(evaluator.Process(input));
            }
        }

        if (requests.Count > 0)
        {
            sink.Handle(context, requests);
        }
    }

    /// <inheritdoc />
    public void OnTick(PartitionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        sink.Tick(context);
        var requests = For(context.Partition).Process(new AlarmInput.TickInput(context.Now, context.IsRecovering));
        if (requests.Count > 0)
        {
            sink.Handle(context, requests);
        }
    }

    private RuleEvaluator For(int partition)
    {
        lock (_evaluators)
        {
            if (!_evaluators.TryGetValue(partition, out var evaluator))
            {
                _evaluators[partition] = evaluator = evaluators();
            }

            return evaluator;
        }
    }

    private AlarmInput? Map(LogRecord record, bool replay)
    {
        var e = record.Envelope;
        switch (e.Kind)
        {
            case RecordKinds.Event when e.Dev is { } device:
                var body = record.BodyAs<EventRecordBody>(registry);
                return new AlarmInput.EventInput(body.Path, device, new PayloadObject(body.Path, body.Severity.ToString(), e.Src ?? e.Ts, body.Payload), e.Ts, replay);
            case RecordKinds.Property when e.Dev is { } device && PropertyPath.Parse(record.BodyAs<PropertyRecordBody>(registry).Path).TryGetValue(out var path, out _):
                return new AlarmInput.StateInput(device, [path], e.Ts, replay);
            case RecordKinds.Health when e.Dev is { } device:
                var health = record.BodyAs<HealthRecordBody>(registry);
                return new AlarmInput.HealthInput(device, health.Connectivity, health.Faults, e.Ts, replay);
            default:
                return null;
        }
    }
}
