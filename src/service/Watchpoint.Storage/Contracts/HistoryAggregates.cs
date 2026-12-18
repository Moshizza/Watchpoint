namespace Watchpoint.Storage.Contracts;

/// <summary>
/// The continuous aggregates of history (spec HIS §10): names, bucket widths and the columns a query may group or filter by
/// when it is routed to the aggregate instead of the raw table. Shared by the provider (to route queries and to refresh the
/// fallback tables) and by history (to plan the fallback jobs); it holds no database connection.
/// </summary>
public static class HistoryAggregates
{
    /// <summary><c>wp_history.events_hourly</c>: bucket (1 h), location, kind, severity → count.</summary>
    public const string EventsHourly = "events_hourly";

    /// <summary><c>wp_history.alarms_daily</c>: bucket (1 day), location, rule, priority → raised/acknowledged counts and timings.</summary>
    public const string AlarmsDaily = "alarms_daily";

    /// <summary><c>wp_history.property_hourly</c>: bucket (1 h), device, path → min/avg/max/last/count (numeric only).</summary>
    public const string PropertyHourly = "property_hourly";

    /// <summary>The bucket width of <see cref="EventsHourly"/> and <see cref="PropertyHourly"/>.</summary>
    public static readonly TimeSpan HourlyBucket = TimeSpan.FromHours(1);

    /// <summary>The bucket width of <see cref="AlarmsDaily"/>.</summary>
    public static readonly TimeSpan DailyBucket = TimeSpan.FromDays(1);

    private static readonly HashSet<string> _eventsHourlyColumns = new(StringComparer.Ordinal) { "location_id", "kind", "severity" };

    private static readonly HashSet<string> _alarmsDailyColumns = new(StringComparer.Ordinal) { "location_id", "rule_key", "priority_final" };

    /// <summary>
    /// Decides whether a series request can be served from <see cref="PropertyHourly"/> instead of raw <c>property_changes</c>
    /// (spec HIS §10: buckets of 1 h or more route there).
    /// </summary>
    /// <param name="bucket">The requested bucket width, or <see langword="null"/> for raw points.</param>
    /// <returns><see langword="true"/> when the aggregate covers the request.</returns>
    public static bool CanRouteSeries(TimeSpan? bucket) => bucket is { } b && b >= HourlyBucket && IsMultiple(b, HourlyBucket);

    /// <summary>
    /// Decides whether a count request can be served from an aggregate instead of the raw table: the table has one, the
    /// bucket is a multiple of its width, and every group-by and filter column is one the aggregate carries.
    /// </summary>
    /// <param name="table">The requested table (<c>events</c>, <c>alarms</c>, <c>commands</c>).</param>
    /// <param name="bucket">The requested bucket width.</param>
    /// <param name="groupBy">The requested group-by columns.</param>
    /// <param name="filterColumns">The columns used in filters.</param>
    /// <param name="aggregate">The aggregate table to query instead, when routable.</param>
    /// <returns><see langword="true"/> when the aggregate covers the request.</returns>
    public static bool TryRouteCount(string table, TimeSpan bucket, IReadOnlyList<string> groupBy, IReadOnlyList<string> filterColumns, out string aggregate)
    {
        (HashSet<string> Columns, string Name, TimeSpan Width)? candidate = table switch
        {
            "events" => (_eventsHourlyColumns, EventsHourly, HourlyBucket),
            "alarms" => (_alarmsDailyColumns, AlarmsDaily, DailyBucket),
            _ => null,
        };
        if (candidate is not { } c || bucket < c.Width || !IsMultiple(bucket, c.Width)
            || groupBy.Any(g => !c.Columns.Contains(g)) || filterColumns.Any(f => !c.Columns.Contains(f)))
        {
            aggregate = "";
            return false;
        }

        aggregate = c.Name;
        return true;
    }

    private static bool IsMultiple(TimeSpan value, TimeSpan unit) => unit.Ticks > 0 && value.Ticks % unit.Ticks == 0;
}
