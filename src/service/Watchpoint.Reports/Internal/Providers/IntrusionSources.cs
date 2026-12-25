using System.Text.Json;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary><c>intrusion.list</c>: when areas were armed and disarmed, newest first.</summary>
internal sealed class IntrusionListSource(IEventReader events, LocationNames locations) : IReportDataSource
{
    public DataSourceDescriptor Descriptor { get; } = new("intrusion.list", [EventPermissions.View], [SourceArguments.Range, SourceArguments.Locations],
        [new("time", DataType.Time), new("source", DataType.Text), new("location", DataType.Text), new("kind", DataType.Term), new("by", DataType.Text, Person: true), new("count", DataType.WholeNumber)]);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        var query = new EventQuery(from, to, Kinds: ["armable.*"], LocationsSubtree: SourceArguments.LocationsOf(arguments));
        return (await EventPages.ReadAsync(events, context.Reader, query, context.RowLimit, ct).ConfigureAwait(false)).Map(r => new DataSet(Descriptor.Columns,
            [.. r.Events.Select(e => new object?[]
            {
                e.ReceivedTime, e.Source?.DisplayName, locations.NameOf(e.Source?.LocationId?.Value, context.Culture), e.Title.Key, EventPages.Field(e, "byRef"), 1L,
            })], r.More));
    }
}

/// <summary>
/// <c>intrusion.arming</c>: whether areas were armed when the calendar of the opening hours ends. An area counts when it was armed or disarmed
/// in the range or the week before it.
/// </summary>
internal sealed class IntrusionArmingSource(IEventReader events, LocationNames locations, IOpeningHours? hours = null) : IReportDataSource
{
    /// <summary>Armed within this time is not late.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(30);

    private const int MaxEvents = 50_000;

    public DataSourceDescriptor Descriptor { get; } = new("intrusion.arming", [EventPermissions.View],
        [SourceArguments.Range, SourceArguments.Locations, new("calendar", ParameterKind.Text, Required: true)],
        [
            new("expectedAt", DataType.Time), new("source", DataType.Text), new("location", DataType.Text), new("result", DataType.Term, [.. new[] { "onTime", "late", "missed" }.Select(Result)]),
            new("armedAt", DataType.Time), new("delay", DataType.Duration), new("count", DataType.WholeNumber),
        ], Aggregated: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        to = to > context.Now ? context.Now : to;
        var calendar = SourceArguments.TextOf(arguments, "calendar")!;
        if (hours?.PeriodsOf(calendar, from, to) is not { } periods)
        {
            return ReportErrors.ParameterInvalid("calendar", "unknown");
        }

        if (from >= to)
        {
            return new DataSet(Descriptor.Columns, []);
        }

        var query = new EventQuery(from.AddDays(-7), to, Kinds: ["armable.armed", "armable.disarmed"], LocationsSubtree: SourceArguments.LocationsOf(arguments));
        if (!(await EventPages.ReadAsync(events, context.Reader, query, MaxEvents, ct).ConfigureAwait(false)).TryGetValue(out var read, out var error))
        {
            return error;
        }

        var name = SourceArguments.Distinct(read.Events.Where(e => e.Source is not null).Select(e => ((Guid?)e.Source!.EntityId, e.Source.DisplayName)));
        List<object?[]> rows = [];
        foreach (var area in read.Events.Where(e => e.Source is not null).GroupBy(e => e.Source!.EntityId))
        {
            var changes = area.Reverse().Select(e => (e.ReceivedTime, e.Kind == "armable.armed")).ToList();
            var source = area.First().Source!;
            foreach (var (expected, result, armedAt) in Check(changes, periods, to))
            {
                rows.Add([expected, name(area.Key, source.DisplayName), locations.NameOf(source.LocationId?.Value, context.Culture), Result(result), armedAt, (armedAt - expected)?.TotalSeconds, 1L]);
            }
        }

        return new DataSet(Descriptor.Columns, [.. rows.OrderByDescending(r => r[0]).ThenBy(r => r[1] as string, StringComparer.Ordinal)], read.More);
    }

    /// <summary>Whether an area was armed at the end of each open period.</summary>
    /// <param name="changes">When it was armed (<see langword="true"/>) and disarmed, oldest first.</param>
    /// <param name="open">The open periods, in order.</param>
    /// <param name="end">The end of the range: what may still happen after it is not judged.</param>
    /// <returns>For each end of a period: the result, and when the area was armed if that was after the end.</returns>
    internal static IEnumerable<(DateTimeOffset Expected, string Result, DateTimeOffset? ArmedAt)> Check(IReadOnlyList<(DateTimeOffset Time, bool Armed)> changes, IReadOnlyList<OpenPeriod> open,
        DateTimeOffset end)
    {
        for (var i = 0; i < open.Count; i++)
        {
            var expected = open[i].To;
            var next = i + 1 < open.Count ? open[i + 1].From : end;
            if (expected >= end)
            {
                continue;
            }

            // Before the first change that is known it was the other way round: what is disarmed was armed.
            var armedThen = changes.Any(c => c.Time <= expected) ? changes.Last(c => c.Time <= expected).Armed : changes.Count > 0 && !changes[0].Armed;
            if (armedThen)
            {
                yield return (expected, "onTime", null);
            }
            else if (changes.FirstOrDefault(c => c.Armed && c.Time > expected && c.Time < next) is { Armed: true } armed)
            {
                yield return (expected, armed.Time - expected <= Grace ? "onTime" : "late", armed.Time);
            }
            else if (next > expected + Grace)
            {
                yield return (expected, "missed", null);
            }
        }
    }

    private static string Result(string result) => "reports.arming." + result;
}
