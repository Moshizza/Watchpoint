namespace Watchpoint.Storage.Contracts;

/// <summary>
/// The history store (spec STO §3, HIS §4): provider-specific bulk writes and queries on the history tables. Writes are
/// idempotent: a row written twice is stored once, and alarm and command rows merge monotonically.
/// </summary>
public interface IHistoryStore
{
    /// <summary>The removal of personal data from old rows (spec HIS §12).</summary>
    IHistoryPrivacyStore Privacy { get; }

    /// <summary>Moves old rows out to an archive (spec HIS §11).</summary>
    IHistoryArchiveStore Archive { get; }

    /// <summary>Creates the history tables, indexes and (hyper)tables or partitions if they are missing; safe to call repeatedly and from several nodes.</summary>
    /// <param name="now">The current time: partitions are created from the month before it, up to three months ahead.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task EnsureSchemaAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Stores event rows; rows whose <c>(id, time)</c> exist are ignored.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of rows inserted.</returns>
    Task<int> WriteEventsAsync(IReadOnlyList<HistoryEventRow> rows, CancellationToken ct);

    /// <summary>
    /// Stores alarm rows (one per alarm) and timeline rows in one transaction. An existing alarm row is merged: state, final
    /// priority and escalation follow the newest <see cref="HistoryAlarmRow.Seq"/>, timestamps are set once, the count only grows.
    /// </summary>
    /// <param name="alarms">The folded rows, at most one per alarm id.</param>
    /// <param name="timeline">The timeline rows; rows whose <c>(record_id, time)</c> exist are ignored.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of alarm and timeline rows written.</returns>
    Task<int> WriteAlarmsAsync(IReadOnlyList<HistoryAlarmRow> alarms, IReadOnlyList<HistoryAlarmTimelineRow> timeline, CancellationToken ct);

    /// <summary>Stores command rows (one per command), merged like alarm rows.</summary>
    /// <param name="rows">The folded rows, at most one per command id.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of rows written.</returns>
    Task<int> WriteCommandsAsync(IReadOnlyList<HistoryCommandRow> rows, CancellationToken ct);

    /// <summary>Stores property changes; rows whose <c>(record_id, time)</c> exist are ignored.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of rows inserted.</returns>
    Task<int> WritePropertyChangesAsync(IReadOnlyList<HistoryPropertyRow> rows, CancellationToken ct);

    /// <summary>Returns the request time (the row key) of the stored commands among <paramref name="ids"/>.</summary>
    /// <param name="ids">The command ids.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The request time by command id; commands that are not stored are missing.</returns>
    Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetCommandTimesAsync(IReadOnlyList<Guid> ids, CancellationToken ct);

    /// <summary>Returns the latest stored row of each (device, path) that has one.</summary>
    /// <param name="keys">The keys.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows.</returns>
    Task<IReadOnlyList<HistoryPropertyRow>> GetLastPropertyRowsAsync(IReadOnlyList<(Guid DeviceId, string Path)> keys, CancellationToken ct);

    /// <summary>Returns all policy overrides.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The overrides.</returns>
    Task<IReadOnlyList<HistoryPolicyOverrideRow>> GetPolicyOverridesAsync(CancellationToken ct);

    /// <summary>Queries events in keyset order (time, then id; direction per filter).</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="limit">The most rows to return.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows.</returns>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<IReadOnlyList<HistoryEventRow>> QueryEventsAsync(HistoryEventFilter filter, int limit, TimeSpan timeout, CancellationToken ct);

    /// <summary>Queries alarms in keyset order.</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="limit">The most rows to return.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows.</returns>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<IReadOnlyList<HistoryAlarmRow>> QueryAlarmsAsync(HistoryAlarmFilter filter, int limit, TimeSpan timeout, CancellationToken ct);

    /// <summary>Returns the timeline of an alarm, oldest first.</summary>
    /// <param name="alarmId">The alarm.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows.</returns>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<IReadOnlyList<HistoryAlarmTimelineRow>> GetAlarmTimelineAsync(Guid alarmId, TimeSpan timeout, CancellationToken ct);

