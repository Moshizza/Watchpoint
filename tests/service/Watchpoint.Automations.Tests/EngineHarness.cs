using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Automations.Internal.Live;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Trial;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Logging;

namespace Watchpoint.Automations.Tests;

/// <summary>The three streams the engine uses, in memory: every node of a test shares them.</summary>
internal sealed class FakeLog(TimeProvider time) : IEventLogWriter, IEventLogReader, ILogConsumerFactory, IEventLogIdentity
{
    private readonly Lock _gate = new();
    private readonly Dictionary<LogStream, List<LogRecord>> _streams = Enum.GetValues<LogStream>().ToDictionary(s => s, _ => new List<LogRecord>());
    private readonly Dictionary<LogStream, (int Generation, DateTimeOffset? At)> _replaced = [];
    private readonly Dictionary<LogStream, long> _last = Enum.GetValues<LogStream>().ToDictionary(s => s, _ => 0L);

    public bool Down { get; set; }

    /// <summary>Gets or sets what happens when a record is in the log and its writer does not know it yet.</summary>
    public Action<LogEnvelope>? Written { get; set; }

    public IReadOnlyList<LogReplacement> Unacknowledged => [];

    public List<LogRecord> Of(LogStream stream)
    {
        lock (_gate)
        {
            return [.. _streams[stream]];
        }
    }

    public List<string> Kinds() => [.. Of(LogStream.Aut).Select(r => r.Envelope.Kind["automation.".Length..]).Where(k => k != "requestsRead")];

