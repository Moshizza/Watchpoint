using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Privacy;

/// <summary>The personal fields that the types of the catalogue declare for their events (spec HIS §12), for the purge. Thread-safe.</summary>
internal sealed class PersonalFields(ITypeCatalog catalog)
{
    private volatile Declared? _declared;

    public IReadOnlyCollection<HistoryPersonalField> All()
    {
        var revision = catalog.Revision;
        if (_declared is { } known && known.Revision == revision)
        {
            return known.All;
        }

        HistoryPersonalField[] all =
        [
            .. catalog.List(new TypeQuery())
                .SelectMany(t => t.Events.Values)
                .SelectMany(e => e.PersonalDataFields.Select(f => new HistoryPersonalField(e.Path.Value, f)))
                .Distinct(),
        ];
        _declared = new Declared(revision, all);
        return all;
    }

    private sealed record Declared(long Revision, HistoryPersonalField[] All);
}
