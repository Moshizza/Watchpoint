using System.Collections.Concurrent;
using Watchpoint.Synoptics.Internal.Storage;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>
/// The summaries of all published plans, for lists. A large site's summaries are megabytes, so they are kept once read; the
/// database is asked which publish of each plan is stored every time, so that every node answers with what is published,
/// without being told of anything.
/// </summary>
internal sealed class PlanIndex(ISynopticStore store)
{
    private readonly ConcurrentDictionary<Guid, (StoredStamp Stamp, PlanSummary Summary)> _read = new();

    public async Task<Dictionary<Guid, (long Version, PlanSummary Summary)>> AllAsync(CancellationToken ct)
    {
        var stamps = await store.StampsAsync(ct).ConfigureAwait(false);
        var unread = stamps.Where(s => !_read.TryGetValue(s.Id, out var kept) || kept.Stamp != s).ToDictionary(s => s.Id);
        Dictionary<Guid, (long, PlanSummary)> all = new(stamps.Count);
        if (unread.Count > 0)
        {
            foreach (var summary in await store.SummariesAsync(unread.Count == stamps.Count ? null : unread.Keys, ct).ConfigureAwait(false))
            {
                // Published again between the two reads: answered now, kept under no stamp, so read again next time.
                var read = PlanSummary.Read(summary.Summary);
                all[summary.Id] = (summary.Version, read);
                if (unread.TryGetValue(summary.Id, out var stamp) && stamp.Version == summary.Version)
                {
                    _read[summary.Id] = (stamp, read);
                }
            }
        }

        foreach (var stamp in stamps.Where(s => !unread.ContainsKey(s.Id)))
        {
            all[stamp.Id] = (stamp.Version, _read[stamp.Id].Summary);
        }

        if (_read.Count > stamps.Count)
        {
            foreach (var gone in _read.Keys.Except(stamps.Select(s => s.Id)).ToList())
            {
                _read.TryRemove(gone, out _);
            }
        }

        return all;
    }
}
