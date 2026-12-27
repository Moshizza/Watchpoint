using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Gaps;

/// <summary>Whether something is known from a time on.</summary>
/// <param name="EntityId">The device or server.</param>
/// <param name="Path">The property, or a path of <see cref="HistoryGaps"/>.</param>
/// <param name="Known">Whether it is known.</param>
/// <param name="Time">The time.</param>
/// <param name="Position">The place of the record that says so.</param>
internal readonly record struct KnownFrom(Guid EntityId, string Path, bool Known, DateTimeOffset Time, HistoryLogPosition Position);

/// <summary>
/// Records the times in which a value was not known (spec HIS §5.1). The stored gaps are made from the log in its order, up to a place that is
/// stored with them: a record from before that place, read again, changes nothing. What lasts is remembered, so only a change is written; a record
/// that says again what is known costs no query.
/// </summary>
internal sealed class GapRecorder(IHistoryStore store, TimeProvider time) : IDisposable
{
    /// <summary>How often a change is made anew because another node wrote. That happens once, when the consumer changes the node.</summary>
    private const int Attempts = 3;

    /// <summary>More than the clocks of two nodes differ (spec CLU §4.7). Something known from longer before a gap is of a copy of the log that is read again.</summary>
    private static readonly TimeSpan _clockSkew = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _one = new(1, 1);
    private Dictionary<(Guid EntityId, string Path), DateTimeOffset>? _open; // since when each gap lasts
    private HistoryLogPosition _position;

    /// <summary>Forgets what is remembered: another node may have recorded since.</summary>
    public void Forget() => _open = null;

    /// <summary>Stores what the records of a batch change.</summary>
    /// <param name="states">What is known or not, in the order of the log.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task ApplyAsync(IReadOnlyList<KnownFrom> states, CancellationToken ct) =>
        ChangeAsync(_ => [.. states.Where(s => s.Position.IsAfter(_position))], ct);

    /// <summary>Records which devices and servers are disabled: what they report is dropped, so no record says anything about them.</summary>
    /// <param name="disabled">All that are disabled now.</param>
    /// <param name="since">When that became so.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task DisabledAsync(IReadOnlyCollection<Guid> disabled, DateTimeOffset since, CancellationToken ct)
    {
        var still = disabled.ToHashSet();
        return ChangeAsync(
            open =>
            [
                .. still.Select(id => new KnownFrom(id, HistoryGaps.Disabled, false, since, _position)),
                .. open.Keys.Where(g => g.Path == HistoryGaps.Disabled && !still.Contains(g.EntityId)).Select(g => new KnownFrom(g.EntityId, g.Path, true, since, _position)),
            ],
            ct);
    }

    public void Dispose() => _one.Dispose();

    private async Task ChangeAsync(Func<Dictionary<(Guid EntityId, string Path), DateTimeOffset>, IReadOnlyList<KnownFrom>> make, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (_open is null)
                {
                    var state = await store.BeginGapsAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
                    (_open, _position) = (state.Open.ToDictionary(g => (g.EntityId, g.Path), g => g.Started), state.Position);
                }

                var states = make(_open);
                var (ends, gaps) = Fold(_open, states);
                if (ends.Count == 0 && gaps.Count == 0)
                {
                    return;
                }

                var position = states.Aggregate(_position, (last, s) => s.Position.IsAfter(last) ? s.Position : last);
                var open = await store.WriteGapsAsync(new HistoryGapChange(_position, position, ends, gaps), ct).ConfigureAwait(false);
                if (open is not null)
                {
                    // As the database has it now: a gap may go on with an earlier one.
                    foreach (var key in ends.Select(e => (e.EntityId, e.Path)).Concat(gaps.Select(g => (g.EntityId, g.Path))))
                    {
                        _open.Remove(key);
                    }

                    foreach (var gap in open)
                    {
                        _open[(gap.EntityId, gap.Path)] = gap.Started;
                    }

                    _position = position;
                    return;
                }

                _open = null;
                if (attempt == Attempts)
                {
                    throw new InvalidOperationException("Another node changes the gaps of history.");
                }
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private static (List<HistoryGapEnd> Ends, List<HistoryGap> Gaps) Fold(Dictionary<(Guid EntityId, string Path), DateTimeOffset> open, IReadOnlyList<KnownFrom> states)
    {
        List<HistoryGapEnd> ends = [];
        List<HistoryGap> gaps = [];
        Dictionary<(Guid EntityId, string Path), int> latest = []; // the last gap of this batch, by its place in the list
        HashSet<(Guid EntityId, string Path)> ended = [];
        foreach (var s in states)
        {
            var key = (s.EntityId, s.Path);
            var has = latest.TryGetValue(key, out var place);
            DateTimeOffset? since = has ? (gaps[place].Ended is null ? gaps[place].Started : null)
                : open.TryGetValue(key, out var started) && !ended.Contains(key) ? started : null;
            if (s.Known ? since is null || s.Time < since - _clockSkew : since is not null)
            {
                continue;
            }

            if (s.Known && has)
            {
                // Two nodes stamp the records before and after a failover: a gap never ends before it began.
                gaps[place] = gaps[place] with { Ended = s.Time > since ? s.Time : since };
            }
            else if (s.Known)
            {
                ends.Add(new HistoryGapEnd(s.EntityId, s.Path, s.Time));
                ended.Add(key);
            }
            else if (has && s.Time >= gaps[place].Started && s.Time < gaps[place].Started + HistoryGaps.Merged)
            {
                gaps[place] = gaps[place] with { Ended = null };
            }
            else
            {
                latest[key] = gaps.Count;
                gaps.Add(new HistoryGap(s.EntityId, s.Path, s.Time, null));
            }
        }

        return (ends, gaps);
    }
}
