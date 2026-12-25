using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary>Reads events of any range, newest first: the journal answers for a month at most.</summary>
internal static class EventPages
{
    /// <summary>The events of the query that the reader may see.</summary>
    /// <param name="events">The journal.</param>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">Which events.</param>
    /// <param name="most">The most events.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The events, and whether there are more.</returns>
    public static async Task<Result<(IReadOnlyList<JournalEvent> Events, bool More)>> ReadAsync(IEventReader events, ICurrentUser reader, EventQuery query, int most, CancellationToken ct)
    {
        List<JournalEvent> all = [];
        var month = TimeSpan.FromDays(EventJournalLimits.MaxQueryDays);
        for (var to = query.To; to > query.From; to -= month)
        {
            var part = query with { From = to - month > query.From ? to - month : query.From, To = to, Descending = true };
            string? cursor = null;
            do
            {
                var page = await events.QueryAsync(reader, part, new PageRequest(Math.Min(PageRequest.MaxLimit, most + 1 - all.Count), cursor), ct).ConfigureAwait(false);
                if (!page.TryGetValue(out var rows, out var error))
                {
                    return error;
                }

                all.AddRange(rows.Items);
                if (all.Count > most)
                {
                    return (all[..most], true);
                }

                cursor = rows.NextCursor;
            }
            while (cursor is not null);
        }

        return (all, false);
    }

    /// <summary>A field of the payload as text; <see langword="null"/> when it is not there.</summary>
    public static string? Field(JournalEvent e, string name) =>
        !e.Payload.TryGetValue(name, out var value) || value.Kind == WpValueKind.Null ? null : value.Kind == WpValueKind.String ? value.AsString() : value.ToString();
}