    public long Append(LogStream stream, LogEnvelope record)
    {
        if (Down)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable("test"));
        }

        record.Validate(stream).IsSuccess.ShouldBeTrue();
        lock (_gate)
        {
            if (_streams[stream].Find(r => r.Envelope.Id == record.Id) is { } known)
            {
                return known.Sequence;
            }

            _streams[stream].Add(new LogRecord(++_last[stream], record));
            return _last[stream];
        }
    }

    /// <summary>Retention: the records are gone, their numbers are not used again.</summary>
    public void DropAll(LogStream stream)
    {
        lock (_gate)
        {
            _streams[stream].Clear();
        }
    }

    /// <summary>Another stream takes the place of this one, with the first records of the old one, as from a backup.</summary>
    public void Replace(LogStream stream, int keep)
    {
        lock (_gate)
        {
            _streams[stream] = [.. _streams[stream].Take(keep)];
            _last[stream] = _streams[stream].Count;
            _replaced[stream] = (Generation(stream) + 1, time.GetUtcNow());
        }
    }

    public ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct) => new([.. records.Select(r => Append(LogStream.Log, r))]);

    public ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct)
    {
        var sequence = Append(stream, record);
        Written?.Invoke(record);
        return new(sequence);
    }

    public async IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        foreach (var record in Of(stream).Where(r => r.Sequence >= fromSequence))
        {
            yield return record;
        }
    }

    public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => new(_last[LogStream.Log]);

    public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct) => new(new LogStreamEnd(1, _last[stream]));

    public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();

    public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var next = fromSequence ?? (_last[stream] + 1);
        yield return new LogFollowerBatch([], next - 1);
        while (true)
        {
            var end = _last[stream];
            if (next <= end)
            {
                yield return new LogFollowerBatch([.. Of(stream).Where(r => r.Sequence >= next && r.Sequence <= end && kindFilter.Contains(r.Envelope.Kind))], end);
                next = end + 1;
            }

            await Task.Delay(pollInterval, time, ct);
        }
    }

    public Task StartWatchingAsync(CancellationToken ct) => Task.CompletedTask;

    public Task StopWatchingAsync() => Task.CompletedTask;

    public int Generation(LogStream stream) => _replaced.GetValueOrDefault(stream).Generation;

    public long? Stream(LogStream stream) => Generation(stream);

    public long ResumeFrom(LogStream stream) => 1;

    public DateTimeOffset? ReplacedAt(LogStream stream) => _replaced.GetValueOrDefault(stream).At;

    public ValueTask<int> CheckAsync(LogStream stream, LogAnchor? seen, CancellationToken ct) => new(Generation(stream));

    public Task<bool> AcknowledgeAsync(string stream, int generation, string by, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>What the tests ask of a run whose steps follow each other.</summary>
internal static class RunViews
{
    extension(RunState run)
    {
        /// <summary>The step the flow of the automation is at.</summary>
        public string? Next => run.Strands[string.Empty].Next;

        /// <summary>What it sent.</summary>
        public SentCommand? Sent => run.Strands[string.Empty].Sent;
    }
}

/// <summary>Maintenance that pauses automations at the places of the list; <see langword="null"/>: the whole site.</summary>
internal sealed class FakeMaintenance : IAutomationMaintenance
{
    public HashSet<LocationId?> Paused { get; } = [];

    public event Action? Changed;

    /// <summary>What happened to the periods.</summary>
    public List<MaintenanceHappened> Happened { get; } = [];

    public bool Pauses(LocationId? place) => Paused.Contains(null) || (place is not null && Paused.Contains(place));

    public Task<IReadOnlyList<MaintenanceHappened>> RecentAsync(DateTimeOffset since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MaintenanceHappened>>([.. Happened.Where(h => h.At >= since)]);

    /// <summary>A period starts or ends.</summary>
    public void Happens(MaintenanceHappened what)
    {
        Happened.Add(what);
        Changed?.Invoke();
    }
}

/// <summary>Alarms and messages, as the modules behind them take requests: the same one again has the same answer and does nothing.</summary>
internal sealed class FakeEffects : IAutomationEffects
{
    private readonly HashSet<Guid> _done = [];

    /// <summary>What was done, without repeats.</summary>
    public List<object> Done { get; } = [];

    /// <summary>The ids of all requests.</summary>
    public List<Guid> Asked { get; } = [];

    /// <summary>Gets or sets why a request is refused, if it is.</summary>
    public Func<object, Error?> Refuses { get; set; } = _ => null;

    /// <summary>Gets or sets a value indicating whether what is asked is done and the answer lost.</summary>
    public bool LosesAnswers { get; set; }

    public Task<Result<AlarmId>> RaiseAsync(AlarmToRaise alarm, CancellationToken ct) => Task.FromResult(Do(alarm.Id.Value, alarm) is { } error ? Result.Failure<AlarmId>(error) : alarm.CountedIn ?? alarm.Id);

    public Task<Result> ChangeAsync(AlarmToChange change, CancellationToken ct) => Task.FromResult(Do(change.Request, change) is { } error ? Result.Failure(error) : Result.Success());

    public Task<Result> SendAsync(MessageToSend message, CancellationToken ct) => Task.FromResult(Do(message.Id, message) is { } error ? Result.Failure(error) : Result.Success());

    /// <summary>Gets or sets what a camera waits for before it answers.</summary>
    public Task Answers { get; set; } = Task.CompletedTask;

    /// <summary>Gets or sets a value indicating whether a camera never answers.</summary>
    public bool Hangs { get; set; }

    public async Task<Result<FileId>> TakePictureAsync(PictureToTake picture, CancellationToken ct)
    {
        var refusal = Do(Guid.NewGuid(), picture);
        if (Hangs)
        {
            await new TaskCompletionSource().Task.WaitAsync(ct);
        }

        await Answers.WaitAsync(ct);

        return refusal is { } error ? Result.Failure<FileId>(error) : FileId.New();
    }

    public Task<Result> SetBookmarkAsync(BookmarkToSet bookmark, CancellationToken ct) => Task.FromResult(Do(Guid.NewGuid(), bookmark) is { } error ? Result.Failure(error) : Result.Success());

    private Error? Do(Guid id, object what)
    {
        lock (_done)
        {
            Asked.Add(id);
            if (Refuses(what) is { } refusal)
            {
                return refusal;
            }

            if (_done.Add(id))
            {
                Done.Add(what);
            }

            return LosesAnswers ? PipelineErrors.OperationNotConfirmed() : null;
        }
    }
}

/// <summary>Who is signed in.</summary>
internal sealed class FakeSessions : ISessionRegistry
{
    public List<Session> Open { get; } = [];

    /// <summary>Somebody signs in.</summary>
    public void SignIn(UserId user, Guid? workstation = null, SessionSide side = SessionSide.Operation) => Open.Add(new Session(SessionId.New(), user, ClientKind.Desktop, "client",
        workstation?.ToString("D"), null, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue, null, null, workstation is not null, side));

    public IReadOnlyList<Session> ListActive(SessionQuery query) => [.. Open];

    public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

    public bool IsRevoked(SessionId id) => false;

    public void Touch(SessionId id) => throw new NotSupportedException();
}

/// <summary>User groups that exist for their members only.</summary>
internal sealed class FakeGroups : IUserGroupService
{
    public Dictionary<Guid, List<UserId>> Members { get; } = [];

    public Result<UserGroup> Get(UserGroupId id) => Members.TryGetValue(id.Value, out var members)
        ? new UserGroup(id, LocalizedName.Of("group"), null, members, [], 1)
        : Error.NotFound("rights.group.not_found");

    public IReadOnlyList<UserGroup> List() => throw new NotSupportedException();

    public Task<Result<UserGroup>> CreateAsync(LocalizedName name, string? description, IReadOnlyList<UserId> members, IReadOnlyList<UserId> managers, UserId actor, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result<UserGroup>> UpdateAsync(UserGroupId id, UserGroupUpdate update, long expectedVersion, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserGroupId id, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<UserId>>> BulkAsync(UserGroupId id, GroupBulkAction action, DateTimeOffset? parameter, UserId actor, CancellationToken ct) =>
        throw new NotSupportedException();
}

/// <summary>The stored snapshot, kept as text as the database does.</summary>
internal sealed class FakeSnapshots : IEngineSnapshotStore
{
    public string? Stored { get; set; }

    public Task<EngineSnapshot?> LoadAsync(CancellationToken ct) =>
        Task.FromResult(EngineSnapshotStore.Read(Stored));

    public Task SaveAsync(EngineSnapshot snapshot, CancellationToken ct)
    {
        Stored = JsonSerializer.Serialize(snapshot, AutomationRecords.Info<EngineSnapshot>());
        return Task.CompletedTask;
    }
}

/// <summary>The tables of the runs, in memory.</summary>
internal sealed class FakeHistory : IRunHistoryStore
{
    private readonly Lock _gate = new();

    public Dictionary<Guid, RunRow> Runs { get; } = [];

    public Dictionary<(Guid, int), RunStepRow> Steps { get; } = [];

    public (int Generation, long Position) Position { get; set; }

    public bool Down { get; set; }

    public Task<(int Generation, long Position)> PositionAsync(CancellationToken ct) => Task.FromResult(Position);

    public Task<bool> ApplyAsync((int Generation, long Position) from, (int Generation, long Position) to, IReadOnlyCollection<Guid> rows, Func<AutomationId, string> nameOf, Action<RunFold> change,
        CancellationToken ct)
    {
        lock (_gate)
        {
            if (Down)
            {
                throw new InvalidOperationException("the database is away");
            }

            if (from != Position)
            {
                return Task.FromResult(false);
            }

            // Only the rows asked for, as the database gives them.
            var fold = new RunFold(rows.Select(Runs.GetValueOrDefault).OfType<RunRow>(), Steps.Values.Where(s => rows.Contains(s.RunId)), nameOf);
            change(fold);
            fold.NewRuns.ForEach(r => Runs.Add(r.Id, r));
            fold.NewSteps.ForEach(s => Steps.Add((s.RunId, s.Number), s));
            Position = to;
            return Task.FromResult(true);
        }
    }

    public Task<Result<Page<RunRow>>> QueryAsync(RunQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<(RunRow Run, IReadOnlyList<RunStepRow> Steps)?> FindAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<(RunRow, IReadOnlyList<RunStepRow>)?>(Runs.TryGetValue(id, out var run) ? (run, [.. Steps.Values.Where(s => s.RunId == id).OrderBy(s => s.Number)]) : null);
        }
    }

    public Task<IReadOnlyList<Guid>> UnfinishedAsync(DateTimeOffset before, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Guid>>([.. Runs.Values.Where(r => r.FinishedAt is null && r.RequestedAt < before).Select(r => r.Id)]);
        }
    }

    public Task EndAsync(IReadOnlyCollection<Guid> runs, string error, DateTimeOffset at, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var run in runs)
            {
                (Runs[run].FinishedAt, Runs[run].Error, Runs[run].Status) = (at, error, RunStage.Failed);
            }

            return Task.CompletedTask;
        }
    }

    public Task<int> DeleteAsync(DateTimeOffset before, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(Runs.Values.Where(r => r.FinishedAt < before).ToList().Count(r => Runs.Remove(r.Id)));
        }
    }

    /// <summary>The runs as short lines, the oldest first.</summary>
    public List<string> Lines()
    {
        lock (_gate)
        {
            return [.. Runs.Values.OrderBy(r => r.RequestedAt).ThenBy(r => r.Id).Select(r => $"{r.Status}{(r.Error is null ? string.Empty : " " + r.Error)}{(r.Count == 1 ? string.Empty : $" x{r.Count}")}")];
        }
    }
}