    /// <summary>Queries commands in keyset order.</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="limit">The most rows to return.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows.</returns>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<IReadOnlyList<HistoryCommandRow>> QueryCommandsAsync(HistoryCommandFilter filter, int limit, TimeSpan timeout, CancellationToken ct);

    /// <summary>Queries a property series, oldest first.</summary>
    /// <param name="request">The request.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>At most <see cref="HistorySeriesRequest.Limit"/> rows.</returns>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<IReadOnlyList<HistorySeriesRow>> QuerySeriesAsync(HistorySeriesRequest request, TimeSpan timeout, CancellationToken ct);

    /// <summary>Reads what is needed to say which value held in a bucket without a row: one query for the values before the period, one for the gaps, one for the time recorded.</summary>
    /// <param name="request">The request.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The values and gaps.</returns>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<HistoryKnown> QueryKnownAsync(HistoryKnownRequest request, TimeSpan timeout, CancellationToken ct);

    /// <summary>
    /// Returns what the stored gaps say. The first time on a site it begins them: nothing is known of the time before <paramref name="now"/>, and the
    /// devices and servers whose last health event says that they are offline are not reachable. That reads the health events, so it is no part of the schema.
    /// </summary>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The state.</returns>
    Task<HistoryGapState> BeginGapsAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Stores a change of the gaps (spec HIS §5.1) and the place in the log it is made from, in one transaction.</summary>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// Which entities and paths of the change have a gap that lasts now; <see langword="null"/> when the gaps are not at the expected place, because
    /// another node wrote: nothing was stored.
    /// </returns>
    Task<IReadOnlyList<(Guid EntityId, string Path)>?> WriteGapsAsync(HistoryGapChange change, CancellationToken ct);

    /// <summary>Returns where every device belonged when it was last compared (<see cref="HistoryHome.Home"/>).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The homes by device.</returns>
    Task<IReadOnlyDictionary<Guid, Guid?>> GetHomesAsync(CancellationToken ct);

    /// <summary>Stores where devices belong, and for those that were moved the end of what was known (<see cref="HistoryGaps.Moved"/>).</summary>
    /// <param name="homes">What changed.</param>
    /// <param name="at">When it changed.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task WriteHomesAsync(IReadOnlyList<HistoryHome> homes, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Says that a node records that runs since a time. When none ran for longer than <paramref name="tolerance"/> before, that is a gap of everything.
    /// </summary>
    /// <param name="runningSince">Since when the node runs.</param>
    /// <param name="lastBefore">The newest record of the log from before that, if it read one: a node ran until then at least.</param>
    /// <param name="tolerance">A pause that is no gap.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task ResumedAsync(DateTimeOffset runningSince, DateTimeOffset? lastBefore, TimeSpan tolerance, CancellationToken ct);

    /// <summary>Says that a node runs, and up to when history has recorded.</summary>
    /// <param name="until">The time up to which the log is written.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task RecordedAsync(DateTimeOffset until, DateTimeOffset now, CancellationToken ct);

    /// <summary>Statistics of the alarms a filter selects, per period and group.</summary>
    /// <param name="request">The request.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>At most <see cref="HistoryAlarmStatsRequest.Limit"/> rows, by period, then the most alarms first.</returns>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<IReadOnlyList<HistoryAlarmStatsRow>> AlarmStatsAsync(HistoryAlarmStatsRequest request, TimeSpan timeout, CancellationToken ct);

    /// <summary>Counts events per period and group.</summary>
    /// <param name="request">The request.</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows by period, the most frequent first.</returns>
    Task<IReadOnlyList<HistoryEventStatsRow>> EventStatsAsync(HistoryEventStatsRequest request, TimeSpan timeout, CancellationToken ct);

