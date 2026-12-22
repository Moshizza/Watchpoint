using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal.Live;

/// <summary>Projects log records straight to journal events for the live topic (spec EVT §8).</summary>
internal sealed class RecordProjector(ILogRecordTypeRegistry registry, IEventSourceResolver sources, ITypeCatalog catalog)
{
    /// <summary>Whether a record kind is part of the journal.</summary>
    /// <param name="kind">The record kind.</param>
    /// <returns><see langword="true"/> for <c>event</c>, <c>sysevent</c>, <c>operator.note</c>, <c>alarm.*</c> (except the notification status of
    /// NOT, which belongs to the alarm timeline only) and <c>command.*</c>.</returns>
    public static bool IsJournalKind(string kind) =>
        kind is RecordKinds.Event or HistoryRecordKinds.SysEvent or HistoryRecordKinds.OperatorNote
        || (kind.StartsWith("alarm.", StringComparison.Ordinal) && kind != HistoryRecordKinds.AlarmNotificationStatus)
        || kind.StartsWith("command.", StringComparison.Ordinal);

    /// <summary>Projects a record.</summary>
    /// <param name="record">The record.</param>
    /// <param name="global">Whether it was read from the system stream (sequence 0).</param>
    /// <returns>The event, or <see langword="null"/> when the record is not part of the journal.</returns>
    public JournalEvent? Project(LogRecord record, bool global = false)
    {
        var e = record.Envelope;
        var resolved = e.Dev is { } d ? sources.ForDevice(d) : e.Srv is { } s ? sources.ForServer(s) : null;
        var seq = global ? 0 : record.Sequence;
        Dictionary<string, WpValue> payload;
        string kind, titleKey;
        EventCategory category;
        Severity severity;
        IReadOnlyList<string> personal = [];
        switch (e.Kind)
        {
            case RecordKinds.Event:
                {
                    var body = record.BodyAs<EventRecordBody>(registry);
                    payload = new Dictionary<string, WpValue>(body.Payload, StringComparer.Ordinal);
                    kind = body.Path;
                    category = body.Path.StartsWith("health.", StringComparison.Ordinal) ? EventCategory.Health : EventCategory.Device;
                    severity = body.Severity;
                    var dot = body.Path.IndexOf('.', StringComparison.Ordinal);
                    titleKey = dot > 0 ? $"capabilities.{body.Path[..dot]}.events.{body.Path[(dot + 1)..]}.title" : $"events.{body.Path}.title";
                    personal = PersonalFieldsOf(resolved, body.Path);
                    break;
                }

            case HistoryRecordKinds.SysEvent:
                {
                    var body = record.BodyAs<SysEventBody>(registry);
                    payload = new Dictionary<string, WpValue>(body.Payload, StringComparer.Ordinal);
                    kind = body.Kind;
                    category = EventCategory.System;
                    severity = body.Severity ?? Severity.Normal;
                    titleKey = $"events.{body.Kind}.title";
                    personal = body.PersonalFields ?? [];
                    break;
                }

            case HistoryRecordKinds.OperatorNote:
                {
                    var body = record.BodyAs<OperatorNoteBody>(registry);
                    payload = new Dictionary<string, WpValue> { ["text"] = WpValue.String(body.Text) };
                    if (body.Location is { } location)
                    {
                        payload["location"] = WpValue.String(location.ToString("D"));
                    }

                    kind = HistoryRecordKinds.OperatorNote;
                    category = EventCategory.Operator;
                    severity = Severity.Normal;
                    titleKey = "events.operator.note";
                    break;
                }

            default:
                if (!IsJournalKind(e.Kind))
                {
                    return null;
                }

                payload = [];
                kind = e.Kind;
                category = e.Kind.StartsWith("alarm.", StringComparison.Ordinal) ? EventCategory.Alarm : EventCategory.Command;
                severity = Severity.Normal;
                titleKey = $"events.{e.Kind}.title";
                break;
        }

        var args = new List<(string, object?)>();
        foreach (var (name, value) in payload.Where(p => !personal.Contains(p.Key, StringComparer.Ordinal)))
        {
            args.Add((name, value.Kind is WpValueKind.Bool or WpValueKind.Int ? (value.Kind == WpValueKind.Bool ? value.AsBool() : value.AsInt()) : PayloadJson.Text(value)));
        }

        if (resolved is not null && category is EventCategory.Device or EventCategory.Health && resolved.Source.DisplayName is { } name2)
        {
            args.RemoveAll(a => a.Item1 == "device");
            args.Add(("device", name2));
        }

        return new JournalEvent(e.Id, seq, kind, category, severity, e.Src, e.Ts, resolved?.Source, e.Origin, payload, Message.Of(titleKey, [.. args]), e.Corr, personal);
    }

    private IReadOnlyList<string> PersonalFieldsOf(ResolvedSource? source, string path)
    {
        if (source is null || !EventPath.Parse(path).TryGetValue(out var eventPath, out _)
            || !catalog.Get(source.Type).TryGetValue(out var type, out _)
            || !type.Events.TryGetValue(eventPath, out var definition))
        {
            return [];
        }

        return definition.PersonalDataFields;
    }
}
