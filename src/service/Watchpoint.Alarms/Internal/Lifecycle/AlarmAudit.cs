using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>
/// What people, automations and scripts do to alarms, in the audit trail (spec ALM §7.6, AUD §4.1): each once its record is in the log. The id is that of the
/// record, so what a replay or a new owner of the partition writes again is stored once. What the service does by itself has no entry, nor what is only counted
/// in an open alarm. To raise and to comment are in the audit for scripts only.
/// </summary>
internal sealed class AlarmAudit(TimeProvider time, ILogger<AlarmAudit> logger, IAuditSink? sink = null, IUserNames? names = null) : IAuditQueueStatistics, IAsyncDisposable
{
    private readonly AuditOutbox _outbox = new(sink, time, ex => AlarmsLog.AuditFailed(logger, ex), (action, lost) => AlarmsLog.AuditLost(logger, action, lost));

    /// <inheritdoc />
    public AuditQueueBacklog Read() => _outbox.Read();

    /// <summary>A record is in the log.</summary>
    /// <param name="record">The record.</param>
    /// <param name="reportAsked">Whether the alarm asks for a report when it is closed.</param>
    public void Logged(LogEnvelope record, bool reportAsked)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Kind is not ("alarm.raised" or "alarm.commented" or "alarm.acknowledged" or "alarm.closed" or "alarm.shelved" or "alarm.transferred")
            || (record.Corr.Script is null && record.Kind is "alarm.raised" or "alarm.commented"))
        {
            return;
        }

        Guard(() =>
        {
            var body = JsonSerializer.Deserialize(record.Body, AlarmJson.Info<AlarmTransitionBody>())!;
            if (ActorOf(record, body.Actor) is not { } actor)
            {
                return;
            }

            var verb = record.Kind switch
            {
                "alarm.raised" => "raised",
                "alarm.commented" => "commented",
                "alarm.acknowledged" => "acknowledged",
                "alarm.shelved" => "shelved",
                "alarm.transferred" => "transferred",
                _ => reportAsked && string.IsNullOrWhiteSpace(body.Report) ? "closedWithoutReport" : "closed",
            };

            // Not the texts: they are in the alarm, and the audit is kept longer.
            var details = new JsonObject { ["rule"] = body.RuleKey, ["priority"] = body.Priority };
            if (actor.Kind == ActorKind.User)
            {
                Session(details, body.Actor!.Session, body.Actor.WorkstationName);
            }
            else if (body.Actor?.User is { } identity)
            {
                details["runsAs"] = identity.ToString("D");
            }

            if ((record.Corr.Script is { } script ? script.Run?.Value : record.Corr.AutomationRun?.Value) is { } run)
            {
                details["run"] = run.ToString("D");
            }

            List<AuditObjectRef> objects = [new("alarm", body.Id)];
            if (record.Dev is { } device)
            {
                objects.Add(new AuditObjectRef("device", device.Value));
            }

            _outbox.Add(new AuditRecord(
                new AuditAction("alarms." + verb), AuditOutcome.Success, actor, objects, null, JsonSerializer.SerializeToElement(details),
                verb == "closedWithoutReport" ? AuditSeverity.Sensitive : AuditSeverity.Normal, body.Id, record.Ts, record.Id));
        });
    }

    /// <summary>Somebody switched the sound of the alarms off on their screens. No alarm changes, so there is no record of the log.</summary>
    /// <param name="actor">The person. The same request again is stored once.</param>
    /// <param name="duration">For how long.</param>
    public void Muted(Contracts.AlarmActor actor, TimeSpan duration) => Guard(() =>
    {
        var now = time.GetUtcNow();
        var details = new JsonObject { ["until"] = (now + duration).ToString("O"), ["seconds"] = (long)duration.TotalSeconds };
        Session(details, actor.Session?.Value, actor.WorkstationName);
        _outbox.Add(new AuditRecord(
            new AuditAction("alarms.muted"), AuditOutcome.Success, Person(actor.User!.Value, actor.ClientKind, actor.WorkstationId), [], null, JsonSerializer.SerializeToElement(details),
            AuditSeverity.Normal, null, now, actor.Request ?? Guid.CreateVersion7(now)));
    });

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _outbox.DisposeAsync();

    private static void Session(JsonObject details, Guid? session, string? workstationName)
    {
        if (session is { } id)
        {
            details["session"] = id.ToString("D");
        }

        if (workstationName is not null)
        {
            // What the client called it: nobody checked that (IDN §12). A workstation that is known is in the actor.
            details["workstationName"] = workstationName;
        }
    }

    /// <summary>Who did it; <see langword="null"/>: the service by itself, such as an alarm that closes when it is over.</summary>
    private AuditActor? ActorOf(LogEnvelope record, History.Contracts.AlarmActor? by)
    {
        if (record.Corr.Script is { } script)
        {
            return new AuditActor(ActorKind.Script, script.Id.Value, script.Id.Value.ToString("D"), null, null, null, null);
        }

        if (by?.User is not { } user)
        {
            return null;
        }

        if (record.Corr.AutomationRun is not null)
        {
            // Records of earlier versions name the run only.
            var automation = record.Origin.Type == RecordOriginType.Automation ? record.Origin.Id : null;
            return new AuditActor(ActorKind.Automation, automation, automation?.ToString("D") ?? "automation", null, null, null, null);
        }

        return Person(UserId.From(user), by.ClientKind is { } client ? (ClientKind)client : null, by.Workstation);
    }

    private AuditActor Person(UserId user, ClientKind? client, string? workstation) =>
        AuditActor.User(user.Value, names?.NameOf(user) ?? user.Value.ToString("D"), client is { } kind ? Enum.Parse<AuditClientKind>(kind.ToString()) : null, workstation);

    /// <summary>The audit never stops an alarm, whatever goes wrong here.</summary>
    private void Guard(Action record)
    {
        if (!_outbox.IsActive)
        {
            return;
        }

        try
        {
            record();
        }
#pragma warning disable CA1031 // see above
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _outbox.NotMade(ex);
        }
    }
}
