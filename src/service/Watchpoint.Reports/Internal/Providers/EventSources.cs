using System.Text.Json;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary><c>events.list</c>: the events, newest first; personal data is masked as in the journal.</summary>
internal sealed class EventListSource(IEventReader events, LocationNames locations) : IReportDataSource
{
    private static readonly IReadOnlyList<string> _severities = [.. Enum.GetNames<Severity>().Select(Terms.Camel)];

    public DataSourceDescriptor Descriptor { get; } = new("events.list", [EventPermissions.View],
        [SourceArguments.Range, SourceArguments.Locations, new("kind", ParameterKind.Text), new("minSeverity", ParameterKind.Enum, Options: _severities)],
        [
            new("time", DataType.Time), new("severity", DataType.Term, [.. _severities.Select(Terms.Severity)]), new("kind", DataType.Term), new("source", DataType.Text),
            new("location", DataType.Text), new("category", DataType.Term),
        ]);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var query = new EventQuery(from, to, Kinds: SourceArguments.TextOf(arguments, "kind") is { Length: > 0 } kind ? [kind] : null, LocationsSubtree: SourceArguments.LocationsOf(arguments),
            MinSeverity: SourceArguments.TextOf(arguments, "minSeverity") is { } min ? Enum.Parse<Severity>(min, ignoreCase: true) : null);
        return (await EventPages.ReadAsync(events, context.Reader, query, context.RowLimit, ct).ConfigureAwait(false)).Map(r => new DataSet(Descriptor.Columns,
            [.. r.Events.Select(e => new object?[]
            {
                e.ReceivedTime, Terms.Severity(Terms.Camel(e.Severity.ToString())), e.Title.Key, e.Source?.DisplayName, locations.NameOf(e.Source?.LocationId?.Value, context.Culture),
                Terms.Category(Terms.Camel(e.Category.ToString())),
            })], r.More));
    }
}

/// <summary><c>notes.list</c>: what the operators wrote, oldest first.</summary>
internal sealed class NotesSource(IEventReader events, LocationNames locations, IUserNames users) : IReportDataSource
{
    public DataSourceDescriptor Descriptor { get; } = new("notes.list", [EventPermissions.View], [SourceArguments.Range, SourceArguments.Locations],
        [new("time", DataType.Time), new("author", DataType.Text, Person: true), new("source", DataType.Text), new("location", DataType.Text), new("note", DataType.Text)]);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var query = new EventQuery(from, to, Categories: [History.Contracts.EventCategory.Operator], LocationsSubtree: SourceArguments.LocationsOf(arguments));
        return (await EventPages.ReadAsync(events, context.Reader, query, context.RowLimit, ct).ConfigureAwait(false)).Map(r => new DataSet(Descriptor.Columns,
            [.. r.Events.Reverse().Select(e => new object?[]
            {
                e.ReceivedTime, users.NameOf(e.Origin.Id is { } id ? UserId.From(id) : null), e.Source?.DisplayName, locations.NameOf(e.Source?.LocationId?.Value, context.Culture),
                EventPages.Field(e, "text"),
            })], r.More));
    }
}

/// <summary><c>access.summary</c>: passages granted, refused and under duress per door; at most a month.</summary>
internal sealed class AccessSummarySource(IEventReader events, LocationNames locations) : IReportDataSource
{
    public const string Kinds = "accessEvents.*";

    public DataSourceDescriptor Descriptor { get; } = new("access.summary", [EventPermissions.View], [SourceArguments.Range, SourceArguments.Locations, SourceArguments.Period],
        [
            new("period", DataType.Date), new("source", DataType.Text), new("location", DataType.Text), new("granted", DataType.WholeNumber), new("denied", DataType.WholeNumber),
            new("duress", DataType.WholeNumber), new("deniedShare", DataType.Percent),
        ], Aggregated: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var period = SourceArguments.TextOf(arguments, SourceArguments.PeriodName);

        // Per period the doors are taken together: every door on every day would be a table nobody reads.
        IReadOnlyList<HistoryEventGroup> groups = period is null ? [HistoryEventGroup.Kind, HistoryEventGroup.Source, HistoryEventGroup.Location] : [HistoryEventGroup.Kind];
        var result = await events.StatsAsync(context.Reader, new EventQuery(from, to, Kinds: [Kinds], LocationsSubtree: SourceArguments.LocationsOf(arguments)), period, context.TimeZone,
            groups, History.Contracts.AlarmStatsQuery.MaxRows, ct).ConfigureAwait(false);
        if (!result.TryGetValue(out var rows, out var error))
        {
            return error;
        }

        var name = SourceArguments.Distinct(rows.Select(r => (r.SourceId, r.SourceName)));
        return new DataSet(Descriptor.Columns,
            [.. rows.GroupBy(r => (r.Period, r.SourceId, r.LocationId)).Select(g =>
            {
                long Of(string kind) => g.Where(r => r.Kind == "accessEvents." + kind).Sum(r => r.Count);
                var (granted, denied) = (Of("granted"), Of("denied"));
                return new object?[]
                {
                    g.Key.Period, name(g.Key.SourceId, g.First().SourceName), locations.NameOf(g.Key.LocationId, context.Culture), granted, denied, Of("duress"),
                    granted + denied == 0 ? null : (double)denied / (granted + denied),
                };
            }).OrderBy(r => r[0]).ThenByDescending(r => (long)r[3]! + (long)r[4]!)],
            rows.Count == History.Contracts.AlarmStatsQuery.MaxRows, SourceArguments.PeriodsOf(period, from, to, context.TimeZone));
    }
}

/// <summary><c>access.denials</c>: the refused passages with their reason; the holder only for who may see personal data.</summary>
internal sealed class AccessDenialsSource(IEventReader events, LocationNames locations) : IReportDataSource
{
    private static readonly IReadOnlyList<string> _reasons = ["noRights", "outsideSchedule", "expired", "blocked", "unknownCredential", "antipassback", "other"];

    public DataSourceDescriptor Descriptor { get; } = new("access.denials", [EventPermissions.View], [SourceArguments.Range, SourceArguments.Locations],
        [
            new("time", DataType.Time), new("source", DataType.Text), new("location", DataType.Text), new("reason", DataType.Term, [.. _reasons.Select(Reason)]), new("holder", DataType.Text),
            new("count", DataType.WholeNumber),
        ]);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var query = new EventQuery(from, to, Kinds: ["accessEvents.denied"], LocationsSubtree: SourceArguments.LocationsOf(arguments));
        return (await EventPages.ReadAsync(events, context.Reader, query, context.RowLimit, ct).ConfigureAwait(false)).Map(r => new DataSet(Descriptor.Columns,
            [.. r.Events.Select(e => new object?[]
            {
                e.ReceivedTime, e.Source?.DisplayName, locations.NameOf(e.Source?.LocationId?.Value, context.Culture),
                Reason(EventPages.Field(e, "reason") is { } reason && _reasons.Contains(reason) ? reason : "other"), EventPages.Field(e, "holderName"), 1L,
            })], r.More));
    }

    private static string Reason(string reason) => "reports.denials." + reason;
}

/// <summary>Translation keys of values.</summary>
internal static class Terms
{
    public static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    public static string Severity(string severity) => "eventJournal.severity." + severity;

    public static string Category(string category) => "eventJournal.category." + category;
}
