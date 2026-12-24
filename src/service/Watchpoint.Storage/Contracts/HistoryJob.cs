namespace Watchpoint.Storage.Contracts;

/// <summary>What a history job does (spec HIS §8–§10).</summary>
public enum HistoryJobKind
{
    /// <summary>Drops rows past retention.</summary>
    Retention,

    /// <summary>Compresses old chunks.</summary>
    Compression,

    /// <summary>Refreshes the aggregates.</summary>
    Aggregates,

    /// <summary>Removes the personal data of old rows (spec HIS §12).</summary>
    Privacy,

    /// <summary>Writes rows past retention to the archive, and drops them (spec HIS §11).</summary>
    Archive,
}

/// <summary>The run statistics of one history job (spec HLT §5): a TimescaleDB policy job, or a pass the node runs itself.</summary>
/// <param name="Kind">What the job does.</param>
/// <param name="Table">The table or aggregate of a policy job; null for a pass of the node.</param>
/// <param name="Scheduled">False when the job was switched off, or when this node has no archive while another node has one.</param>
/// <param name="Interval">The job's own schedule; null for a pass that runs only until it succeeds.</param>
/// <param name="SinceSuccess">
/// The time since the last successful run, or since the first failure of a job that never succeeded; null when there is neither.
/// </param>
/// <param name="Late">
/// How long the job has been behind: past its next start while it does not fail, without a success while it does. For a
/// database job never counted from before the database server started, so that one that was off is not late the moment it
/// is back. Null when the job has not been due yet.
/// </param>
/// <param name="ConsecutiveFailures">The runs that failed since the last success.</param>
/// <param name="Error">The code of the last failure (SQLSTATE or exception type), never its message; null when none or not readable.</param>
/// <param name="WaitingDays">The days of history that wait for the archive; null for other jobs.</param>
/// <param name="HistoryBytes">The size of the whole history in the database, with the archive; null for other jobs.</param>
public sealed record HistoryJob(
    HistoryJobKind Kind,
    string? Table,
    bool Scheduled,
    TimeSpan? Interval,
    TimeSpan? SinceSuccess,
    int ConsecutiveFailures,
    string? Error,
    TimeSpan? Late,
    int? WaitingDays = null,
    long? HistoryBytes = null);
