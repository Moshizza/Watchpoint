using System.Globalization;

namespace Watchpoint.Storage.Contracts;

/// <summary>A monthly range partition of a history table, without TimescaleDB (spec HIS §4, §8).</summary>
/// <param name="Name">The partition table name (<c>&lt;table&gt;_pYYYYMM</c>).</param>
/// <param name="From">The inclusive start of the covered month.</param>
/// <param name="To">The exclusive end (the following month).</param>
public readonly record struct HistoryPartitionInfo(string Name, DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// Plans the monthly partitions of a history table without TimescaleDB (spec HIS §4, §8): which ones to create ahead of the
/// current time, and which existing ones are entirely past retention and can be dropped. Pure and provider-neutral, so it can
/// be tested without a database; the provider turns the plan into <c>CREATE TABLE</c> / <c>DROP TABLE</c>.
/// </summary>
public static class HistoryPartitionPlanner
{
    /// <summary>The month before the current one, up to this many months ahead, are created (spec HIS §4: one before, current, three ahead).</summary>
    public const int MonthsAhead = 3;

    /// <summary>Plans the partitions a table should have from the month before <paramref name="now"/> to <see cref="MonthsAhead"/> months ahead.</summary>
    /// <param name="table">The table name (used as the partition name prefix).</param>
    /// <param name="now">The current time.</param>
    /// <returns>The partitions, oldest first.</returns>
    public static IReadOnlyList<HistoryPartitionInfo> PlanCreate(string table, DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        var first = new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-1);
        var result = new List<HistoryPartitionInfo>();
        for (var i = 0; i <= MonthsAhead + 1; i++)
        {
            var from = first.AddMonths(i);
            var to = from.AddMonths(1);
            result.Add(new HistoryPartitionInfo(PartitionName(table, from), from, to));
        }

        return result;
    }

    /// <summary>
    /// Selects which of the <paramref name="existing"/> partitions are entirely older than <paramref name="retention"/> and can
    /// be dropped: a partition is kept as long as any part of it is within retention.
    /// </summary>
    /// <param name="existing">The partitions currently present (never includes the <c>_default</c> partition: it is never dropped).</param>
    /// <param name="now">The current time.</param>
    /// <param name="retention">How long rows are kept.</param>
    /// <returns>The partitions to drop, oldest first.</returns>
    public static IReadOnlyList<HistoryPartitionInfo> PlanDrop(IReadOnlyList<HistoryPartitionInfo> existing, DateTimeOffset now, TimeSpan retention)
    {
        var cutoff = now - retention;
        return [.. existing.Where(p => p.To <= cutoff).OrderBy(p => p.From)];
    }

    /// <summary>Parses the month a partition name encodes (<c>&lt;table&gt;_pYYYYMM</c>), or <see langword="null"/> for the default partition or an unrecognised name.</summary>
    /// <param name="table">The table name.</param>
    /// <param name="partitionName">The partition name.</param>
    /// <returns>The partition, or <see langword="null"/>.</returns>
    public static HistoryPartitionInfo? Parse(string table, string partitionName)
    {
        var prefix = table + "_p";
        if (!partitionName.StartsWith(prefix, StringComparison.Ordinal)
            || !DateTime.TryParseExact(partitionName[prefix.Length..], "yyyyMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
        {
            return null;
        }

        var start = DateTime.SpecifyKind(from, DateTimeKind.Utc);
        return new HistoryPartitionInfo(partitionName, start, start.AddMonths(1));
    }

    private static string PartitionName(string table, DateTime month) => $"{table}_p{month.ToString("yyyyMM", CultureInfo.InvariantCulture)}";
}

/// <summary>The outcome of one retention pass (spec HIS §8).</summary>
/// <param name="ChunksDropped">The number of chunks or partitions dropped, by table.</param>
/// <param name="ArchivedElsewhere">Whether this node has no archive while another node has one: the archived tables were left alone.</param>
public sealed record HistoryRetentionResult(IReadOnlyDictionary<string, int> ChunksDropped, bool ArchivedElsewhere = false);
