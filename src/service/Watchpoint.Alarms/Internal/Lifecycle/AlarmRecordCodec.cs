using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using HistoryActor = Watchpoint.History.Contracts.AlarmActor;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>Maps alarm transitions to <c>alarm.*</c> log records and back (spec ALM §7.2, HIS §5).</summary>
/// <param name="registry">The record body registry.</param>
internal sealed class AlarmRecordCodec(ILogRecordTypeRegistry registry)
{
    /// <summary>Registers the alarm record kinds (idempotent; history registers the same body type).</summary>
    public void Register()
    {
        foreach (var kind in HistoryRecordKinds.AlarmKinds)
        {
            registry.Register(kind, 1, AlarmJson.Info<AlarmTransitionBody>());
        }
    }

    /// <summary>Builds the record of a transition: in the partition of the source device, correlated with the alarm.</summary>
    /// <param name="t">The transition.</param>
    /// <param name="sequenceKey">Makes the record id deterministic (a replay produces the same ids).</param>
    /// <param name="operation">The operation of a person that caused the transition: then the id comes from it (spec PIP §8.3).</param>
    /// <param name="notify">The notifications the transition asks for (<see cref="Actions.AlarmNotifications"/>).</param>
    /// <returns>The envelope.</returns>
    public LogEnvelope Envelope(AlarmTransition t, int sequenceKey, Guid? operation = null, JsonElement? notify = null)
    {
        var a = t.Alarm;
        var device = a.Source.Device;
        var body = Body(t) with { Notify = notify };
        var origin = t.Actor.Script is { } script ? new RecordOrigin(RecordOriginType.Script, script.Id.Value)
            : t.Actor.Automation is { } automation ? new RecordOrigin(RecordOriginType.Automation, automation.Value)
            : t.Actor.User is { } user ? new RecordOrigin(RecordOriginType.User, user.Value) : RecordOrigin.System;
        return new LogEnvelope(
            operation is { } o ? PartitionOperation.RecordId(o, a.Id.Value, sequenceKey) : DeterministicId(a.Id, t.Kind, t.At, sequenceKey), t.Kind, t.At, null, device is { } d ? Partitioning.Of(d) : 0, device, null, origin,
            new RecordCorrelation(Alarm: a.Id, AutomationRun: t.Actor.Run, Script: t.Actor.Script), registry.SerializeBody(t.Kind, body));
    }

    /// <summary>The body of a transition record.</summary>
    /// <param name="t">The transition.</param>
    /// <returns>The body.</returns>
    public static AlarmTransitionBody Body(AlarmTransition t)
    {
        var a = t.Alarm;
        JsonElement? detail = null;
        // Every record carries the title arguments: a node whose log no longer has the raise (lost or restored, PIP §5.6) knows the
        // alarm from its next change.
        var d = t.Detail is null ? new Dictionary<string, object?>(StringComparer.Ordinal) : new Dictionary<string, object?>(t.Detail, StringComparer.Ordinal);
        foreach (var (name, value) in a.Title.Args ?? new Dictionary<string, object?>())
        {
            // A string, or what a restored snapshot made of it.
            var text = value as string ?? (value is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : null);
            if ((name != "name" || a.Source.Automation is not null || a.Source.Script is not null) && text is not null)
            {
                d.TryAdd(RaiseSpec.TitleArgPrefix + name, text);
            }
        }

        if (a.Source.Automation is { } automation)
        {
            d["automation"] = automation.Value.ToString("D");
        }

        if (a.Source.Script is { } by)
        {
            d["script"] = by.Value.ToString("D");
        }

        if (d.Count > 0)
        {
            detail = JsonSerializer.SerializeToElement(d, AlarmJson.Info<Dictionary<string, object?>>());
        }

        return new AlarmTransitionBody(
            a.Id.Value, a.RuleId.Value, a.RuleKey, a.RuleVersion, State(a.State), a.Priority, a.InitialPriority, a.Count, a.RaisedAt,
            a.LastOccurrenceAt, a.Source.Device?.Value, a.Source.Device is null ? (short)1 : (short)0, a.AcknowledgedAt, a.AcknowledgedBy?.Value, a.ResolvedAt,
            a.ClosedAt, a.ClosedBy?.Value, a.Report, a.Owner is { } o ? JsonSerializer.SerializeToElement(o, AlarmJson.Info<AlarmOwner>()) : null,
            a.EscalationLevel, a.Procedure?.Value, a.ProcedureVersion, a.ProcedureAnswers.Values.Any(p => p.FalseAlarm) ? true : null,
            new HistoryActor(t.Actor.User?.Value, t.Actor.Session?.Value, (short)t.Actor.ClientKind, t.Actor.WorkstationId, t.Actor.WorkstationName), detail);
    }

    /// <summary>The state in history. By name: the two enums number their members differently.</summary>
    /// <param name="state">The state.</param>
    /// <returns>The same state.</returns>
    public static AlarmHistoryState State(AlarmState state) => state switch
    {
        AlarmState.Active => AlarmHistoryState.Active,
        AlarmState.Acknowledged => AlarmHistoryState.Acknowledged,
        AlarmState.ActiveResolved => AlarmHistoryState.ActiveResolved,
        AlarmState.Resolved => AlarmHistoryState.Resolved,
        AlarmState.Shelved => AlarmHistoryState.Shelved,
        AlarmState.Closed => AlarmHistoryState.Closed,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>The state of an alarm from the one in history.</summary>
    /// <param name="state">The state.</param>
    /// <returns>The same state.</returns>
    public static AlarmState State(AlarmHistoryState state) => state switch
    {
        AlarmHistoryState.Active => AlarmState.Active,
        AlarmHistoryState.Acknowledged => AlarmState.Acknowledged,
        AlarmHistoryState.ActiveResolved => AlarmState.ActiveResolved,
        AlarmHistoryState.Resolved => AlarmState.Resolved,
        AlarmHistoryState.Shelved => AlarmState.Shelved,
        AlarmHistoryState.Closed => AlarmState.Closed,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>
    /// A deterministic UUIDv7: the unix milliseconds of the transition, then its sequence in the batch (12 bits), then a hash. The alarm timeline
    /// orders by (time, record id) (HIS §5), so transitions of one batch at the same instant (resolved then closed…) keep their order.
    /// </summary>
    internal static Guid DeterministicId(AlarmId alarm, string kind, DateTimeOffset at, int key)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{alarm.Value:N}|{kind}|{at.UtcTicks}|{key}"));
        var bytes = new byte[16];
        var ms = at.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(ms >> (8 * (5 - i)));
        }

        var sequence = Math.Clamp(key, 0, 0xFFF);
        bytes[6] = (byte)(0x70 | (sequence >> 8));
        bytes[7] = (byte)sequence;
        hash.AsSpan(0, 8).CopyTo(bytes.AsSpan(8));
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
