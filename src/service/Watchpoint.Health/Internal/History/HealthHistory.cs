using Microsoft.EntityFrameworkCore;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Aggregation;

namespace Watchpoint.Health.Internal.History;

/// <summary>A five-minute aggregate of one metric of one item.</summary>
/// <param name="NodeId">The node that measured it.</param>
/// <param name="ItemId">The item id.</param>
/// <param name="Metric">The metric key.</param>
/// <param name="Bucket">The start of the five-minute bucket.</param>
/// <param name="Min">The smallest value.</param>
/// <param name="Avg">The average value.</param>
/// <param name="Max">The largest value.</param>
/// <param name="Count">How many samples.</param>
internal sealed record MetricAggregate(Guid NodeId, string ItemId, string Metric, DateTimeOffset Bucket, decimal Min, decimal Avg, decimal Max, int Count);

/// <summary>Stores and reads the five-minute aggregates (<c>wp_health.metrics_5m</c>).</summary>
internal interface IHealthHistoryStore
{
    /// <summary>Writes closed buckets.</summary>
    /// <param name="rows">The aggregates.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task WriteAsync(IReadOnlyList<MetricAggregate> rows, CancellationToken ct);

    /// <summary>Reads the aggregates of an item (or, with <paramref name="itemId"/> null, of every item) in a range.</summary>
    /// <param name="itemId">The item, or null for every item.</param>
    /// <param name="from">The first bucket (inclusive).</param>
    /// <param name="to">The end (exclusive).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The rows ordered by bucket.</returns>
    Task<IReadOnlyList<MetricAggregate>> ReadAsync(string? itemId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    /// <summary>Reads the aggregates of some metrics, every item, in a range (the capacity advisor).</summary>
    /// <param name="metrics">The metric keys.</param>
    /// <param name="from">The first bucket (inclusive).</param>
    /// <param name="to">The end (exclusive).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The rows ordered by bucket.</returns>
    Task<IReadOnlyList<MetricAggregate>> ReadMetricsAsync(IReadOnlyCollection<string> metrics, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    /// <summary>Deletes the buckets older than <paramref name="before"/>.</summary>
    /// <param name="before">The cut-off.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of rows deleted.</returns>
    Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct);
}

/// <summary>The EF Core store.</summary>
internal sealed class HealthHistoryStore(IDbContextFactory<HealthDbContext> factory) : IHealthHistoryStore
{
    public async Task WriteAsync(IReadOnlyList<MetricAggregate> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        foreach (var r in rows)
        {
            // A bucket rewritten after a restart within the same five minutes replaces the earlier partial row.
            var existing = await db.Metrics.AsTracking()
                .FirstOrDefaultAsync(m => m.NodeId == r.NodeId && m.ItemId == r.ItemId && m.Metric == r.Metric && m.Bucket == r.Bucket, ct).ConfigureAwait(false);
            if (existing is null)
            {
                db.Metrics.Add(new MetricAggregateRecord { NodeId = r.NodeId, ItemId = r.ItemId, Metric = r.Metric, Bucket = r.Bucket, Min = r.Min, Avg = r.Avg, Max = r.Max, Count = r.Count });
            }
            else
            {
                var count = existing.Count + r.Count;
                existing.Avg = ((existing.Avg * existing.Count) + (r.Avg * r.Count)) / count;
                existing.Min = Math.Min(existing.Min, r.Min);
                existing.Max = Math.Max(existing.Max, r.Max);
                existing.Count = count;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MetricAggregate>> ReadAsync(string? itemId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.Metrics.Where(m => m.Bucket >= from && m.Bucket < to);
        if (itemId is not null)
        {
            query = query.Where(m => m.ItemId == itemId);
        }

        var rows = await query.ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.OrderBy(m => m.Bucket).ThenBy(m => m.Metric, StringComparer.Ordinal)
            .Select(m => new MetricAggregate(m.NodeId, m.ItemId, m.Metric, m.Bucket, m.Min, m.Avg, m.Max, m.Count))];
    }

    public async Task<IReadOnlyList<MetricAggregate>> ReadMetricsAsync(IReadOnlyCollection<string> metrics, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Metrics.Where(m => m.Bucket >= from && m.Bucket < to && metrics.Contains(m.Metric)).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.OrderBy(m => m.Bucket).Select(m => new MetricAggregate(m.NodeId, m.ItemId, m.Metric, m.Bucket, m.Min, m.Avg, m.Max, m.Count))];
    }

    public async Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Metrics.Where(m => m.Bucket < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// The five-minute history (spec HLT §6, HLT-U-017): accumulates the metrics of this node's snapshots into five-minute
/// buckets (min/avg/max), writes each bucket when the next one starts, and purges buckets older than 30 days once an hour.
/// </summary>
internal sealed class HealthHistory(IHealthHistoryStore store) : IHealthSnapshotObserver
{
    /// <summary>The bucket width.</summary>
    public static readonly TimeSpan Bucket = TimeSpan.FromMinutes(5);

    /// <summary>How long buckets are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static readonly TimeSpan _purgeEvery = TimeSpan.FromHours(1);

    private readonly Dictionary<(string Item, string Metric), Accumulator> _open = [];
    private DateTimeOffset? _openBucket;
    private Guid _node;
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    /// <summary>The start of the bucket holding <paramref name="at"/>.</summary>
    /// <param name="at">An instant.</param>
    /// <returns>The bucket start, in UTC.</returns>
    public static DateTimeOffset BucketOf(DateTimeOffset at) => new(at.UtcTicks - (at.UtcTicks % Bucket.Ticks), TimeSpan.Zero);

    public async ValueTask OnSnapshotAsync(NodeHealthSnapshot snapshot, CancellationToken ct)
    {
        var bucket = BucketOf(snapshot.At);
        if (_openBucket is { } open && bucket != open)
        {
            await FlushAsync(ct).ConfigureAwait(false);
        }

        _openBucket = bucket;
        _node = snapshot.Node.Id;
        foreach (var item in snapshot.Items.Where(i => i.Status != HealthStatus.Unknown))
        {
            foreach (var metric in item.Metrics)
            {
                var key = (item.Id, metric.Name);
                if (!_open.TryGetValue(key, out var acc))
                {
                    _open[key] = acc = new Accumulator();
                }

                acc.Add(metric.Value);
            }
        }

        if (snapshot.At - _lastPurge >= _purgeEvery)
        {
            _lastPurge = snapshot.At;
            await store.PurgeAsync(snapshot.At - Retention, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the open bucket (at shutdown, or when the next bucket starts).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task FlushAsync(CancellationToken ct)
    {
        if (_openBucket is not { } bucket || _open.Count == 0)
        {
            return;
        }

        var rows = _open.OrderBy(p => p.Key.Item, StringComparer.Ordinal).ThenBy(p => p.Key.Metric, StringComparer.Ordinal)
            .Select(p => new MetricAggregate(_node, p.Key.Item, p.Key.Metric, bucket, p.Value.Min, Math.Round(p.Value.Sum / p.Value.Count, 4), p.Value.Max, p.Value.Count))
            .ToList();
        _open.Clear();
        await store.WriteAsync(rows, ct).ConfigureAwait(false);
    }

    private sealed class Accumulator
    {
        public decimal Min { get; private set; } = decimal.MaxValue;

        public decimal Max { get; private set; } = decimal.MinValue;

        public decimal Sum { get; private set; }

        public int Count { get; private set; }

        public void Add(decimal value)
        {
            Min = Math.Min(Min, value);
            Max = Math.Max(Max, value);
            Sum += value;
            Count++;
        }
    }
}
