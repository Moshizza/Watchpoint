using Watchpoint.Alarms.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>The site as the rule compiler sees it: the type catalogue, the system event catalogue and the calendars (spec ALM §4.2).</summary>
/// <param name="catalog">The type catalogue.</param>
/// <param name="systemEvents">The system event catalogue.</param>
/// <param name="calendars">The calendars.</param>
/// <param name="procedures">The procedures.</param>
internal sealed class SiteRuleEnvironment(ITypeCatalog catalog, ISystemEventCatalogue systemEvents, ICalendarProbe calendars, Procedures.IProcedureCatalog? procedures = null)
    : IRuleEnvironment
{
    /// <inheritdoc />
    public IReadOnlySet<string> Calendars { get; } = new CalendarSet(calendars);

    /// <inheritdoc />
    public IReadOnlyList<DeviceTypeDefinition> TypesInScope(RuleScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.System)
        {
            return [];
        }

        return [.. catalog.List(new TypeQuery(Role: TypeRole.Device, Category: scope.Categories is { Count: 1 } one ? one[0] : null))
            .Where(t => (scope.Types is not { } types || t.Lineage.Any(l => types.Contains(l.Id)))
                && (scope.Categories is not { } categories || categories.Contains(t.Category)))];
    }

    /// <inheritdoc />
    public bool TryGetEvent(string kind, IReadOnlyList<DeviceTypeDefinition> types, out EventDefinition? definition)
    {
        definition = null;
        if (kind.StartsWith("sysevent:", StringComparison.Ordinal))
        {
            return systemEvents.Find(kind["sysevent:".Length..]) is not null;
        }

        if (kind.StartsWith("command.", StringComparison.Ordinal))
        {
            return true;
        }

        if (!EventPath.Parse(kind).TryGetValue(out var path, out _))
        {
            return false;
        }

        foreach (var type in types)
        {
            if (type.Events.TryGetValue(path, out var found))
            {
                definition = found;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public bool ProcedureExists(ProcedureId id) => procedures?.Current(id) is not null;

    private sealed class CalendarSet(ICalendarProbe probe) : IReadOnlySet<string>
    {
        public int Count => 0;

        public bool Contains(string item) => probe.Exists(item);

        public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public bool IsProperSubsetOf(IEnumerable<string> other) => throw new NotSupportedException();

        public bool IsProperSupersetOf(IEnumerable<string> other) => throw new NotSupportedException();

        public bool IsSubsetOf(IEnumerable<string> other) => throw new NotSupportedException();

        public bool IsSupersetOf(IEnumerable<string> other) => throw new NotSupportedException();

        public bool Overlaps(IEnumerable<string> other) => throw new NotSupportedException();

        public bool SetEquals(IEnumerable<string> other) => throw new NotSupportedException();
    }
}