/// <summary>Secrets by their owner.</summary>
internal sealed class FakeVault : ISecretVault
{
    public Dictionary<SecretId, (SecretOwner Owner, byte[] Value, int Version)> Secrets { get; } = [];

    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var id = SecretId.New();
        Secrets[id] = (owner, value.ToArray(), 1);
        return Task.FromResult<Result<SecretId>>(id);
    }

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        Secrets[id] = (caller, value.ToArray(), Secrets[id].Version + 1);
        return Task.FromResult(Result.Success());
    }

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) =>
        Task.FromResult(Secrets.TryGetValue(id, out var s) && s.Owner == caller ? (Result<SecretValue>)SecretValue.Copy(s.Value) : Error.NotFound("secrets.not_found"));

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct) => Task.FromResult(Secrets.Remove(id) ? Result.Success() : Result.Failure(Error.NotFound("secrets.not_found")));

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) => Task.FromResult<IReadOnlyList<SecretMetadata>>([.. Secrets.Where(s => s.Value.Owner == owner)
        .Select(s => new SecretMetadata(s.Key, "hook", SecretKind.Token, s.Value.Owner, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, s.Value.Version))]);

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>Proofs that work once.</summary>
internal sealed class FakeProofs : IStepUpProofs
{
    public HashSet<string> Fresh { get; } = [];

