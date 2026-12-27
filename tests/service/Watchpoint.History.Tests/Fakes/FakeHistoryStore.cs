using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Tests.Fakes;

/// <summary>An in-memory history store: records every write, can fail or stall writes, and serves scripted query results.</summary>
internal sealed class FakeHistoryStore : IHistoryStore
{
    private readonly Lock _gate = new();
    private int _failures;

    public FakePrivacyStore PrivacyStore { get; } = new();

    public IHistoryPrivacyStore Privacy => PrivacyStore;

    public FakeArchiveStore ArchiveStore { get; } = new();

    public IHistoryArchiveStore Archive => ArchiveStore;

    public List<IReadOnlyList<HistoryEventRow>> EventWrites { get; } = [];

    public List<(IReadOnlyList<HistoryAlarmRow> Alarms, IReadOnlyList<HistoryAlarmTimelineRow> Timeline)> AlarmWrites { get; } = [];

    public List<IReadOnlyList<HistoryCommandRow>> CommandWrites { get; } = [];

    public List<IReadOnlyList<HistoryPropertyRow>> PropertyWrites { get; } = [];

    public Dictionary<Guid, DateTimeOffset> CommandTimes { get; } = [];

    public List<IReadOnlyList<Guid>> CommandTimeLookups { get; } = [];

    public List<IReadOnlyList<(Guid DeviceId, string Path)>> LastRowLookups { get; } = [];

    public List<HistoryPropertyRow> LastRows { get; } = [];

    public List<TimeSpan> EventTimeouts { get; } = [];

    public List<HistoryPolicyOverrideRow> Overrides { get; } = [];

    public int WriteAttempts { get; private set; }

    public int SchemaCalls { get; private set; }

    /// <summary>The next writes fail this many times with an exception.</summary>
    public void FailNext(int count)
    {
        lock (_gate)
        {
            _failures = count;
        }
    }

    /// <summary>Raised on every write attempt, successful or not.</summary>
    public Action? OnAttempt { get; set; }

    public Func<HistoryEventFilter, int, IReadOnlyList<HistoryEventRow>>? EventQuery { get; set; }

    public Func<HistorySeriesRequest, IReadOnlyList<HistorySeriesRow>>? SeriesQuery { get; set; }

    public Func<HistoryCommandFilter, IReadOnlyList<HistoryCommandRow>>? CommandQuery { get; set; }

    public List<HistoryEventFilter> EventFilters { get; } = [];

    public List<HistoryAlarmFilter> AlarmFilters { get; } = [];

    public List<HistoryCommandFilter> CommandFilters { get; } = [];

    public List<HistorySeriesRequest> SeriesRequests { get; } = [];

    public List<HistoryCountRequest> CountRequests { get; } = [];

    public Task EnsureSchemaAsync(DateTimeOffset now, CancellationToken ct)
    {
        SchemaCalls++;
        return Task.CompletedTask;
    }

    public Task<int> WriteEventsAsync(IReadOnlyList<HistoryEventRow> rows, CancellationToken ct) => Write(() => EventWrites.Add(rows), rows.Count);

    public Task<int> WriteAlarmsAsync(IReadOnlyList<HistoryAlarmRow> alarms, IReadOnlyList<HistoryAlarmTimelineRow> timeline, CancellationToken ct) =>
        Write(() => AlarmWrites.Add((alarms, timeline)), alarms.Count + timeline.Count);

    public Task<int> WriteCommandsAsync(IReadOnlyList<HistoryCommandRow> rows, CancellationToken ct) => Write(() => CommandWrites.Add(rows), rows.Count);

    public Task<int> WritePropertyChangesAsync(IReadOnlyList<HistoryPropertyRow> rows, CancellationToken ct) => Write(() => PropertyWrites.Add(rows), rows.Count);