    /// <summary>Counts rows per bucket and group.</summary>
    /// <param name="request">The request; columns must be whitelisted (<see cref="HistoryCountColumns"/>).</param>
    /// <param name="timeout">The statement timeout.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The counts, ordered by bucket.</returns>
    /// <exception cref="ArgumentException">A column is not whitelisted.</exception>
    /// <exception cref="HistoryQueryTimeoutException">The statement timeout elapsed.</exception>
    Task<IReadOnlyList<HistoryBucketRow>> CountAsync(HistoryCountRequest request, TimeSpan timeout, CancellationToken ct);

    /// <summary>Returns the retention overrides stored in <c>wp_history.settings</c> (days by category); a missing category uses the spec default.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The overrides.</returns>
    Task<IReadOnlyDictionary<string, int>> GetRetentionOverridesAsync(CancellationToken ct);

    /// <summary>
    /// Applies retention (spec HIS §8): with TimescaleDB, sets the retention policy of every (hyper)table named in
    /// <paramref name="retentionByTable"/>; without it, drops the monthly partitions entirely past retention and tops up the
    /// partitions ahead of <paramref name="now"/>, and deletes aggregate rows past retention.
    /// </summary>
    /// <param name="retentionByTable">How long to keep rows, by table name (<c>events</c>, <c>alarms</c>, <c>alarm_timeline</c>, <c>commands</c>,
    /// <c>property_changes</c>, and the <see cref="HistoryAggregates"/> table names).</param>
    /// <param name="now">The current time.</param>
    /// <param name="archive">Whether this node archives. While any node does, only the aggregates are dropped here, the tables by <see cref="Archive"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many chunks or partitions were dropped, by table, and whether only another node archives.</returns>
    Task<HistoryRetentionResult> ApplyRetentionAsync(IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, HistoryArchiveUse archive, CancellationToken ct);

    /// <summary>Enables native compression and its policy on every history table (spec HIS §9); a no-op without TimescaleDB. Throws when a table is busy: the caller retries.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task ApplyCompressionAsync(CancellationToken ct);

    /// <summary>
    /// Creates the aggregates (spec HIS §10): TimescaleDB continuous aggregates with their refresh policies, or (without it)
    /// the plain aggregate tables and the watermark table of the fallback jobs. Safe to call repeatedly and from several nodes.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task EnsureAggregatesSchemaAsync(CancellationToken ct);

    /// <summary>
    /// Reads the run statistics of the TimescaleDB policy jobs of the history tables (spec HLT §5) with one query on the job
    /// views, which takes no lock on a history table. Error messages are not read: they can carry row values.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The jobs, or null without TimescaleDB. Throws when the statistics cannot be read.</returns>
    Task<IReadOnlyList<HistoryJob>?> GetPolicyJobsAsync(CancellationToken ct);

    /// <summary>
    /// Advances the fallback aggregate jobs by one tick (without TimescaleDB only: continuous aggregates refresh themselves and
    /// this is a no-op). Recomputes each aggregate's watermark window and upserts its buckets.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The number of bucket rows written, by aggregate name.</returns>
    Task<IReadOnlyDictionary<string, long>> RefreshAggregatesAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Returns the on-disk size of each history table (<c>watchpoint.history.size</c>, spec HIS §13).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The size in bytes, by table.</returns>
    Task<IReadOnlyDictionary<string, long>> GetTableSizesAsync(CancellationToken ct);
}

/// <summary>A history query ran into its statement timeout.</summary>
public sealed class HistoryQueryTimeoutException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="HistoryQueryTimeoutException"/> class.</summary>
    public HistoryQueryTimeoutException()
        : base("The history query exceeded its statement timeout.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="HistoryQueryTimeoutException"/> class.</summary>
    /// <param name="inner">The database exception.</param>
    public HistoryQueryTimeoutException(Exception inner)
        : base("The history query exceeded its statement timeout.", inner)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="HistoryQueryTimeoutException"/> class.</summary>
    /// <param name="message">The message.</param>
    public HistoryQueryTimeoutException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="HistoryQueryTimeoutException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="inner">The database exception.</param>
    public HistoryQueryTimeoutException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
