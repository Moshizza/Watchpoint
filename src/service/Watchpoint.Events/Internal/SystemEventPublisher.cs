using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Publishes system events to the log (spec EVT §6).</summary>
internal sealed class SystemEventPublisher(
    ISystemEventCatalogue catalogue, IEventLogWriter writer, ILogRecordTypeRegistry registry, TimeProvider time) : ISystemEventPublisher
{
    public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
        PublishAsync(Guid.CreateVersion7(), kind, payload, relatedEntity, origin, ct);

    public async ValueTask PublishAsync(
        Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(origin);
        var definition = catalogue.Find(kind) ?? throw new ArgumentException($"System event kind '{kind}' is not registered.", nameof(kind));
        var errors = definition.Payload.Validate(PayloadJson.ToPlain(payload));
        if (errors.Count > 0)
        {
            throw new ArgumentException($"The payload of '{kind}' does not match its definition: {string.Join(", ", errors.Select(e => e.Path))}.", nameof(payload));
        }

        if (definition.DeviceBound && relatedEntity is null)
        {
            throw new ArgumentException($"System event '{kind}' is device-bound and needs a related entity.", nameof(relatedEntity));
        }

        var body = new SysEventBody(kind, payload, definition.Severity, definition.PersonalDataFields.Count == 0 ? null : definition.PersonalDataFields);
        var json = registry.SerializeBody(HistoryRecordKinds.SysEvent, body);
        var now = time.GetUtcNow();
        if (definition.DeviceBound)
        {
            var device = DeviceId.From(relatedEntity!.Value);
            var envelope = new LogEnvelope(eventId, HistoryRecordKinds.SysEvent, now, null, Partitioning.Of(device), device, null, origin, RecordCorrelation.None, json);
            await writer.AppendAsync([envelope], ct).ConfigureAwait(false);
        }
        else
        {
            var envelope = new LogEnvelope(eventId, HistoryRecordKinds.SysEvent, now, null, 0, null, null, origin, RecordCorrelation.None, json);
            await writer.AppendGlobalAsync(LogStream.Sys, envelope, ct).ConfigureAwait(false);
        }
    }
}