    public Result Consume(string? token, SessionId session, DateTimeOffset now) => token is null ? IdentityErrors.StepUpRequired()
        : Fresh.Remove(token) ? Result.Success()
        : IdentityErrors.StepUpInvalid();
}

/// <summary>The audit trail, kept.</summary>
internal sealed class FakeAudit : IAuditSink
{
    public List<AuditRecord> Records { get; } = [];

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        lock (Records)
        {
            Records.Add(record);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>The names of the users of a harness.</summary>
internal sealed class FakeNames(IUserDirectory users) : IUserNames
{
    public string? NameOf(UserId? id) => id is { } known && users.Get(known).TryGetValue(out var user, out _) ? user.DisplayName : null;
}

/// <summary>The log and the clock of one node.</summary>
internal sealed record NodeLog(IEventLogWriter Writer, IEventLogReader Reader, ILogConsumerFactory Consumers, IEventLogIdentity Identity, ILogRecordTypeRegistry Records, TimeProvider Time);

/// <summary>A node that can run the automations of a <see cref="Harness"/>.</summary>
internal sealed class EngineNode : IAutomationReports, IAsyncDisposable
{
    private readonly LoggerFactory _loggers;
    private readonly AutomationMetrics _metrics;
    private readonly AutomationCatalog _catalog;
    private readonly AutomationEngine _engine;
    private CancellationTokenSource? _lease;
    private readonly TimeProvider _time;
    private readonly RunHistoryWriter _history;
    private Task _writing = Task.CompletedTask;
    private Task _running = Task.CompletedTask;
    private Task _following = Task.CompletedTask;

    private EngineNode(EngineSite site, AutomationsOptions? options, NodeLog? own = null)
    {
        var h = site.Harness;
        var log = own ?? new NodeLog(site.Log, site.Log, site.Log, site.Log, h.Records, h.Time);
        _time = log.Time;
        _loggers = new LoggerFactory([Logs]);
        _metrics = new AutomationMetrics(Store);

        // Its own, as on another machine: what the first node had in memory is not there.
        _catalog = new AutomationCatalog(h.Store, h.Compiler, _loggers.CreateLogger<AutomationCatalog>());
        Journal = new RunJournal(Store, log.Writer, log.Reader, log.Records, log.Identity, site.Snapshots, _time, _loggers.CreateLogger<RunJournal>());
        _engine = new AutomationEngine(Store, Journal, _catalog, h.Store, h.Identities, () => h.Commands, log.Consumers, log.Reader, log.Records, log.Identity, h.Calendars, new SiteZone(h.Registry), h.Devices,
            options ?? new AutomationsOptions(), site.Maintenance, _metrics, this, () => site.Effects, new CameraSteps(site.Cameras, site.SignedIn, () => site.Effects, Store, Journal, _time), _time, _loggers.CreateLogger<AutomationEngine>());
        _history = new RunHistoryWriter(site.History, Store, _catalog, log.Consumers, log.Identity, log.Records, options ?? new AutomationsOptions(), _time, _loggers.CreateLogger<RunHistoryWriter>());
        Control = new AutomationControl(_catalog, Store, Journal, site.History, h.Identities, site.Proofs, h.Rights, new FakeNames(h.Users), _time, site.Audit);
        Panels = new ScreenPanels(Store, site.Cameras, site.Groups, _time);
        Questions = new OperatorQuestions(Store, Journal, Control, h.Rights, site.Groups, new FakeNames(h.Users), _time);
    }

    public static async Task<EngineNode> CreateAsync(EngineSite site, AutomationsOptions? options = null, NodeLog? log = null)
    {
        var node = new EngineNode(site, options, log);
        await node.ReloadAsync();
        return node;
    }

    /// <summary>The times of the automations, for the time triggers of this node.</summary>
    public ScheduleTriggers Schedules(IAutomationTimes times, IActiveCalendars calendars, FakeRegistry registry) =>
        new(times, _catalog, Store, Journal, calendars, new SiteZone(registry), _loggers.CreateLogger<ScheduleTriggers>());

    /// <summary>The webhooks of this node.</summary>
    public AutomationHooks Hooks(EngineSite site) => new(_catalog, Store, Journal, site.History, Control, site.Vault, site.Proofs, new FakeNames(site.Harness.Users), _time,
        _loggers.CreateLogger<AutomationHooks>(), site.Audit);

    /// <summary>The dry runs of this node.</summary>
    public DryRuns DryRuns(EngineSite site)
    {
        var h = site.Harness;
        return new(_catalog, h.Compiler, h.Identities, h.Site, h.Calendars, Control, new FakeNames(h.Users), site.SignedIn,
            new DryRun(h.Site, h.Devices, new SiteZone(h.Registry), h.Calendars, h.Rights, h.Expressions, site.Cameras, _time), _time);
    }

    /// <summary>What open screens follow on this node.</summary>
    public RunsTopic RunsTopic() => new(Store, _catalog, Control);

    public TasksTopic TasksTopic() => new(Store, Questions);

    public ScreenPopups ScreenPopups() => new(Store, Panels, _time);

    /// <summary>The starts for other modules, on this node.</summary>
    public AutomationStarts Starts(EngineSite site) => new(_catalog, Store, Journal, site.Harness.Identities, _time, _loggers.CreateLogger<AutomationStarts>(), site.Audit);

    /// <summary>The starts by events of scripts, while this node has the lease.</summary>
    public ScriptEventTriggers ScriptStarts(EngineSite site) => new(_catalog, Store, Journal, site.Log, site.Log, site.Harness.Records, site.Log, site.Harness.Identities, site.Harness.Calendars,
        new SiteZone(site.Harness.Registry), _time, _loggers.CreateLogger<ScriptEventTriggers>());

    /// <summary>The starts by maintenance, while this node has the lease.</summary>
    public MaintenanceTriggers MaintenanceStarts(EngineSite site) => new(site.Maintenance, _catalog, Store, Journal, site.Harness.Registry, _time);

    /// <summary>The service of this node, for a lease of a real cluster.</summary>
    public AutomationService Service(ILeaseGate gate) => new(Journal, _engine, gate, _time, _loggers.CreateLogger<AutomationService>());

    public LogCollector Logs { get; } = new();

    public RunStore Store { get; } = new();

    public RunJournal Journal { get; }

    public AutomationControl Control { get; }

    public OperatorQuestions Questions { get; }

    public ScreenPanels Panels { get; }

    public Task TidyAsync() => _history.TidyAsync(Harness.Ct);

    public List<(int Runs, IReadOnlyList<string> Names)> Interrupted { get; } = [];

    public List<(string Automation, AutomationRunId Run, int Steps, string Place, TimeSpan Stood)> NotResumed { get; } = [];

    public ValueTask RunNotResumedAsync(string automation, AutomationRunId run, int steps, string place, TimeSpan stood, CancellationToken ct)
    {
        NotResumed.Add((automation, run, steps, place, stood));
        return ValueTask.CompletedTask;
    }

    /// <summary>What the node learns of a publish.</summary>
    public Task ReloadAsync() => _catalog.LoadAsync(Harness.Ct);

    public void TakeLease()
    {
        _lease = new CancellationTokenSource();
        _running = Task.Run(() => _engine.RunAsync(_lease.Token));
        _following = Task.Run(() => FollowAsync(_lease.Token));
    }

    /// <summary>Takes the lease with all that goes with it.</summary>
    public void WriteHistoryWithLease()
    {
        TakeLease();
        WriteHistory();
    }

    /// <summary>Copies the runs into the tables while the node has the lease.</summary>
    public void WriteHistory() => _writing = Task.Run(() => _history.RunAsync(_lease!.Token));

    /// <summary>The node dies: nothing more is written.</summary>
    public Task<Exception?> StopAsync()
    {
        // Like the host: when this returns, the engine knows that it stops.
        _lease!.Cancel();
        return StoppedAsync();
    }

    private async Task<Exception?> StoppedAsync()
    {
        await Task.WhenAll(_following, _writing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await _running;
            return null;
        }
        catch (Exception ex)
        {
            return ex is OperationCanceledException ? null : ex;
        }
    }

    /// <summary>Every node reads what others write, as <see cref="AutomationService"/> does.</summary>
    private async Task FollowAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), _time, ct);
            await Journal.CatchUpAsync(ct);
        }
    }

    /// <summary>What ended the engine by itself.</summary>
    public Task Running => _running;

    public ValueTask RunsInterruptedAsync(int runs, IReadOnlyList<string> automations, CancellationToken ct)
    {
        Interrupted.Add((runs, automations));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_lease is not null)
        {
            await StopAsync();
        }

        Journal.Dispose();
        _catalog.Dispose();
        _metrics.Dispose();
        _loggers.Dispose();
    }
}

