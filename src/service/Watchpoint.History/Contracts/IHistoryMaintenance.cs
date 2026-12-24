using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Contracts;

/// <summary>Whether the TimescaleDB policy jobs could be read.</summary>
public enum HistoryPolicyJobs
{
    /// <summary>No TimescaleDB: the node's own passes are all there is.</summary>
    None,

    /// <summary>The statistics were read.</summary>
    Read,

    /// <summary>The database is unreachable or its user may not read the statistics.</summary>
    Unreadable,
}

/// <summary>The history jobs as they stand now.</summary>
/// <param name="PolicyJobs">Whether the policy jobs could be read.</param>
/// <param name="Jobs">The policy jobs.</param>
public sealed record HistoryMaintenanceStatus(HistoryPolicyJobs PolicyJobs, IReadOnlyList<HistoryJob> Jobs);

/// <summary>Reports whether retention, compression and the aggregates keep running (spec HLT §5).</summary>
public interface IHistoryMaintenance
{
    /// <summary>The retention, compression and aggregate passes of this node that have run; no database query.</summary>
    /// <returns>The passes.</returns>
    IReadOnlyList<HistoryJob> Passes();

    /// <summary>Reads the policy jobs; a failure to read is part of the result, not an exception.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The status.</returns>
    ValueTask<HistoryMaintenanceStatus> GetAsync(CancellationToken ct);
}
