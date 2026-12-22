namespace Watchpoint.Storage.Contracts;

/// <summary>The compression parameters of every history table (spec HIS §9): fixed, not user-configurable.</summary>
public static class HistoryCompression
{
    /// <summary>One table's compression policy: segment by this column, after this many days (spec HIS §9).</summary>
    /// <param name="Table">The table.</param>
    /// <param name="SegmentBy">The column rows are grouped by before compression (locality for point lookups on compressed chunks).</param>
    /// <param name="AfterDays">How many days after the chunk's time range ends before it is compressed.</param>
    public sealed record Plan(string Table, string SegmentBy, int AfterDays);

    /// <summary>The five history tables, events and property changes after 7 days, alarms/timeline/commands after 30 (rows can still be updated).</summary>
    public static IReadOnlyList<Plan> Tables { get; } =
    [
        new("events", "entity_id", 7),
        new("alarms", "source_id", 30),
        new("alarm_timeline", "alarm_id", 30),
        new("commands", "device_id", 30),
        new("property_changes", "device_id", 7),
    ];
}

/// <summary>Computes the window a fallback aggregate job (re)computes on one tick (spec HIS §10): pure, so it can be tested without a database.</summary>
public static class HistoryAggregateWindow
{
    /// <summary>
    /// The window to (re)compute: from the watermark minus <paramref name="margin"/> (covers late updates, e.g. an alarm
    /// acknowledged after its bucket was first computed), to <paramref name="now"/> minus <paramref name="lag"/>. Without a
    /// watermark yet (the job's first tick), the window starts <paramref name="margin"/> before its end.
    /// </summary>
    /// <param name="watermark">The stored watermark, or <see langword="null"/> before the first tick.</param>
    /// <param name="now">The current time.</param>
    /// <param name="lag">How far behind the end of the window stays, so in-flight writes to the current bucket are not missed.</param>
    /// <param name="margin">How far back of the watermark is recomputed, to absorb late updates.</param>
    /// <returns>The window; empty (<c>To &lt;= From</c>) when there is nothing new to compute yet.</returns>
    public static (DateTimeOffset From, DateTimeOffset To) Compute(DateTimeOffset? watermark, DateTimeOffset now, TimeSpan lag, TimeSpan margin)
    {
        var to = now - lag;
        var from = watermark is { } w ? w - margin : to - margin;
        return (from, to);
    }
}