/// <summary>A site whose automations run: the log, the command service and the clock.</summary>
internal sealed class EngineSite : IDisposable
{
    private static readonly TimeSpan _small = TimeSpan.FromMilliseconds(20);
    private readonly CommandRecordCodec _codec;
    private readonly Dictionary<string, CommandAccepted> _byKey = [];

    public EngineSite()
    {
        Log = new FakeLog(Harness.Time);
        _codec = new CommandRecordCodec(Harness.Records);
        Cameras = new CameraFinder(Harness.Site, Harness.Rights, Harness.Time);
        SignedIn = new SignedIn(Sessions, Groups);
        Harness.Commands.OnRequest = r => Task.FromResult(Take(r));
    }

    public Harness Harness { get; } = new();

    public FakeLog Log { get; }

    public FakeSnapshots Snapshots { get; } = new();

    public FakeHistory History { get; } = new();

    public FakeProofs Proofs { get; } = new();

    public FakeVault Vault { get; } = new();

    public FakeAudit Audit { get; } = new();

    public FakeMaintenance Maintenance { get; } = new();

    public FakeEffects Effects { get; } = new();

    public FakeGroups Groups { get; } = new();

    public FakeSessions Sessions { get; } = new();

    public CameraFinder Cameras { get; }

    /// <summary>Who is signed in.</summary>
    public SignedIn SignedIn { get; }

