using System.Globalization;
using System.Text.Json;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using HistoryEvent = Watchpoint.History.Contracts.JournalEvent;

namespace Watchpoint.Events.Internal;

/// <summary>Projects history rows to journal events with a source snapshot and a translatable title (spec EVT §4).</summary>
internal static class JournalProjector
{
    /// <summary>Projects one history event.</summary>
    /// <param name="e">The history event.</param>
    /// <returns>The journal event.</returns>
    public static JournalEvent Project(HistoryEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var payload = PayloadJson.FromStored(e.Payload);
        List<string> personal = [];
        if (e.Personal is { ValueKind: JsonValueKind.Object } p)
        {
            foreach (var (name, value) in PayloadJson.FromStored(p))
            {
                payload[name] = value;
                personal.Add(name);
            }
        }

        EventSource? source = e.Source is { } s
            ? new EventSource(
                s.EntityId, s.IsServer, s.DisplayName, s.TypeId, s.LocationId is { } l ? LocationId.From(l) : null, s.LocationNames,
                s.ServerId is { } sv ? ServerId.From(sv) : null, s.TagKeys)
            : null;
        return new JournalEvent(
            e.Id, e.Sequence, e.Kind, e.Category, e.Severity, e.SourceTime, e.ReceivedTime, source, e.Origin,
            payload, TitleOf(e), e.Correlation, personal);
    }

    private static Message TitleOf(HistoryEvent e)
    {
        List<(string, object?)> args = [];
        if (e.TitleArgs.ValueKind == JsonValueKind.Object)
        {
            foreach (var (name, value) in PayloadJson.FromStored(e.TitleArgs))
            {
                args.Add((name, ToArg(value)));
            }
        }

        return Message.Of(e.TitleKey, [.. args]);
    }

    private static object? ToArg(WpValue value) => value.Kind switch
    {
        WpValueKind.Null => null,
        WpValueKind.Bool => value.AsBool(),
        WpValueKind.Int => value.AsInt(),
        WpValueKind.Decimal => value.AsDecimal(),
        WpValueKind.Timestamp => value.AsTimestamp().ToString("O", CultureInfo.InvariantCulture),
        WpValueKind.Duration => value.AsDuration().TotalSeconds,
        _ => PayloadJson.Text(value),
    };
}
