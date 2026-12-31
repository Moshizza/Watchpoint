using System.Text.Json;
using System.Text.Json.Serialization;

namespace Watchpoint.Scheduling;

/// <summary>Planned times of a trigger that fired: the first and the last of a row without one between them that did not.</summary>
/// <param name="From">The first.</param>
/// <param name="To">The last.</param>
public sealed record FiredRange(DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// The planned times of a trigger that fired (spec SCH §5), so that none of them fires again when the clock goes back. A single "up to" would
/// not do: a clock that was a year ahead for a minute would then keep everything from firing for a year.
/// </summary>
/// <param name="ranges">The ranges, in order, none touching another.</param>
internal sealed class FiredTimes(IReadOnlyList<FiredRange> ranges)
{
    /// <summary>No time.</summary>
    public static readonly FiredTimes None = new([]);

    /// <summary>So many ranges are kept. A new one begins where a planned time did not fire (a node was down); beyond the limit the two oldest become one, unless there are times still to come between them.</summary>
    internal const int MostRanges = 16;

    // Two nodes can work out a sunset a little differently. No trigger has two times within a second.
    private static readonly TimeSpan _same = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets the ranges.</summary>
    public IReadOnlyList<FiredRange> Ranges { get; } = ranges;

    /// <summary>Finds the range that holds a planned time.</summary>
    /// <param name="planned">The time.</param>
    /// <returns>The range, or <see langword="null"/> when that time did not fire.</returns>
    public FiredRange? Around(DateTimeOffset planned) => Ranges.FirstOrDefault(r => planned + _same >= r.From && planned - _same <= r.To);

    /// <summary>Of ranges that belong to another definition of the trigger only what is known to have fired: the first and the last time of each. Between them the
    /// new definition can have times that never fired.</summary>
    /// <returns>The single times, the newest of them.</returns>
    public FiredTimes Ends() =>
        new([.. Ranges.SelectMany(r => r.From == r.To ? [r] : new[] { new FiredRange(r.From, r.From), new FiredRange(r.To, r.To) }).TakeLast(MostRanges)]);

    /// <summary>Adds a planned time.</summary>
    /// <param name="planned">The time.</param>
    /// <param name="next">The planned time after another one.</param>
    /// <param name="handledUpTo">Up to when all is handled.</param>
    /// <returns>The times with it.</returns>
    public FiredTimes With(DateTimeOffset planned, Func<DateTimeOffset, DateTimeOffset?> next, DateTimeOffset handledUpTo)
    {
        if (Around(planned) is not null)
        {
            return this;
        }

        var (from, to) = (planned, planned);
        if (Ranges.LastOrDefault(r => r.To < planned) is { } before && next(before.To) is { } following && following + _same >= planned)
        {
            from = before.To;
        }

        if (Ranges.FirstOrDefault(r => r.From > planned) is { } after && next(planned) is { } then && then + _same >= after.From)
        {
            to = after.From;
        }

        return With([new FiredRange(from, to)], handledUpTo);
    }

    /// <summary>Adds what another one knows.</summary>
    /// <param name="others">Its ranges.</param>
    /// <param name="handledUpTo">Up to when all is handled: no two ranges become one over a time still to come, or one that failed and is still open.</param>
    /// <returns>All of them.</returns>
    public FiredTimes With(IReadOnlyList<FiredRange> others, DateTimeOffset handledUpTo)
    {
        List<FiredRange> all = [];
        foreach (var range in Ranges.Concat(others).OrderBy(r => r.From))
        {
            if (all.Count > 0 && range.From - all[^1].To <= _same)
            {
                all[^1] = all[^1] with { To = range.To > all[^1].To ? range.To : all[^1].To };
            }
            else
            {
                all.Add(range);
            }
        }

        while (all.Count > MostRanges && all[1].From <= handledUpTo)
        {
            all[1] = new FiredRange(all[0].From, all[1].To);
            all.RemoveAt(0);
        }

        return new FiredTimes(all);
    }

    /// <summary>Reads the ranges as they are stored.</summary>
    /// <param name="json">The JSON.</param>
    /// <returns>The times.</returns>
    public static FiredTimes Parse(string json) => new(JsonSerializer.Deserialize(json, FiredTimesJson.Default.IReadOnlyListFiredRange) ?? []);

    /// <summary>Writes the ranges as they are stored.</summary>
    /// <returns>The JSON.</returns>
    public string ToJson() => JsonSerializer.Serialize(Ranges, FiredTimesJson.Default.IReadOnlyListFiredRange);
}

/// <summary>The JSON of <c>trigger_state.fired</c>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IReadOnlyList<FiredRange>))]
internal sealed partial class FiredTimesJson : JsonSerializerContext;
