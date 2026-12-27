using Watchpoint.History.Contracts;

namespace Watchpoint.History.Internal.Queries;

/// <summary>A bucket of a series as it is answered.</summary>
/// <param name="Time">The start of the bucket.</param>
/// <param name="Min">The lowest number.</param>
/// <param name="Avg">The average number.</param>
/// <param name="Max">The highest number.</param>
/// <param name="Count">The number of stored values; 0 when carried.</param>
/// <param name="Carried">Nothing was stored in the bucket: it has the value that held.</param>
internal sealed record SeriesBucket(DateTimeOffset Time, decimal Min, decimal Avg, decimal Max, int Count, bool Carried);

/// <summary>
/// Says which value held in the buckets of a series that have none stored (spec HIS §7.1): the last one before, when it was known at the end of
/// the bucket. A bucket at whose end it was not known has nothing: a gap.
/// </summary>
internal static class CarriedValues
{
    /// <summary>The buckets of the database begin at multiples of their width from here.</summary>
    private static readonly DateTimeOffset _origin = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Fills the buckets without a stored value.</summary>
    /// <param name="stored">The buckets with rows, by time.</param>
    /// <param name="earlier">The value from before <paramref name="from"/> and when it was stored.</param>
    /// <param name="gaps">The times in which the value was not known, in any order.</param>
    /// <param name="from">The start of the period.</param>
    /// <param name="until">Where the value is last known: the end of the period, now, or the time up to which history has recorded.</param>
    /// <param name="bucket">The width of a bucket.</param>
    /// <param name="moved">A value stored before this does not hold; <see langword="null"/> when none ends so.</param>
    /// <param name="holds">How long a value holds at most without being stored again; <see langword="null"/> when until the next one.</param>
    /// <returns>The buckets with a value, by time.</returns>
    public static IReadOnlyList<SeriesBucket> Fill(IReadOnlyList<SeriesPoint> stored, (decimal Value, DateTimeOffset At)? earlier,
        IEnumerable<(DateTimeOffset Started, DateTimeOffset Ended)> gaps, DateTimeOffset from, DateTimeOffset until, TimeSpan bucket, DateTimeOffset? moved, TimeSpan? holds)
    {
        var unknown = Joined(gaps);
        List<SeriesBucket> filled = [];
        var held = earlier;
        var gap = 0;
        var time = from;
        foreach (var point in stored)
        {
            Carry(point.Time);
            if (point is { Min: { } min, Avg: { } avg, Max: { } max, Count: > 0 })
            {
                filled.Add(new SeriesBucket(point.Time, min, avg, max, point.Count, false));
            }

            // A last value that was not good ends the one before it as well.
            held = point is { Last: { } last, LastAt: { } at } ? (last, at) : null;
            time = point.Time + bucket;
        }

        Carry(until);
        return filled;

        // The buckets from where the last one ended up to the next stored one.
        void Carry(DateTimeOffset next)
        {
            if (held is not { } value || value.At < moved)
            {
                return;
            }

            for (var start = Floor(time, bucket); start < next && start < until; start += bucket)
            {
                var end = start + bucket < until ? start + bucket : until;
                if (IsKnownAt(end) && !(value.At + holds < end))
                {
                    filled.Add(new SeriesBucket(start, value.Value, value.Value, value.Value, 0, true));
                }
            }
        }

        // Just before that time, which is the first one of the next bucket.
        bool IsKnownAt(DateTimeOffset end)
        {
            while (gap < unknown.Count && unknown[gap].Ended < end)
            {
                gap++;
            }

            return gap == unknown.Count || unknown[gap].Started >= end;
        }
    }

    private static DateTimeOffset Floor(DateTimeOffset time, TimeSpan bucket)
    {
        var over = (time - _origin).Ticks % bucket.Ticks;
        return time.AddTicks(over < 0 ? -over - bucket.Ticks : -over);
    }

    /// <summary>The gaps by start, those that overlap or touch as one.</summary>
    private static List<(DateTimeOffset Started, DateTimeOffset Ended)> Joined(IEnumerable<(DateTimeOffset Started, DateTimeOffset Ended)> gaps)
    {
        List<(DateTimeOffset Started, DateTimeOffset Ended)> joined = [];
        foreach (var next in gaps.OrderBy(g => g.Started))
        {
            if (joined.Count > 0 && next.Started <= joined[^1].Ended)
            {
                joined[^1] = (joined[^1].Started, next.Ended > joined[^1].Ended ? next.Ended : joined[^1].Ended);
            }
            else
            {
                joined.Add(next);
            }
        }

        return joined;
    }
}