    /// <summary>Gets or sets what the devices do with a command; <see langword="null"/>: they do not answer.</summary>
    public string? Answer { get; set; } = CommandRecordKinds.Succeeded;

    /// <summary>The devices that never answer.</summary>
    public HashSet<DeviceId> Silent { get; } = [];

    /// <summary>The commands the service took, without repeats.</summary>
    public List<CommandRequest> Taken { get; } = [];

    /// <summary>Takes a request as the command service does: the same key gives the same command.</summary>
    public Result<CommandAccepted> Take(CommandRequest request)
    {
        lock (_byKey)
        {
            if (_byKey.TryGetValue(request.ClientCommandId!, out var known))
            {
                return known;
            }

            Taken.Add(request);
            var id = CommandId.New();
            List<DeviceId> targets = request.Target is CommandTargetSpec.Device one ? [one.Id] : [Harness.DoorA1, Harness.DoorA2];
            var group = request.Target is not CommandTargetSpec.Device;
            if (group)
            {
                var now = Harness.Time.GetUtcNow();
                Log.Append(LogStream.Sys, new LogEnvelope(Guid.CreateVersion7(now), CommandGroupRecordKinds.Requested, now, null, 0, null, null, RecordOrigin.System, RecordCorrelation.None,
                    Harness.Records.SerializeBody(CommandGroupRecordKinds.Requested,
                        new CommandGroupRequestedBody(id, request.Path, request.Arguments, request.Issuer, targets.Count, targets, null, request.ClientCommandId))));
            }

            foreach (var target in targets)
            {
                var command = new Command
                {
                    Id = group ? CommandId.New() : id,
                    ClientCommandId = group ? null : request.ClientCommandId,
                    GroupId = group ? id : null,
                    Target = target,
                    Path = request.Path,
                    Arguments = new Dictionary<string, WpValue>(),
                    Issuer = request.Issuer,
                    EffectiveRisk = Model.Contracts.Risk.Normal,
                    Priority = CommandPriority.Normal,
                    Timeout = TimeSpan.FromSeconds(10),
                    ExpiresAt = Harness.Time.GetUtcNow().AddMinutes(5),
                    State = CommandState.Requested,
                    RequestedAt = Harness.Time.GetUtcNow(),
                    Correlation = request.Correlation!,
                };
                Harness.Commands.Known[command.Id] = command;
                Log.Append(LogStream.Log, _codec.Envelope(CommandRecordKinds.Requested, command, command, command.RequestedAt));
                if (Answer is { } kind && !Silent.Contains(target))
                {
                    Ends(command, kind);
                }
            }

            return _byKey[request.ClientCommandId!] = new CommandAccepted(id, group, CommandState.Queued, targets.Count);
        }
    }

