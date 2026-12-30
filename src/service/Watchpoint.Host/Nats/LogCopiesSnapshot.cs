using Watchpoint.Cluster.Contracts;

namespace Watchpoint.Host.Nats;

/// <summary>
/// What was last counted of the event log's copies, while it still holds (spec CLU §4.4): not older than <see cref="MaxAge"/> from the beginning of the
/// count, and nothing has changed since then.
/// </summary>
/// <param name="time">The time.</param>
internal sealed class LogCopiesSnapshot(TimeProvider time)
{
    /// <summary>A count begins every 10 s; one that takes longer than the 5 s left leaves nothing until the next.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);

    private long _changes;
    private volatile Kept? _kept;

    /// <summary>Gets what was counted, or <see langword="null"/>.</summary>
    public LogCopies? Latest =>
        _kept is { } last && last.Count.Changes == Interlocked.Read(ref _changes) && time.GetElapsedTime(last.Count.At) <= MaxAge ? last.Copies : null;

    /// <summary>Begins a count.</summary>
    /// <returns>When it began, for <see cref="Keep"/>.</returns>
    public Count Begin() => new(time.GetTimestamp(), Interlocked.Read(ref _changes));

    /// <summary>Keeps what a count found.</summary>
    /// <param name="count">The count.</param>
    /// <param name="copies">What it found; <see langword="null"/> when it could not count, which leaves nothing of the one before.</param>
    public void Keep(Count count, LogCopies? copies) => _kept = copies is null ? null : new Kept(count, copies);

    /// <summary>Something changed: what was counted before, and what is counted now, no longer holds.</summary>
    public void Outdate() => Interlocked.Increment(ref _changes);

    /// <summary>A count under way.</summary>
    /// <param name="At">The timestamp of its beginning.</param>
    /// <param name="Changes">The changes seen until then.</param>
    public readonly record struct Count(long At, long Changes);

    private sealed record Kept(Count Count, LogCopies Copies);
}
