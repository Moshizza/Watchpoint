using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>
/// What scripts do to alarms, in the audit trail (spec ALM §7.4, AUD §4.1): raise, comment, acknowledge and close, each once its record is in the log. The id is
/// that of the record, so what a replay or a new owner of the partition writes again is stored once. What is only counted in an open alarm has no entry of its own.
/// </summary>
internal sealed class AlarmAudit(TimeProvider time, ILogger<AlarmAudit> logger, IAuditSink? sink = null) : IAsyncDisposable
{
    private readonly AuditOutbox _outbox = new(sink, time, ex => AlarmsLog.AuditFailed(logger, ex), (action, lost) => AlarmsLog.AuditLost(logger, action, lost));

    /// <summary>A record is in the log.</summary>
    /// <param name="record">The record.</param>
    /// <param name="reportAsked">Whether the alarm asks for a report when it is closed.</param>
    public void Logged(LogEnvelope record, bool reportAsked)
    {
        ArgumentNullException.ThrowIfNull(record);

        // What a script did itself: a rule that answers an event of a script is the system's doing.
        if (record.Corr.Script is not { } script || record.Origin.Type != RecordOriginType.Script || !_outbox.IsActive)
        {
            return;
        }

        try
        {
            var body = JsonSerializer.Deserialize(record.Body, AlarmJson.Info<AlarmTransitionBody>())!;
            var verb = record.Kind switch
            {
                "alarm.raised" => "raised",
                "alarm.commented" => "commented",
                "alarm.acknowledged" => "acknowledged",
                "alarm.closed" => reportAsked && string.IsNullOrWhiteSpace(body.Report) ? "closedWithoutReport" : "closed",
                _ => null,
            };
            if (verb is null)
            {
                return;
            }

            // Not the texts: they are in the alarm, and the audit is kept longer.
            var details = new JsonObject { ["rule"] = body.RuleKey, ["priority"] = body.Priority };
            if (body.Actor?.User is { } identity)
            {
                details["runsAs"] = identity.ToString("D");
            }

            if (script.Run is { } run)
            {
                details["run"] = run.Value.ToString("D");
            }

            List<AuditObjectRef> objects = [new("alarm", body.Id)];
            if (record.Dev is { } device)
            {
                objects.Add(new AuditObjectRef("device", device.Value));
            }

            _outbox.Add(new AuditRecord(
                new AuditAction("alarms." + verb), AuditOutcome.Success, new AuditActor(ActorKind.Script, script.Id.Value, script.Id.Value.ToString("D"), null, null, null, null),
                objects, null, JsonSerializer.SerializeToElement(details), verb == "closedWithoutReport" ? AuditSeverity.Sensitive : AuditSeverity.Normal, body.Id, record.Ts, record.Id));
        }
#pragma warning disable CA1031 // the audit never stops an alarm, whatever goes wrong here
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _outbox.NotMade(ex);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _outbox.DisposeAsync();
}