    /// <summary>The devices answer after all.</summary>
    public void AnswerAll(string kind)
    {
        foreach (var command in Harness.Commands.Known.Values)
        {
            Ends(command, kind);
        }
    }

    private void Ends(Command command, string kind) => Log.Append(LogStream.Log, kind == CommandRecordKinds.Succeeded
        ? _codec.Envelope(kind, command, new CommandSucceededBody(command.Id, 5), Harness.Time.GetUtcNow())
        : _codec.Envelope(kind, command, new CommandIdBody(command.Id), Harness.Time.GetUtcNow()));

    /// <summary>An automation with one command and one to a single door after it, both short to read in a log.</summary>
    public Task<AutomationId> PublishAsync(Action<JsonObject>? change = null, string key = "doors", AutomationId? replaces = null)
    {
        var document = JsonNode.Parse($$$"""
            {
              "key": "auto-{{{key}}}", "name": { "default": "{{{key}}}" }, "identity": "{{{Harness.Robot.Value}}}",
              "trigger": { "kind": "event", "events": ["doorPosition.forced"], "scope": { "types": ["ac.door"] } },
              "concurrency": { "policy": "parallel" },
              "nodes": [
                { "id": "all", "type": "command", "target": { "selector": { "types": ["ac.door"], "locationsSubtree": ["{{{Harness.BuildingA.Value}}}"] } },
                  "command": "doorMode.setMode", "arguments": { "mode": "unlocked" }, "await": "completed", "timeout": "PT10M" },
                { "id": "one", "type": "command", "target": { "deviceId": "{{trigger.device}}" }, "command": "doorMode.setMode", "arguments": { "mode": "unlocked" },
                  "await": "completed", "timeout": "PT10M" }
              ],
              "edges": [ { "from": "all", "to": "one" } ],
              "limits": { "maxStartAge": "PT15M", "maxStartsPerMinute": 600 }
            }
            """)!.AsObject();
        change?.Invoke(document);
        return Harness.PublishAsync(document, replaces);
    }

