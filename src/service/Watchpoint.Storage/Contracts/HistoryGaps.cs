namespace Watchpoint.Storage.Contracts;

/// <summary>
/// The gaps of history (spec HIS §5.1): the times in which a value was not known, because its device was not reachable, its quality was not
/// good, or nobody recorded. A time without a gap is one in which the last stored value held.
/// </summary>
public static class HistoryGaps
{
    /// <summary>The path of a gap of the whole device or server: it was not reachable.</summary>
    public const string Unreachable = "";

    /// <summary>The path of a gap of the whole device or server: it was disabled, so what it reported was dropped.</summary>
    public const string Disabled = "#disabled";

    /// <summary>The entity of a gap of everything: no node recorded, or gaps were not recorded yet.</summary>
    public static readonly Guid Everything = Guid.Empty;
}

/// <summary>A time in which a value was not known.</summary>
/// <param name="EntityId">The device or server, or <see cref="HistoryGaps.Everything"/>.</param>
/// <param name="Path">The property, or a path of <see cref="HistoryGaps"/> for the whole entity.</param>
/// <param name="Started">When it began.</param>
/// <param name="Ended">When it ended; <see langword="null"/> while it lasts.</param>
/// <param name="Sequence">The log sequence of the record that began it, or 0.</param>
public sealed record HistoryGap(Guid EntityId, string Path, DateTimeOffset Started, DateTimeOffset? Ended, long Sequence);

/// <summary>The end of a gap stored earlier.</summary>
/// <param name="EntityId">The device or server.</param>
/// <param name="Path">The path of the gap.</param>
/// <param name="Time">When it ended.</param>
/// <param name="Sequence">The log sequence of the record that ended it, or 0. It ends a gap that began in an earlier record, whatever the clocks of two nodes say.</param>
public sealed record HistoryGapEnd(Guid EntityId, string Path, DateTimeOffset Time, long Sequence);

/// <summary>What was known about some properties before and during a period.</summary>
/// <param name="Items">The devices and properties.</param>
/// <param name="Entities">The devices and servers whose gaps count.</param>
/// <param name="From">Inclusive start.</param>
/// <param name="To">Exclusive end.</param>
public sealed record HistoryKnownRequest(IReadOnlyList<(Guid DeviceId, string Path)> Items, IReadOnlyList<Guid> Entities, DateTimeOffset From, DateTimeOffset To);

/// <summary>The last number of a property stored before a period.</summary>
/// <param name="DeviceId">The device.</param>
/// <param name="Path">The property.</param>
/// <param name="Time">When it was stored; for a number of an hourly aggregate the start of the hour.</param>
/// <param name="Value">The number, or <see langword="null"/> when the last row has none or its quality was not good.</param>
public sealed record HistoryEarlierValue(Guid DeviceId, string Path, DateTimeOffset Time, decimal? Value);

/// <summary>The answer to a <see cref="HistoryKnownRequest"/>.</summary>
/// <param name="Earlier">The value before the period, for the items that have one.</param>
/// <param name="Gaps">The gaps that touch the period, by start: those of the entities, of their items and of everything.</param>
/// <param name="RecordedUntil">The time up to which history says it has recorded; <see langword="null"/> when it never said so.</param>
public sealed record HistoryKnown(IReadOnlyList<HistoryEarlierValue> Earlier, IReadOnlyList<HistoryGap> Gaps, DateTimeOffset? RecordedUntil);
