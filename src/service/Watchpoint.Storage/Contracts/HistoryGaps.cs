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

    /// <summary>
    /// The path of the time before a device was moved to another server or connection, or deleted and created again: nothing is known of it, and
    /// a value stored in it does not hold after its end. A device has one at most.
    /// </summary>
    public const string Moved = "#moved";

    /// <summary>The entity of a gap of everything: no node recorded, or gaps were not recorded yet.</summary>
    public static readonly Guid Everything = Guid.Empty;

    /// <summary>
    /// A gap that begins less than this after the one before it began goes on with that one: a device that is lost and back all the time has at most one
    /// row in this time.
    /// </summary>
    public static readonly TimeSpan Merged = TimeSpan.FromMinutes(5);
}

/// <summary>A time in which a value was not known.</summary>
/// <param name="EntityId">The device or server, or <see cref="HistoryGaps.Everything"/>.</param>
/// <param name="Path">The property, or a path of <see cref="HistoryGaps"/> for the whole entity.</param>
/// <param name="Started">When it began.</param>
/// <param name="Ended">When it ended; <see langword="null"/> while it lasts.</param>
public sealed record HistoryGap(Guid EntityId, string Path, DateTimeOffset Started, DateTimeOffset? Ended);

/// <summary>The end of the gap that lasts.</summary>
/// <param name="EntityId">The device or server.</param>
/// <param name="Path">The path of the gap.</param>
/// <param name="Time">When it ended.</param>
public sealed record HistoryGapEnd(Guid EntityId, string Path, DateTimeOffset Time);

/// <summary>A place in the event log: a replaced log begins a new generation, in which the sequences start again (spec PIP §5.6).</summary>
/// <param name="Generation">The generation.</param>
/// <param name="Sequence">The sequence.</param>
public readonly record struct HistoryLogPosition(int Generation, long Sequence)
{
    /// <summary>Whether this place comes after another one.</summary>
    /// <param name="other">The other place.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    public bool IsAfter(HistoryLogPosition other) => (Generation, Sequence).CompareTo((other.Generation, other.Sequence)) > 0;
}

/// <summary>What the stored gaps say now.</summary>
/// <param name="Open">Every gap that lasts.</param>
/// <param name="Position">The place in the event log up to which the gaps are made.</param>
public sealed record HistoryGapState(IReadOnlyList<HistoryGap> Open, HistoryLogPosition Position);

/// <summary>A change of the gaps, made from the state it names.</summary>
/// <param name="Expected">The place the stored gaps are expected to be made up to.</param>
/// <param name="Position">The place they are made up to afterwards.</param>
/// <param name="Ends">The ends of gaps stored earlier; applied first.</param>
/// <param name="Gaps">The new gaps. One that lasts is left out while its entity and path still have one: whatever a change holds, storing it does not fail.</param>
public sealed record HistoryGapChange(HistoryLogPosition Expected, HistoryLogPosition Position, IReadOnlyList<HistoryGapEnd> Ends, IReadOnlyList<HistoryGap> Gaps);

/// <summary>Where a device belongs, to notice that it is not the same one any more.</summary>
/// <param name="DeviceId">The device.</param>
/// <param name="Home">What stands for its servers and connection; <see langword="null"/> when it was deleted.</param>
/// <param name="Moved">Whether it had another one before: what was stored so far says nothing about it from now on.</param>
public sealed record HistoryHome(Guid DeviceId, Guid? Home, bool Moved);

/// <summary>What was known about some properties before and during a period.</summary>
/// <param name="Items">The devices and properties.</param>
/// <param name="Entities">The devices and servers whose gaps count.</param>
/// <param name="From">Inclusive start.</param>
/// <param name="To">Exclusive end.</param>
/// <param name="Bucket">The width of the buckets of the period.</param>
public sealed record HistoryKnownRequest(IReadOnlyList<(Guid DeviceId, string Path)> Items, IReadOnlyList<Guid> Entities, DateTimeOffset From, DateTimeOffset To, TimeSpan Bucket);

/// <summary>The last number of a property stored before a period.</summary>
/// <param name="DeviceId">The device.</param>
/// <param name="Path">The property.</param>
/// <param name="Time">When it was stored; for a number of an hourly aggregate the start of the hour.</param>
/// <param name="Value">The number, or <see langword="null"/> when the last row has none or its quality was not good.</param>
public sealed record HistoryEarlierValue(Guid DeviceId, string Path, DateTimeOffset Time, decimal? Value);

/// <summary>The answer to a <see cref="HistoryKnownRequest"/>.</summary>
/// <param name="Earlier">The value before the period, for the items that have one.</param>
/// <param name="Gaps">
/// The gaps of the period that matter, by start: those of the entities, of their items and of everything that last over the end of a bucket, all of the
/// newest bucket, and of the path <see cref="HistoryGaps.Moved"/> also those that ended before. So there are never more of an entity and path than buckets.
/// </param>
/// <param name="RecordedUntil">The time up to which history says it has recorded; <see langword="null"/> when it never said so.</param>
public sealed record HistoryKnown(IReadOnlyList<HistoryEarlierValue> Earlier, IReadOnlyList<HistoryGap> Gaps, DateTimeOffset? RecordedUntil);
