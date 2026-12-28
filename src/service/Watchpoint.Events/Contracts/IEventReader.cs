using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>
/// The journal as one person may see it (spec EVT §7): scope of <c>operate.events.view</c>, system events, personal data. The endpoints and
/// the reports read through it, so that the rule is written once. What a query asks for in <c>Scope</c>, <c>CanViewSystemEvents</c> or
/// <c>CanViewPersonalData</c> is replaced.
/// </summary>
public interface IEventReader
{
    /// <summary>The query with what the reader may see, for a caller that runs it later.</summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">Which events.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The query.</returns>
    Task<EventQuery> WithinAsync(ICurrentUser reader, EventQuery query, CancellationToken ct);

    /// <summary>One event; personal data is masked for a reader who may not see it.</summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="id">The event.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The event, or "not found" also for one the reader may not see.</returns>
    Task<Result<JournalEvent>> FindAsync(ICurrentUser reader, Guid id, CancellationToken ct);

    /// <summary>Lists events; personal data is masked for a reader who may not see it.</summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">Which events.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The page.</returns>
    Task<Result<Page<JournalEvent>>> QueryAsync(ICurrentUser reader, EventQuery query, PageRequest page, CancellationToken ct);

    /// <summary>Counts events per period and group, at most <see cref="EventStatsQuery.MaxDays"/> days.</summary>
    /// <param name="reader">Who reads.</param>
    /// <param name="query">Which events.</param>
    /// <param name="period"><c>hour</c>, <c>day</c>, <c>week</c>, <c>month</c>, or <see langword="null"/> for the whole range.</param>
    /// <param name="timeZone">The IANA time zone in which a period starts.</param>
    /// <param name="groupBy">The groups.</param>
    /// <param name="limit">The most rows.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows by period, the most frequent first.</returns>
    Task<Result<IReadOnlyList<HistoryEventStatsRow>>> StatsAsync(ICurrentUser reader, EventQuery query, string? period, string timeZone, IReadOnlyList<HistoryEventGroup> groupBy,
        int limit, CancellationToken ct);
}