    /// <summary>Something asks for a run now.</summary>
    public AutomationRunId Request(AutomationId automation, AutomationRunId? cause = null, DateTimeOffset? at = null, DeviceId? device = null, long? version = null)
    {
        var door = device ?? Harness.DoorA1;
        var now = at ?? Harness.Time.GetUtcNow();
        var run = AutomationRunId.From(Guid.CreateVersion7(now));
        Log.Append(LogStream.Log, new LogEnvelope(run.Value, AutomationRecords.StartRequested, now, null, Partitioning.Of(door), door, null, RecordOrigin.System, new RecordCorrelation(AutomationRun: run),
            Harness.Records.SerializeBody(AutomationRecords.StartRequested, new StartRequestedBody(automation, version ?? Harness.Store.Rows[automation.Value].Version, now,
                new Dictionary<string, WpValue> { ["device"] = WpValue.String(door.Value.ToString()) }, cause))));
        return run;
    }

    /// <summary>The bodies of a kind of record of the runs.</summary>
    public List<T> Bodies<T>(string kind) => [.. Log.Of(LogStream.Aut).Where(r => r.Envelope.Kind == kind).Select(r => r.BodyAs<T>(Harness.Records))];

    public List<string> Skipped() => [.. Bodies<StartSkippedBody>(AutomationRecords.StartSkipped).Select(s => s.Count == 1 ? s.Reason : $"{s.Reason} x{s.Count}")];

    public List<string> Ended() => [.. Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Select(f => f.Error is null ? $"{f.Status}" : $"{f.Status} {f.Error}")];

    /// <summary>
    /// Lets time go by until something holds. The clock goes in small steps, each with a little real time for the engines to react, and the time limits of
    /// <see cref="PublishAsync"/> are long: a machine that stalls for some seconds does not make anything late.
    /// </summary>
    public async Task UntilAsync(Func<bool> holds, string because, TimeSpan? step = null)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!holds())
        {
            TimeProvider.System.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(60), $"{because}; records: {string.Join(", ", Log.Kinds())}");
            await StepAsync(step ?? _small);
        }
    }

    /// <summary>
    /// Lets time go by, in steps of a second unless the test says otherwise: where one engine waits some seconds for another one, they must have the real time to
    /// react in as well.
    /// </summary>
    public async Task PassAsync(TimeSpan time, TimeSpan? step = null)
    {
        for (var end = Harness.Time.GetUtcNow() + time; Harness.Time.GetUtcNow() < end;)
        {
            await StepAsync(step ?? TimeSpan.FromSeconds(1));
        }
    }

    private async Task StepAsync(TimeSpan step)
    {
        Harness.Time.Advance(step);
        await Task.Delay(TimeSpan.FromMilliseconds(3), TimeProvider.System, Harness.Ct);
    }

    public void Dispose() => Harness.Dispose();
}
