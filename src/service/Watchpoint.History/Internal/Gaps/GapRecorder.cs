using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Gaps;

/// <summary>Whether something is known from a time on.</summary>
/// <param name="EntityId">The device or server.</param>
/// <param name="Path">The property, or a path of <see cref="HistoryGaps"/>.</param>
/// <param name="Known">Whether it is known.</param>
/// <param name="Time">The time.</param>
/// <param name="Sequence">The log sequence, or 0.</param>
internal readonly record struct KnownFrom(Guid EntityId, string Path, bool Known, DateTimeOffset Time, long Sequence);

/// <summary>
/// Records the times in which a value was not known (spec HIS §5.1). It remembers which gaps last, so that only changes are written: a record
/// that says again what is known costs no query.
/// </summary>
internal sealed class GapRecorder(IHistoryStore store) : IDisposable
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private HashSet<(Guid EntityId, string Path)>? _open;

    /// <summary>Forgets which gaps last: another node may have recorded since.</summary>
    public void Forget() => _open = null;

    /// <summary>Stores what changed. What is remembered changes only after the write, so a repeated batch is judged the same.</summary>
    /// <param name="states">What is known or not, in the order of the log.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ApplyAsync(IReadOnlyList<KnownFrom> states, CancellationToken ct)
    {
        if (states.Count == 0)
        {
            return;
        }

        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ApplyHeldAsync(await OpenAsync(ct).ConfigureAwait(false), states, ct).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Records which devices and servers are disabled: what they report is dropped, so no record says anything about them.</summary>
    /// <param name="disabled">All that are disabled now.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task DisabledAsync(IReadOnlyCollection<Guid> disabled, DateTimeOffset now, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var open = await OpenAsync(ct).ConfigureAwait(false);
            var still = disabled.ToHashSet();
            List<KnownFrom> states =
            [
                .. still.Select(id => new KnownFrom(id, HistoryGaps.Disabled, false, now, 0)),
                .. open.Where(g => g.Path == HistoryGaps.Disabled && !still.Contains(g.EntityId)).Select(g => new KnownFrom(g.EntityId, g.Path, true, now, 0)),
            ];
            await ApplyHeldAsync(open, states, ct).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _one.Dispose();

    private async Task<HashSet<(Guid EntityId, string Path)>> OpenAsync(CancellationToken ct) =>
        _open ??= [.. await store.GetOpenGapsAsync(ct).ConfigureAwait(false)];

    private async Task ApplyHeldAsync(HashSet<(Guid EntityId, string Path)> open, IReadOnlyList<KnownFrom> states, CancellationToken ct)
    {
        List<HistoryGapEnd> ends = [];
        List<HistoryGap> gaps = [];
        Dictionary<(Guid EntityId, string Path), int> begun = []; // gaps of this batch that last, by their place in the list
        HashSet<(Guid EntityId, string Path)> ended = [];
        foreach (var s in states)
        {
            var key = (s.EntityId, s.Path);
            var isBegun = begun.TryGetValue(key, out var place);
            var lasts = isBegun || (open.Contains(key) && !ended.Contains(key));
            if (s.Known == !lasts)
            {
                continue;
            }

            if (!s.Known)
            {
                begun[key] = gaps.Count;
                gaps.Add(new HistoryGap(s.EntityId, s.Path, s.Time, null, s.Sequence));
            }
            else if (isBegun)
            {
                // Two nodes stamp the records before and after a failover: a gap never ends before it began.
                gaps[place] = gaps[place] with { Ended = s.Time > gaps[place].Started ? s.Time : gaps[place].Started };
                begun.Remove(key);
            }
            else
            {
                ends.Add(new HistoryGapEnd(s.EntityId, s.Path, s.Time, s.Sequence));
                ended.Add(key);
            }
        }

        if (ends.Count == 0 && gaps.Count == 0)
        {
            return;
        }

        await store.WriteGapsAsync(ends, gaps, ct).ConfigureAwait(false);
        open.ExceptWith(ended);
        open.UnionWith(begun.Keys);
    }
}
