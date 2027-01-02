using Watchpoint.Events.Contracts;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Lists device event definitions and the system event catalogue (spec EVT §9).</summary>
internal sealed class EventTypeLister(ITypeCatalog types, ISystemEventCatalogue catalogue) : IEventTypeLister
{
    public IReadOnlyList<EventTypeInfo> List()
    {
        List<EventTypeInfo> list = [];
        foreach (var type in types.List(new TypeQuery()))
        {
            foreach (var (path, definition) in type.Events)
            {
                var text = path.ToString();
                var dot = text.IndexOf('.', StringComparison.Ordinal);
                var key = dot > 0 ? $"capabilities.{text[..dot]}.events.{text[(dot + 1)..]}.title" : $"events.{text}.title";
                list.Add(new EventTypeInfo(text, "device", Camel(definition.Severity), key, type.Ref.Id.Value));
            }
        }

        foreach (var d in catalogue.All)
        {
            list.Add(new EventTypeInfo(d.Kind, "system", Camel(d.Severity), d.TitleKey, null, d.Title));
        }

        return [.. list.OrderBy(i => i.Kind, StringComparer.Ordinal).ThenBy(i => i.TypeId, StringComparer.Ordinal)];
    }

    private static string Camel(Severity s)
    {
        var name = s.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}
