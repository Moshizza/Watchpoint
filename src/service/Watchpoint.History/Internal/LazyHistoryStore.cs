using Watchpoint.History.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal;

/// <summary>
/// The history store of the configured provider, created on first use: the store map exists only after the storage start-up
/// phases, while the history service starts with the host. A failure (storage not ready) is not remembered: the caller retries.
/// </summary>
/// <param name="create">Creates the store of the history database.</param>
/// <param name="configuration">The policy overrides and the retention settings: they are configuration, not in the history database (CFG §7.1).</param>
internal sealed class LazyHistoryStore(Func<IHistoryStore> create, HistoryConfigStore configuration) : IHistoryStore
{
    private IHistoryStore? _inner;

    private IHistoryStore Inner => _inner ??= create();

    public IHistoryPrivacyStore Privacy => Inner.Privacy;

    public IHistoryArchiveStore Archive => Inner.Archive;

    public Task EnsureSchemaAsync(DateTimeOffset now, CancellationToken ct) => Inner.EnsureSchemaAsync(now, ct);

    public Task<int> WriteEventsAsync(IReadOnlyList<HistoryEventRow> rows, CancellationToken ct) => Inner.WriteEventsAsync(rows, ct);

    public Task<int> WriteAlarmsAsync(IReadOnlyList<HistoryAlarmRow> alarms, IReadOnlyList<HistoryAlarmTimelineRow> timeline, CancellationToken ct) =>
        Inner.WriteAlarmsAsync(alarms, timeline, ct);

    public Task<int> WriteCommandsAsync(IReadOnlyList<HistoryCommandRow> rows, CancellationToken ct) => Inner.WriteCommandsAsync(rows, ct);

    public Task<int> WritePropertyChangesAsync(IReadOnlyList<HistoryPropertyRow> rows, CancellationToken ct) => Inner.WritePropertyChangesAsync(rows, ct);

    public Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetCommandTimesAsync(IReadOnlyList<Guid> ids, CancellationToken ct) => Inner.GetCommandTimesAsync(ids, ct);

    public Task<IReadOnlyList<HistoryPropertyRow>> GetLastPropertyRowsAsync(IReadOnlyList<(Guid DeviceId, string Path)> keys, CancellationToken ct) =>
        Inner.GetLastPropertyRowsAsync(keys, ct);

    public async Task<IReadOnlyList<HistoryPolicyOverrideRow>> GetPolicyOverridesAsync(CancellationToken ct) =>
        [.. (await configuration.GetOverridesAsync(ct).ConfigureAwait(false)).Select(o => new HistoryPolicyOverrideRow(o.Scope, o.Key, o.Path, o.Policy))];

    public Task<IReadOnlyList<HistoryEventRow>> QueryEventsAsync(HistoryEventFilter filter, int limit, TimeSpan timeout, CancellationToken ct) =>
        Inner.QueryEventsAsync(filter, limit, timeout, ct);

    public Task<IReadOnlyList<HistoryAlarmRow>> QueryAlarmsAsync(HistoryAlarmFilter filter, int limit, TimeSpan timeout, CancellationToken ct) =>
        Inner.QueryAlarmsAsync(filter, limit, timeout, ct);

    public Task<IReadOnlyList<HistoryAlarmTimelineRow>> GetAlarmTimelineAsync(Guid alarmId, TimeSpan timeout, CancellationToken ct) =>
        Inner.GetAlarmTimelineAsync(alarmId, timeout, ct);

    public Task<IReadOnlyList<HistoryCommandRow>> QueryCommandsAsync(HistoryCommandFilter filter, int limit, TimeSpan timeout, CancellationToken ct) =>
        Inner.QueryCommandsAsync(filter, limit, timeout, ct);

    public Task<IReadOnlyList<HistorySeriesRow>> QuerySeriesAsync(HistorySeriesRequest request, TimeSpan timeout, CancellationToken ct) =>
        Inner.QuerySeriesAsync(request, timeout, ct);

    public Task<HistoryKnown> QueryKnownAsync(HistoryKnownRequest request, TimeSpan timeout, CancellationToken ct) => Inner.QueryKnownAsync(request, timeout, ct);

    public Task<HistoryGapState> BeginGapsAsync(DateTimeOffset now, CancellationToken ct) => Inner.BeginGapsAsync(now, ct);

    public Task<IReadOnlyList<(Guid EntityId, string Path)>?> WriteGapsAsync(HistoryGapChange change, CancellationToken ct) => Inner.WriteGapsAsync(change, ct);

    public Task<IReadOnlyDictionary<Guid, Guid?>> GetHomesAsync(CancellationToken ct) => Inner.GetHomesAsync(ct);

    public Task WriteHomesAsync(IReadOnlyList<HistoryHome> homes, DateTimeOffset at, CancellationToken ct) => Inner.WriteHomesAsync(homes, at, ct);

    public Task ResumedAsync(DateTimeOffset runningSince, DateTimeOffset? lastBefore, TimeSpan tolerance, CancellationToken ct) =>
        Inner.ResumedAsync(runningSince, lastBefore, tolerance, ct);

    public Task RecordedAsync(DateTimeOffset until, DateTimeOffset now, CancellationToken ct) => Inner.RecordedAsync(until, now, ct);

    public Task<IReadOnlyList<HistoryAlarmStatsRow>> AlarmStatsAsync(HistoryAlarmStatsRequest request, TimeSpan timeout, CancellationToken ct) =>
        Inner.AlarmStatsAsync(request, timeout, ct);

    public Task<IReadOnlyList<HistoryEventStatsRow>> EventStatsAsync(HistoryEventStatsRequest request, TimeSpan timeout, CancellationToken ct) =>
        Inner.EventStatsAsync(request, timeout, ct);

    public Task<IReadOnlyList<HistoryBucketRow>> CountAsync(HistoryCountRequest request, TimeSpan timeout, CancellationToken ct) =>
        Inner.CountAsync(request, timeout, ct);

    public async Task<IReadOnlyDictionary<string, int>> GetRetentionOverridesAsync(CancellationToken ct) =>
        (await configuration.GetRetentionAsync(ct).ConfigureAwait(false)).Days;

    public Task<HistoryRetentionResult> ApplyRetentionAsync(IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, HistoryArchiveUse archive, CancellationToken ct) =>
        Inner.ApplyRetentionAsync(retentionByTable, now, archive, ct);

    public Task ApplyCompressionAsync(CancellationToken ct) => Inner.ApplyCompressionAsync(ct);

    public Task<IReadOnlyList<HistoryJob>?> GetPolicyJobsAsync(CancellationToken ct) => Inner.GetPolicyJobsAsync(ct);

    public Task EnsureAggregatesSchemaAsync(CancellationToken ct) => Inner.EnsureAggregatesSchemaAsync(ct);

    public Task<IReadOnlyDictionary<string, long>> RefreshAggregatesAsync(DateTimeOffset now, CancellationToken ct) => Inner.RefreshAggregatesAsync(now, ct);

    public Task<IReadOnlyDictionary<string, long>> GetTableSizesAsync(CancellationToken ct) => Inner.GetTableSizesAsync(ct);
}
