using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Writes the events of scripts as system events, with the title their author gave them and the script they come from.</summary>
internal sealed class ScriptEvents(IEventLogWriter writer, ILogRecordTypeRegistry registry, TimeProvider time) : IScriptEvents
{
    public async ValueTask EmitAsync(Guid eventId, SystemEventDefinition definition, IReadOnlyDictionary<string, WpValue> payload, ScriptCause cause, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(cause);
        var body = new SysEventBody(definition.Kind, payload, definition.Severity, definition.PersonalDataFields.Count == 0 ? null : definition.PersonalDataFields, definition.Title);
        var envelope = new LogEnvelope(eventId, HistoryRecordKinds.SysEvent, time.GetUtcNow(), null, 0, null, null, new RecordOrigin(RecordOriginType.Script, cause.Id.Value),
            new RecordCorrelation(Script: cause), registry.SerializeBody(HistoryRecordKinds.SysEvent, body));
        await writer.AppendGlobalAsync(LogStream.Sys, envelope, ct).ConfigureAwait(false);
    }
}
