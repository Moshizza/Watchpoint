using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Tells whether the server hosting a device is offline or unknown (spec EVT §5).</summary>
internal interface IServerAvailability
{
    /// <summary>Returns whether the hosting server of <paramref name="device"/> is unavailable.</summary>
    /// <param name="device">The device.</param>
    /// <returns><see langword="true"/> when its health is caused by its server.</returns>
    bool IsServerUnavailable(DeviceId device);
}

/// <summary>
/// Derives <c>health.*</c> events from <c>health</c> records (spec EVT §5), a partition subscriber at order 150 (after state and
/// before alarms). Derived record ids are deterministic so a replay never duplicates them. What was before is remembered per partition:
/// the workers of all partitions call this one instance at once. It is the state after a recovery, so a restart or another node is no change.
/// </summary>
internal sealed class HealthEventDeriver(ILogRecordTypeRegistry registry, IServerAvailability servers, IPartitionStates states, EventsMetrics? metrics = null)
    : IPartitionSubscriber
{
    public const string WentOffline = "health.wentOffline";
    public const string CameOnline = "health.cameOnline";
    public const string FaultRaised = "health.faultRaised";
    public const string FaultCleared = "health.faultCleared";

    private readonly Dictionary<Guid, Known>[] _known = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(_ => new Dictionary<Guid, Known>())];

    public int Order => 150;

    public string Name => "events.health";

    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);
        Process(context.Partition, records, context.Emit);
    }

    /// <summary>The state module (order 100) is complete: what it holds is what was before the next record (spec PIP §7.4).</summary>
    public void OnRecoveryCompleted(int partition, long lastSequence)
    {
        var known = _known[partition];
        known.Clear();
        foreach (var state in states.OfPartition(partition).Where(s => s.Health.LastContact is not null))
        {
            var health = state.Health;
            known[state.EntityId] = new Known(health.Connectivity, health.Faults, health.Connectivity == Connectivity.Offline ? health.Since : null);
        }
    }

    /// <summary>Derives the follow-up events of a batch of records (the pure part of <see cref="OnRecords"/>).</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="records">Its records, in order.</param>
    /// <param name="emit">Receives each derived <c>event</c> record.</param>
    internal void Process(int partition, IReadOnlyList<LogRecord> records, Action<LogEnvelope> emit)
    {
        var known = _known[partition];
        foreach (var record in records)
        {
            var e = record.Envelope;
            if (e.Kind != RecordKinds.Health)
            {
                continue;
            }

            var entity = e.Dev?.Value ?? e.Srv?.Value;
            if (entity is null)
            {
                continue;
            }

            var body = record.BodyAs<HealthRecordBody>(registry);
            known.TryGetValue(entity.Value, out var previous);
            previous ??= new Known(Connectivity.Unknown, [], null);
            var suppress = e.Dev is { } device && servers.IsServerUnavailable(device);

            if (!suppress)
            {
                Derive(emit, record, previous, body);
            }

            known[entity.Value] = new Known(
                body.Connectivity,
                body.Faults,
                body.Connectivity == Connectivity.Offline
                    ? previous.OfflineSince ?? e.Ts
                    : previous.Connectivity is Connectivity.Offline or Connectivity.Unknown && body.Connectivity is Connectivity.Online or Connectivity.Degraded ? null : previous.OfflineSince);
        }
    }

    private void Derive(Action<LogEnvelope> emit, LogRecord record, Known previous, HealthRecordBody body)
    {
        if (body.Connectivity == Connectivity.Offline && previous.Connectivity != Connectivity.Offline)
        {
            var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal);
            if (body.Reason is { } reason)
            {
                payload["reason"] = WpValue.String(reason);
            }

            Emit(emit, record, WentOffline, Severity.Offline, payload, null);
        }
        else if (body.Connectivity is Connectivity.Online or Connectivity.Degraded && previous.Connectivity is Connectivity.Offline or Connectivity.Unknown)
        {
            var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal);
            if (previous.OfflineSince is { } since && record.Envelope.Ts >= since)
            {
                payload["downtime"] = WpValue.Duration(record.Envelope.Ts - since);
            }

            Emit(emit, record, CameOnline, Severity.Normal, payload, null);
        }

        foreach (var fault in body.Faults.Except(previous.Faults, StringComparer.Ordinal))
        {
            Emit(emit, record, FaultRaised, Severity.Fault, new Dictionary<string, WpValue> { ["fault"] = WpValue.String(fault) }, fault);
        }

        foreach (var fault in previous.Faults.Except(body.Faults, StringComparer.Ordinal))
        {
            Emit(emit, record, FaultCleared, Severity.Normal, new Dictionary<string, WpValue> { ["fault"] = WpValue.String(fault) }, fault);
        }
    }

    private void Emit(Action<LogEnvelope> emit, LogRecord source, string path, Severity severity, Dictionary<string, WpValue> payload, string? detail)
    {
        var e = source.Envelope;
        var body = new EventRecordBody(path, payload, severity);
        var id = DeterministicId.From(e.Id, detail is null ? path : $"{path}:{detail}");
        emit(new LogEnvelope(
            id, RecordKinds.Event, e.Ts, e.Src, e.P, e.Dev, e.Srv, RecordOrigin.System, e.Corr, registry.SerializeBody(RecordKinds.Event, body)));
        metrics?.Recorded("health", severity);
    }

    private sealed record Known(Connectivity Connectivity, IReadOnlyList<string> Faults, DateTimeOffset? OfflineSince);
}
