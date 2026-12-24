using System.Collections.Frozen;
using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Privacy;

/// <summary>The personal fields that the types of the catalogue declare for their events (spec HIS §12). Thread-safe.</summary>
internal sealed class PersonalFields(ITypeCatalog catalog)
{
    private volatile Declared? _declared;

    /// <summary>The fields declared for an event kind by any type; for a device whose type is not known.</summary>
    public IReadOnlyCollection<string> OfEvent(string kind) => Current().ByKind.GetValueOrDefault(kind) ?? [];

    /// <summary>
    /// The fields that the events of the property's capability declare: MOD marks fields of events only, and a property such as
    /// <c>accessEvents.lastAccess</c> repeats them.
    /// </summary>
    public IReadOnlyCollection<string> OfProperty(string path) => Current().ByCapability.GetValueOrDefault(Capability(path)) ?? [];

    public IReadOnlyCollection<HistoryPersonalField> All() => Current().All;

    private static string Capability(string path) => path.Split('.', 2)[0];

    private Declared Current()
    {
        var revision = catalog.Revision;
        if (_declared is { } known && known.Revision == revision)
        {
            return known;
        }

        HistoryPersonalField[] all =
        [
            .. catalog.List(new TypeQuery())
                .SelectMany(t => t.Events.Values)
                .SelectMany(e => e.PersonalDataFields.Select(f => new HistoryPersonalField(e.Path.Value, f)))
                .Distinct(),
        ];
        return _declared = new Declared(revision, all, Group(all, f => f.Kind), Group(all, f => Capability(f.Kind)));
    }

    private static FrozenDictionary<string, FrozenSet<string>> Group(HistoryPersonalField[] fields, Func<HistoryPersonalField, string> key) =>
        fields.GroupBy(key, f => f.Field, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.ToFrozenSet(StringComparer.Ordinal), StringComparer.Ordinal);

    private sealed record Declared(
        long Revision,
        HistoryPersonalField[] All,
        FrozenDictionary<string, FrozenSet<string>> ByKind,
        FrozenDictionary<string, FrozenSet<string>> ByCapability);
}
