using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Capacity;
using Watchpoint.Health.Internal.History;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Health.Internal.Api;

/// <summary>What the API reads (spec HLT §9): the cluster snapshot, an item's history and the recommendations.</summary>
internal sealed class HealthService(ClusterHealthAggregator aggregator, CapacityAdvisor advisor, IHealthHistoryStore history, TimeProvider time) : IHealthReader
{
    /// <summary>The longest history range (the retention).</summary>
    public static readonly TimeSpan MaxHistoryRange = HealthHistory.Retention;

    /// <summary>The history range when none is given.</summary>
    public static readonly TimeSpan DefaultHistoryRange = TimeSpan.FromHours(24);

    /// <summary>Gets the current recommendations.</summary>
    public IReadOnlyList<Recommendation> Recommendations => advisor.Current;

    /// <summary>The current cluster snapshot.</summary>
    /// <returns>The snapshot.</returns>
    public HealthSnapshot Snapshot() => aggregator.Snapshot(time.GetUtcNow(), advisor.Current);

    /// <summary>An item's five-minute series.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="from">The start (default: <paramref name="to"/> − 24 h).</param>
    /// <param name="to">The end (default: now).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The buckets, oldest first; <c>health.item.not_found</c> for an item neither current nor in the history.</returns>
    public async Task<Result<IReadOnlyList<MetricAggregate>>> HistoryAsync(string itemId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? time.GetUtcNow();
        var start = from ?? end - DefaultHistoryRange;
        if (start >= end || end - start > MaxHistoryRange)
        {
            return CommonErrors.ValidationFailed([FieldError.Create(from is null ? "/to" : "/from", CommonErrorCodes.ValueOutOfRange,
                ("maxDays", (int)MaxHistoryRange.TotalDays))]);
        }

        var rows = await history.ReadAsync(itemId, start, end, ct).ConfigureAwait(false);
        if (rows.Count == 0 && !Snapshot().Items.Any(i => i.Id == itemId))
        {
            return HealthErrors.ItemNotFound(itemId);
        }

        return Result.Success(rows);
    }
}
