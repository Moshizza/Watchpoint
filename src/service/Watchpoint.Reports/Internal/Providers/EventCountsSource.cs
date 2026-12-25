using System.Text.Json;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Storage.Contracts;
using EventQuery = Watchpoint.Events.Contracts.EventQuery;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary><c>events.counts</c>: numbers of events per period, kind, category, severity or location; at most a month.</summary>
internal sealed class EventCountsSource(IEventReader events, IEventTypeLister types, LocationNames locations) : IReportDataSource
{
    private static readonly IReadOnlyList<string> _groups = ["kind", "category", "severity", "location"];
    private static readonly IReadOnlyList<string> _severities = [.. Enum.GetNames<Severity>().Select(Terms.Camel)];

    public DataSourceDescriptor Descriptor { get; } = new("events.counts", [EventPermissions.View],
        [
            SourceArguments.Range, SourceArguments.Locations, SourceArguments.Period,
            new(SourceArguments.GroupByName, ParameterKind.Enum, Options: _groups), new(SourceArguments.ThenByName, ParameterKind.Enum, Options: _groups),
            new("minSeverity", ParameterKind.Enum, Options: _severities),
        ],
        [
            new("period", DataType.Date), new("kind", DataType.Term), new("category", DataType.Term, [.. Enum.GetNames<EventCategory>().Select(c => Terms.Category(Terms.Camel(c)))]),
            new("severity", DataType.Term, [.. _severities.Select(Terms.Severity)]), new("location", DataType.Text), new("count", DataType.WholeNumber),
        ], Aggregated: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var period = SourceArguments.TextOf(arguments, SourceArguments.PeriodName);
        var query = new EventQuery(from, to, LocationsSubtree: SourceArguments.LocationsOf(arguments),
            MinSeverity: SourceArguments.TextOf(arguments, "minSeverity") is { } min ? Enum.Parse<Severity>(min, ignoreCase: true) : null);
        var result = await events.StatsAsync(context.Reader, query, period, context.TimeZone,
            [.. SourceArguments.GroupsOf(arguments).Select(g => Enum.Parse<HistoryEventGroup>(g, ignoreCase: true))], AlarmStatsQuery.MaxRows, ct).ConfigureAwait(false);
        if (!result.TryGetValue(out var rows, out var error))
        {
            return error;
        }

        var titles = rows.Any(r => r.Kind is not null)
            ? types.List().GroupBy(t => t.Kind, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().TitleKey, StringComparer.Ordinal)
            : [];
        return new DataSet(Descriptor.Columns,
            [.. rows.Select(r => new object?[]
            {
                r.Period, r.Kind is { } kind ? titles.GetValueOrDefault(kind, kind) : null, r.Category is { } c ? Terms.Category(Terms.Camel(((EventCategory)c).ToString())) : null,
                r.Severity is { } s ? Terms.Severity(Terms.Camel(((Severity)s).ToString())) : null, locations.NameOf(r.LocationId, context.Culture), r.Count,
            })],
            rows.Count == AlarmStatsQuery.MaxRows, SourceArguments.PeriodsOf(period, from, to, context.TimeZone));
    }
}
