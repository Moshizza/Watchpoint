using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// A lock-free ring of the last <c>State:RecentChanges</c> <see cref="StateChange"/>s (spec STA §6.5), shared by all
/// partitions. Assigns the change-feed sequence, the one sequence domain of the live topics (snapshot stamps, deltas
/// and resume, API §8.4): a single strictly increasing counter, so listeners can resynchronise regardless of which
/// partition produced a change. The ring is in memory, so each process starts a new epoch above every sequence an
/// earlier process can have handed out: <see cref="StartAbove"/> raises the counter to the event log position the
/// state restarts from, and a change produced by a log record is never numbered below that record's sequence
/// (<see cref="Append"/>'s floor), so the counter follows the log across restarts without persisted state.
/// </summary>
internal sealed class RecentChangesRing(int capacity)
{
    private readonly StateChange?[] _buffer = new StateChange?[capacity];

    /// <summary>The last sequence assigned or the epoch base (0 before either).</summary>
    private long _last;

    /// <summary>The first sequence assigned in this process (0 before any).</summary>
    private long _first;

    /// <summary>Gets the capacity of the ring.</summary>
    public int Capacity { get; } = capacity;

    /// <summary>Gets the last sequence of the change feed: the stamp of a snapshot read after it.</summary>
    public long LastSequence => Interlocked.Read(ref _last);

    /// <summary>
    /// Starts this process's epoch above <paramref name="floor"/> (the event log sequence the state restarts from,
    /// STA §8.2): the next change is numbered above it. Never lowers the counter.
    /// </summary>
    /// <param name="floor">The highest sequence that must not be reused.</param>
    public void StartAbove(long floor)
    {
        long seen;
        do
        {
            seen = Interlocked.Read(ref _last);
            if (seen >= floor)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _last, floor, seen) != seen);
    }

    /// <summary>Appends a change, assigning it the next sequence: above the last one, and at least <paramref name="floor"/>.</summary>
    /// <param name="entityId">The entity that changed.</param>
    /// <param name="changedProperties">The properties that changed.</param>
    /// <param name="healthChanged">Whether the health changed.</param>
    /// <param name="newOverallState">The new overall state when it changed.</param>
    /// <param name="at">When the change was applied.</param>
    /// <param name="floor">The event log sequence of the record that produced the change, or 0.</param>
    /// <returns>The change with its sequence.</returns>
    public StateChange Append(Guid entityId, IReadOnlyList<PropertyPath> changedProperties, bool healthChanged, OverallState? newOverallState, DateTimeOffset at, long floor = 0)
    {
        long seen, sequence;
        do
        {
            seen = Interlocked.Read(ref _last);
            sequence = Math.Max(seen + 1, floor);
        }
        while (Interlocked.CompareExchange(ref _last, sequence, seen) != seen);

        Interlocked.CompareExchange(ref _first, sequence, 0);
        var change = new StateChange(entityId, sequence, changedProperties, healthChanged, newOverallState, at);
        _buffer[IndexOf(sequence)] = change;
        return change;
    }

    /// <summary>Gets the changes after a sequence (spec STA §6.5).</summary>
    /// <param name="sequence">The last sequence the caller already has.</param>
    /// <param name="max">The maximum number of changes to return.</param>
    /// <returns>The changes, oldest first, or <see langword="null"/> when the ring no longer holds that sequence.</returns>
    public IReadOnlyList<StateChange>? GetSince(long sequence, int max)
    {
        var last = LastSequence;
        var first = Interlocked.Read(ref _first);

        // Sequences may skip (a floor above the counter), so the oldest retained one is bounded by what this process
        // assigned first and by the capacity window, in which no two sequences share a slot. A sequence above `last`
        // (a resume from beyond anything this ring has produced) or below the oldest (evicted, or never assigned in
        // this epoch) cannot be resumed: the caller gets a snapshot.
        var oldest = Math.Max(first == 0 ? last + 1 : first, last - Capacity + 1);
        if (sequence < oldest - 1 || sequence > last)
        {
            return null;
        }

        var result = new List<StateChange>((int)Math.Min(max, last - sequence));
        for (var s = sequence + 1; s <= last && result.Count < max; s++)
        {
            if (_buffer[IndexOf(s)] is { } change && change.Sequence == s)
            {
                result.Add(change);
            }
        }

        return result;
    }

    private int IndexOf(long sequence) => (int)((sequence - 1) % Capacity);
}