    public Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetCommandTimesAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        CommandTimeLookups.Add(ids);
        return Task.FromResult<IReadOnlyDictionary<Guid, DateTimeOffset>>(CommandTimes.Where(p => ids.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
    }

    public Task<IReadOnlyList<HistoryPropertyRow>> GetLastPropertyRowsAsync(IReadOnlyList<(Guid DeviceId, string Path)> keys, CancellationToken ct)
    {
        LastRowLookups.Add(keys);
        return Task.FromResult<IReadOnlyList<HistoryPropertyRow>>([.. LastRows.Where(r => keys.Contains((r.DeviceId, r.Path)))]);
    }

    public Task<IReadOnlyList<HistoryPolicyOverrideRow>> GetPolicyOverridesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HistoryPolicyOverrideRow>>([.. Overrides]);

    public Task<IReadOnlyList<HistoryEventRow>> QueryEventsAsync(HistoryEventFilter filter, int limit, TimeSpan timeout, CancellationToken ct)
    {
        EventFilters.Add(filter);
        EventTimeouts.Add(timeout);
        return Task.FromResult(EventQuery?.Invoke(filter, limit) ?? []);
    }

    public Task<IReadOnlyList<HistoryAlarmRow>> QueryAlarmsAsync(HistoryAlarmFilter filter, int limit, TimeSpan timeout, CancellationToken ct)
    {
        AlarmFilters.Add(filter);
        return Task.FromResult<IReadOnlyList<HistoryAlarmRow>>([]);
    }

    public Task<IReadOnlyList<HistoryAlarmTimelineRow>> GetAlarmTimelineAsync(Guid alarmId, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HistoryAlarmTimelineRow>>([]);

    public Task<IReadOnlyList<HistoryCommandRow>> QueryCommandsAsync(HistoryCommandFilter filter, int limit, TimeSpan timeout, CancellationToken ct)
    {
        CommandFilters.Add(filter);
        return Task.FromResult(CommandQuery?.Invoke(filter) ?? []);
    }

    public Task<IReadOnlyList<HistorySeriesRow>> QuerySeriesAsync(HistorySeriesRequest request, TimeSpan timeout, CancellationToken ct)
    {
        SeriesRequests.Add(request);
        return Task.FromResult(SeriesQuery?.Invoke(request) ?? []);
    }

    public List<HistoryAlarmStatsRequest> AlarmStatsRequests { get; } = [];

    public List<HistoryGapChange> GapWrites { get; } = [];

    /// <summary>The gaps that last.</summary>
    public List<HistoryGap> OpenGaps { get; } = [];

    /// <summary>The place in the log the gaps are made up to; another node may set it.</summary>
    public HistoryLogPosition GapPosition { get; set; }

    public Dictionary<Guid, Guid?> Homes { get; } = [];

    public List<(HistoryHome Home, DateTimeOffset At)> HomeWrites { get; } = [];

    public List<(DateTimeOffset Until, DateTimeOffset Now)> Recorded { get; } = [];

    public List<(DateTimeOffset RunningSince, DateTimeOffset? LastBefore)> Resumed { get; } = [];

    public Task<HistoryKnown> QueryKnownAsync(HistoryKnownRequest request, TimeSpan timeout, CancellationToken ct) => throw new NotSupportedException();

    public Task<HistoryGapState> BeginGapsAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(new HistoryGapState([.. OpenGaps], GapPosition));

    public async Task<IReadOnlyList<HistoryGap>?> WriteGapsAsync(HistoryGapChange change, CancellationToken ct)
    {
        if (change.Expected != GapPosition)
        {
            return null;
        }

        await Write(() => GapWrites.Add(change), 0);
        OpenGaps.RemoveAll(g => change.Ends.Any(e => (e.EntityId, e.Path) == (g.EntityId, g.Path)));
        OpenGaps.AddRange(change.Gaps.Where(g => g.Ended is null));
        GapPosition = change.Position;
        return [.. change.Gaps.Where(g => g.Ended is null)];
    }

    public Task<IReadOnlyDictionary<Guid, Guid?>> GetHomesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<Guid, Guid?>>(Homes);

    public Task WriteHomesAsync(IReadOnlyList<HistoryHome> homes, DateTimeOffset at, CancellationToken ct) => Write(
        () =>
        {
            foreach (var home in homes)
            {
                HomeWrites.Add((home, at));
                Homes[home.DeviceId] = home.Home;
            }
        },
        0);

    public Task ResumedAsync(DateTimeOffset runningSince, DateTimeOffset? lastBefore, TimeSpan tolerance, CancellationToken ct) => Write(() => Resumed.Add((runningSince, lastBefore)), 0);

    public Task RecordedAsync(DateTimeOffset until, DateTimeOffset now, CancellationToken ct) => Write(() => Recorded.Add((until, now)), 0);

    public Task<IReadOnlyList<HistoryAlarmStatsRow>> AlarmStatsAsync(HistoryAlarmStatsRequest request, TimeSpan timeout, CancellationToken ct)
    {
        AlarmStatsRequests.Add(request);
        return Task.FromResult<IReadOnlyList<HistoryAlarmStatsRow>>([]);
    }

    public Task<IReadOnlyList<HistoryEventStatsRow>> EventStatsAsync(HistoryEventStatsRequest request, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HistoryEventStatsRow>>([]);

    public Task<IReadOnlyList<HistoryBucketRow>> CountAsync(HistoryCountRequest request, TimeSpan timeout, CancellationToken ct)
    {
        CountRequests.Add(request);
        return Task.FromResult<IReadOnlyList<HistoryBucketRow>>([]);
    }

    public Dictionary<string, int> RetentionOverrides { get; } = [];

    public List<IReadOnlyDictionary<string, TimeSpan>> RetentionCalls { get; } = [];

    public List<HistoryArchiveUse> ArchiveUses { get; } = [];

    public Func<IReadOnlyDictionary<string, TimeSpan>, DateTimeOffset, HistoryRetentionResult>? RetentionResult { get; set; }

    public int CompressionCalls { get; private set; }

    public int AggregatesSchemaCalls { get; private set; }

    public List<DateTimeOffset> AggregateRefreshCalls { get; } = [];

    public Func<DateTimeOffset, IReadOnlyDictionary<string, long>>? AggregateRefreshResult { get; set; }

    public Dictionary<string, long> TableSizes { get; } = [];

    public Task<IReadOnlyDictionary<string, int>> GetRetentionOverridesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>(RetentionOverrides, StringComparer.Ordinal));

    public Task<HistoryRetentionResult> ApplyRetentionAsync(IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, HistoryArchiveUse archive, CancellationToken ct)
    {
        ArchiveUses.Add(archive);
        RetentionCalls.Add(retentionByTable);
        return Task.FromResult(RetentionResult?.Invoke(retentionByTable, now) ?? new HistoryRetentionResult(new Dictionary<string, int>(StringComparer.Ordinal)));
    }

    public IReadOnlyList<HistoryJob>? PolicyJobs { get; set; }

    public Exception? PolicyJobsError { get; set; }

    public Task<IReadOnlyList<HistoryJob>?> GetPolicyJobsAsync(CancellationToken ct) =>
        PolicyJobsError is null ? Task.FromResult(PolicyJobs) : Task.FromException<IReadOnlyList<HistoryJob>?>(PolicyJobsError);

    public Task ApplyCompressionAsync(CancellationToken ct)
    {
        CompressionCalls++;
        return Task.CompletedTask;
    }

    public Task EnsureAggregatesSchemaAsync(CancellationToken ct)
    {
        AggregatesSchemaCalls++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, long>> RefreshAggregatesAsync(DateTimeOffset now, CancellationToken ct)
    {
        AggregateRefreshCalls.Add(now);
        return Task.FromResult(AggregateRefreshResult?.Invoke(now) ?? new Dictionary<string, long>(StringComparer.Ordinal));
    }

    public Task<IReadOnlyDictionary<string, long>> GetTableSizesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>(TableSizes, StringComparer.Ordinal));

    /// <summary>When set, writes wait for it (a slow database).</summary>
    public Task? Gate { get; set; }

    private async Task<int> Write(Action record, int rows)
    {
        lock (_gate)
        {
            WriteAttempts++;
            OnAttempt?.Invoke();
        }

        if (Gate is { } gate)
        {
            await gate.ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (_failures > 0)
            {
                _failures--;
                throw new InvalidOperationException("the database is down");
            }

            record();
            return rows;
        }
    }
}
