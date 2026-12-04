using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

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
/// before alarms). Derived record ids are deterministic so a replay never duplicates them.
/// </summary>
internal sealed class HealthEventDeriver(ILogRecordTypeRegistry registry, IServerAvailability servers, EventsMetrics? metrics = null) : IPartitionSubscriber
{
    public const string WentOffline = "health.wentOffline";
    public const string CameOnline = "health.cameOnline";
    public const string FaultRaised = "health.faultRaised";
    public const string FaultCleared = "health.faultCleared";

    private readonly Dictionary<Guid, Known> _known = [];

    public int Order => 150;

    public string Name => "events.health";

    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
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
            _known.TryGetValue(entity.Value, out var previous);
            previous ??= new Known(Connectivity.Unknown, [], null);
            var suppress = e.Dev is { } device && servers.IsServerUnavailable(device);

            if (!suppress)
            {
                Derive(context, record, previous, body);
            }

            _known[entity.Value] = new Known(
                body.Connectivity,
                body.Faults,
                body.Connectivity == Connectivity.Offline
                    ? previous.OfflineSince ?? e.Ts
                    : previous.Connectivity is Connectivity.Offline or Connectivity.Unknown && body.Connectivity is Connectivity.Online or Connectivity.Degraded ? null : previous.OfflineSince);
        }
    }

    private void Derive(PartitionContext context, LogRecord record, Known previous, HealthRecordBody body)
    {
        if (body.Connectivity == Connectivity.Offline && previous.Connectivity != Connectivity.Offline)
        {
            var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal);
            if (body.Reason is { } reason)
            {
                payload["reason"] = WpValue.String(reason);
            }

            Emit(context, record, WentOffline, Severity.Offline, payload, null);
        }
        else if (body.Connectivity is Connectivity.Online or Connectivity.Degraded && previous.Connectivity is Connectivity.Offline or Connectivity.Unknown)
        {
            var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal);
            if (previous.OfflineSince is { } since && record.Envelope.Ts >= since)
            {
                payload["downtime"] = WpValue.Duration(record.Envelope.Ts - since);
            }

            Emit(context, record, CameOnline, Severity.Normal, payload, null);
        }

        foreach (var fault in body.Faults.Except(previous.Faults, StringComparer.Ordinal))
        {
            Emit(context, record, FaultRaised, Severity.Fault, new Dictionary<string, WpValue> { ["fault"] = WpValue.String(fault) }, fault);
        }

        foreach (var fault in previous.Faults.Except(body.Faults, StringComparer.Ordinal))
        {
            Emit(context, record, FaultCleared, Severity.Normal, new Dictionary<string, WpValue> { ["fault"] = WpValue.String(fault) }, fault);
        }
    }

    private void Emit(PartitionContext context, LogRecord source, string path, Severity severity, Dictionary<string, WpValue> payload, string? detail)
    {
        var e = source.Envelope;
        var body = new EventRecordBody(path, payload, severity);
        var id = DeterministicId.From(e.Id, detail is null ? path : $"{path}:{detail}");
        context.Emit(new LogEnvelope(
            id, RecordKinds.Event, e.Ts, e.Src, e.P, e.Dev, e.Srv, RecordOrigin.System, e.Corr, registry.SerializeBody(RecordKinds.Event, body)));
        metrics?.Recorded("health", severity);
    }

    private sealed record Known(Connectivity Connectivity, IReadOnlyList<string> Faults, DateTimeOffset? OfflineSince);
}
