using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Queries;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>Which value held in a bucket without a stored one (spec HIS §7.1, tests HIS-U-081…).</summary>
public sealed class CarriedValuesTests
{
    private static readonly TimeSpan _bucket = TimeSpan.FromMinutes(1);

    private static DateTimeOffset At(double minutes) => new DateTimeOffset(2026, 1, 5, 7, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    private static SeriesPoint Stored(int minute, decimal value, decimal? last = null) => new(At(minute), null, value, value, value, 1, last ?? value, At(minute));

    private static string Line(IEnumerable<SeriesPoint> stored, (decimal, DateTimeOffset)? earlier = null, (double From, double To)[]? gaps = null, double from = 0, double until = 6,
        TimeSpan? holds = null, double? moved = null) =>
        string.Join(' ', CarriedValues.Fill([.. stored], earlier, (gaps ?? []).Select(g => (At(g.From), At(g.To))), At(from), At(until), _bucket, moved is { } m ? At(m) : null, holds)
            .Select(b => $"{(b.Time - At(0)).TotalMinutes:0}:{b.Avg:0}{(b.Carried ? "c" : "")}"));

    [Fact(DisplayName = "HIS_U_081: a bucket without a stored value has the last one before, as minimum, average and maximum, with count 0 and marked")]
    public void HIS_U_081_carried()
    {
        var filled = CarriedValues.Fill([new SeriesPoint(At(1), null, 1, 2, 4, 3, 3, At(1.9)), Stored(4, 9)], null, [], At(0), At(6), _bucket, null, null);

        filled.ShouldBe(
        [
            new SeriesBucket(At(1), 1, 2, 4, 3, false), new SeriesBucket(At(2), 3, 3, 3, 0, true), new SeriesBucket(At(3), 3, 3, 3, 0, true),
            new SeriesBucket(At(4), 9, 9, 9, 1, false), new SeriesBucket(At(5), 9, 9, 9, 0, true),
        ]);
    }

    [Fact(DisplayName = "HIS_U_082: the value from before the period holds until the first stored one; without one the line begins at the first stored one")]
    public void HIS_U_082_before_the_period()
    {
        Line([Stored(2, 7)], (5, At(-10_000))).ShouldBe("0:5c 1:5c 2:7 3:7c 4:7c 5:7c");
        Line([Stored(2, 7)]).ShouldBe("2:7 3:7c 4:7c 5:7c");
        Line([], (5, At(-1))).ShouldBe("0:5c 1:5c 2:5c 3:5c 4:5c 5:5c");
        Line([]).ShouldBeEmpty();

        // The period begins inside a bucket: that bucket begins before it, as a stored one does.
        Line([], (5, At(-1)), from: 0.5, until: 2).ShouldBe("0:5c 1:5c");
    }

    [Fact(DisplayName = "HIS_U_083: a bucket at whose end the value was not known is a gap; one at whose end it was known again has it")]
    public void HIS_U_083_gaps()
    {
        // Lost in the middle of bucket 1, back in the middle of bucket 4.
        Line([Stored(0, 5)], gaps: [(1.5, 4.5)]).ShouldBe("0:5 4:5c 5:5c");

        // Exactly on the edges of buckets.
        Line([Stored(0, 5)], gaps: [(1, 3)]).ShouldBe("0:5 3:5c 4:5c 5:5c");

        // The device is lost while its server still is, and the server comes back first: together they leave nothing of buckets 1 to 3.
        Line([Stored(0, 5)], gaps: [(2.5, 4), (1, 2.7)]).ShouldBe("0:5 4:5c 5:5c");

        // Shorter than a bucket it shows only when it covers the end of one.
        Line([Stored(0, 5)], gaps: [(2.2, 2.8), (3.9, 4.1)]).ShouldBe("0:5 1:5c 2:5c 4:5c 5:5c");
        Line([Stored(0, 5)], gaps: [(2.2, 2.8), (3.1, 3.2), (3.1, 3.15)]).ShouldBe("0:5 1:5c 2:5c 3:5c 4:5c 5:5c");

        // One that lasts, and one from before the period.
        Line([Stored(2, 7)], (5, At(-9)), [(-3, 1), (3, 9_999)]).ShouldBe("1:5c 2:7");
    }

    [Fact(DisplayName = "HIS_U_084: a value stored inside a gap is shown, and the value holds from the end of the gap on")]
    public void HIS_U_084_stored_in_a_gap() => Line([Stored(0, 5), Stored(2, 8)], gaps: [(1, 4)]).ShouldBe("0:5 2:8 4:8c 5:8c");

    [Fact(DisplayName = "HIS_U_085: a last value that was not good is not carried, nor is the one before it")]
    public void HIS_U_085_not_good() =>
        Line([Stored(0, 5), new SeriesPoint(At(1), null, 6, 6, 6, 1, null, At(1)), new SeriesPoint(At(4), null, null, null, null, 1, null, At(4))]).ShouldBe("0:5 1:6");

    [Fact(DisplayName = "HIS_U_086: nothing is carried past the time up to which the value is known; a stored value there stays")]
    public void HIS_U_086_end()
    {
        // The bucket that holds the end is the last one.
        Line([Stored(0, 5)], until: 2.5).ShouldBe("0:5 1:5c 2:5c");
        Line([Stored(0, 5)], until: 2).ShouldBe("0:5 1:5c");
        Line([Stored(0, 5), Stored(4, 6)], until: 2).ShouldBe("0:5 1:5c 4:6");
        Line([], (5, At(-1)), until: -1).ShouldBeEmpty();
    }

    [Fact(DisplayName = "HIS_U_093: a value stored before the device was moved, or deleted and created again, does not hold after it")]
    public void HIS_U_093_moved()
    {
        Line([Stored(0, 5), Stored(4, 8)], gaps: [(-9_000, 2.5)], moved: 2.5).ShouldBe("0:5 4:8 5:8c");
        Line([], (5, At(-10)), [(-9_000, -5)], moved: -5).ShouldBeEmpty();
        Line([], (5, At(-10)), [(-9_000, -15)], moved: -15).ShouldBe("0:5c 1:5c 2:5c 3:5c 4:5c 5:5c");
    }

    [Fact(DisplayName = "HIS_U_087: a property that gets stale holds its value only for that long after it was stored")]
    public void HIS_U_087_stale_after() =>
        Line([Stored(3, 7)], (5, At(-1)), holds: TimeSpan.FromMinutes(2)).ShouldBe("0:5c 3:7 4:7c");
}
