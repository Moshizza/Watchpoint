using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Configuration.Internal.Versions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Logging;

namespace Watchpoint.Configuration.Tests;

/// <summary>
/// The publish path (CFG §7–§8) on fakes: the T3.01 harness (drafts, validation, module object types on a fake live
/// source), one fake applier per module that applies entries to that source when the publish completes, an in-memory
/// version store whose transaction holds a real publish lock, and fakes of the WP_CFG sink, the audit and the scheduler.
/// </summary>
internal sealed class PublishHarness : IDisposable
{
    private readonly ILoggerFactory _loggers;

    public PublishHarness(ConfigurationSettings? settings = null, params IConfigurableObjectType[] extra)
    {
        Config = new ConfigHarness(settings, true, extra);
        _loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        foreach (var module in Config.Types.All.Select(t => t.Module).Distinct())
        {
            Appliers[module] = new FakeApplier(module, Config.Source, Calls);
        }

        Orchestrator = new PublishOrchestrator(Config.Stored, Config.Drafts, Config.Types, Appliers.Values, Store, Time,
            _loggers.CreateLogger<PublishOrchestrator>(), Sink, Audit, revisions: Revisions)
        { Node = Node };
        Publisher = NewPublisher(Scheduler);
        Recovery = new PublishRecovery(Config.Stored, Config.Drafts, Store, Orchestrator, Publisher, Config.Approval, Time, _loggers.CreateLogger<PublishRecovery>());
        Versions = new VersionService(Store, Config.Drafts, _loggers.CreateLogger<VersionService>());
    }

    /// <summary>A publisher over the same data with nothing in memory: after a restart, or on another node.</summary>
    public DraftPublisher NewPublisher(IConfigScheduler scheduler) => new(Config.Drafts, Config.Stored, Orchestrator, Config.Types, Config.Authorizer, Config.Approval,
        Store, Time, _loggers.CreateLogger<DraftPublisher>(), scheduler, Audit, new FakeStepUp(), Notices);

    public static Guid Node { get; } = Guid.Parse("0f000000-0000-0000-0000-000000000001");

    public ConfigHarness Config { get; }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));

    public LogCollector Logs { get; } = new();

    /// <summary>Every applier call, in order: (module, method).</summary>
    public List<(string Module, string Call)> Calls { get; } = [];

    public Dictionary<string, FakeApplier> Appliers { get; } = new(StringComparer.Ordinal);

    public FakePublishStore Store { get; } = new();

    public FakeSink Sink { get; } = new();

    public FakeRevisions Revisions { get; } = new();

    public FakeAudit Audit { get; } = new();

    public FakeScheduler Scheduler { get; } = new();

    public FakeNotices Notices { get; } = new();

    public PublishOrchestrator Orchestrator { get; }

    public DraftPublisher Publisher { get; }

    public PublishRecovery Recovery { get; }

    public VersionService Versions { get; }

    public FakeSource Source => Config.Source;

    public static ConfigObjectRef Location(long n) => ConfigHarness.Ref("registry.location", n);

    public static string LocationJson(string name, long? parent = null) =>
        parent is { } p ? $$"""{"name":{"default":"{{name}}"},"kind":"zone","parentId":"{{ConfigHarness.Id(p)}}"}""" : $$"""{"name":{"default":"{{name}}"},"kind":"zone"}""";

    /// <summary>A live location (version <paramref name="version"/>).</summary>
    public void LiveLocation(long n, string name, long version = 1, long? parent = null) =>
        Source.Put("registry.location", ConfigHarness.Id(n), version, LocationJson(name, parent));

    /// <summary>A draft of Alice with the given entries, validated; its current version.</summary>
    public async Task<Draft> DraftAsync(params (string Type, long N, EntryOperation Op, string? Json, long? Base)[] entries)
    {
        var draft = await Config.NewDraftAsync();
        foreach (var (type, n, op, json, @base) in entries)
        {
            draft = await Config.SetAsync(draft, type, n, op, json, @base);
        }

        return draft;
    }

    public async Task<Result<long>> PublishAsync(Draft draft, UserId? actor = null, string? comment = null)
    {
        var changeSet = await Config.Drafts.BuildChangeSetAsync(draft.Id, draft.Owner, CancellationToken.None);
        return changeSet.IsSuccess
            ? await Orchestrator.PublishAsync(changeSet.Value, actor ?? draft.Owner, comment, CancellationToken.None)
            : changeSet.Error;
    }

    public async Task<Draft> ReloadAsync(Draft draft) => (await Config.Repository.GetAsync(draft.Id, CancellationToken.None))!;

    public JsonElement Live(ConfigObjectRef reference) => Source.Documents[reference].Content;

    public void Dispose()
    {
        Orchestrator.Dispose();
        Publisher.Dispose();
        Store.Dispose();
        _loggers.Dispose();
    }
}

/// <summary>
/// A module's applier: prepares the new versions (create 1, update live + 1, delete 0) and applies them to the live
/// source on <c>CompleteApply</c>, as a module swaps its in-memory state after the commit.
/// </summary>
internal sealed class FakeApplier(string module, FakeSource source, List<(string Module, string Call)> calls) : IConfigApplier
{
    private readonly Dictionary<ChangeSetId, IReadOnlyList<AppliedEntry>> _prepared = [];

    public string Module => module;

    /// <summary>Called when the module takes over a publish.</summary>
    public Action? OnComplete { get; set; }

    /// <summary>Refuse the next prepare with this error code.</summary>
    public string? RefuseWith { get; set; }

    /// <summary>The kind of that refusal.</summary>
    public ErrorKind RefuseKind { get; set; } = ErrorKind.Unprocessable;

    /// <summary>Throw in the next complete.</summary>
    public bool FailComplete { get; set; }

    /// <summary>Awaited inside the prepare (to hold the publish lock).</summary>
    public Func<Task>? DuringPrepare { get; set; }

    public List<IReadOnlyList<DraftEntry>> Prepared { get; } = [];

    public List<DbTransaction> Transactions { get; } = [];

    public List<ConfigApplyContext> Contexts { get; } = [];

    public List<IReadOnlyList<ConfigObjectRef>> Reloaded { get; } = [];

    public int Aborted { get; private set; }

    public int Completed { get; private set; }

    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        lock (calls)
        {
            calls.Add((module, "prepare"));
        }

        Prepared.Add(entries);
        Transactions.Add(transaction);
        Contexts.Add(context);
        if (DuringPrepare is { } wait)
        {
            await wait();
        }

        if (RefuseWith is { } code)
        {
            RefuseWith = null;
            return Error.Create(RefuseKind, code);
        }

        var applied = entries.Select(e =>
        {
            var live = source.Documents.GetValueOrDefault(e.Ref);
            var version = e.Operation switch { EntryOperation.Create => 1, EntryOperation.Update => (live?.Version ?? 0) + 1, _ => 0 };
            return new AppliedEntry(e.Ref, e.Operation, version, live?.Content, e.Operation == EntryOperation.Delete ? null : e.Content);
        }).ToList();
        _prepared[context.ChangeSet] = applied;
        return applied;
    }

    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        lock (calls)
        {
            calls.Add((module, "complete"));
        }

        Completed++;
        OnComplete?.Invoke();
        if (FailComplete)
        {
            FailComplete = false;
            throw new InvalidOperationException("planned complete failure");
        }

        Apply(applied);
        return ValueTask.CompletedTask;
    }

    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        Aborted++;
        _prepared.Remove(context.ChangeSet);
        return ValueTask.CompletedTask;
    }

    public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        Reloaded.Add(objects);

        // Self-healing: the committed state is what was prepared.
        foreach (var applied in _prepared.Values)
        {
            Apply([.. applied.Where(a => objects.Contains(a.Ref))]);
        }

        return ValueTask.CompletedTask;
    }

    private void Apply(IReadOnlyList<AppliedEntry> applied)
    {
        foreach (var entry in applied)
        {
            if (entry.Operation == EntryOperation.Delete)
            {
                source.Documents.Remove(entry.Ref);
            }
            else
            {
                source.Documents[entry.Ref] = new ConfigDocument(entry.Ref, entry.NewVersion, entry.After!.Value);
            }
        }
    }
}

/// <summary>Another node that writes the configuration when a test says so.</summary>
internal sealed class FakeRevisions : IConfigurationRevisions
{
    public bool HasOtherNodes => true;

    public IReadOnlyList<string> Behind => [];

    /// <summary>How often a publish brought its node up to date.</summary>
    public int CaughtUp { get; private set; }

    /// <summary>Publishes that have not let go of their parts.</summary>
    public int Held { get; private set; }

    /// <summary>Whether another node wrote the same parts since the given attempt began (counted over all publishes).</summary>
    public Func<int, bool> Elsewhere { get; set; } = _ => false;

    /// <summary>A part that cannot be read.</summary>
    public string? Unread { get; set; }

    public List<string> Forced { get; } = [];

    public void Start()
    {
    }

    public Task<IPublishRevisions> CatchUpAsync(IReadOnlyCollection<string> parts, CancellationToken ct)
    {
        CaughtUp++;
        if (Unread is { } part)
        {
            throw new ConfigurationNotCurrentException(part, null);
        }

        Held++;
        return Task.FromResult<IPublishRevisions>(new Publish(this, CaughtUp));
    }

    private sealed class Publish(FakeRevisions owner, int attempt) : IPublishRevisions
    {
        public Task<bool> AreCurrentAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct) => Task.FromResult(!owner.Elsewhere(attempt));

        public Task<bool> HaveMovedAsync(CancellationToken ct) => Task.FromResult(owner.Elsewhere(attempt));

        public void InForce(string part) => owner.Forced.Add(part);

        public void Dispose() => owner.Held--;
    }
}

/// <summary>Versions in memory; a transaction holds the publish lock (a semaphore) until committed or disposed.</summary>
internal sealed class FakePublishStore : IPublishStore, IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly List<VersionRecord> _versions = [];
    private int _inside;

    public int Commits { get; private set; }

    /// <summary>The answer to the commits is lost: after the version was written, or before.</summary>
    public bool? LoseAnswer { get; set; }

    /// <summary>What happens when the answer is lost, before the publish knows.</summary>
    public Action? OnLost { get; set; }

    /// <summary>No new connection.</summary>
    public bool Away { get; set; }

    /// <summary>Called when a publish asks for the lock.</summary>
    public Action? OnBegin { get; set; }

    /// <summary>The connection of the publish that holds the lock.</summary>
    public FakeDbConnection? Current { get; private set; }

    public void Dispose() => _lock.Dispose();

    public int Rollbacks { get; private set; }

    /// <summary>New transactions under a lock that was never given back.</summary>
    public int Restarts { get; private set; }

    /// <summary>The most publish transactions open at the same time (must stay 1).</summary>
    public int MaxConcurrent { get; private set; }

    public IReadOnlyList<VersionRecord> Versions
    {
        get
        {
            lock (_versions)
            {
                return [.. _versions];
            }
        }
    }

    public async Task<IPublishTransaction> BeginAsync(CancellationToken ct)
    {
        OnBegin?.Invoke();
        if (Away)
        {
            throw new DatabaseAwayException();
        }

        await _lock.WaitAsync(ct);
        MaxConcurrent = Math.Max(MaxConcurrent, Interlocked.Increment(ref _inside));
        return new FakeTransaction(this);
    }

    public async Task<IPublishTransaction?> TryBeginAsync(CancellationToken ct)
    {
        if (!await _lock.WaitAsync(0, ct))
        {
            return null;
        }

        Interlocked.Increment(ref _inside);
        return new FakeTransaction(this);
    }

    public Task<bool> HasVersionAsync(DraftId draft, CancellationToken ct) => Task.FromResult(Versions.Any(v => v.Version.Draft == draft));

    /// <summary>Drafts whose version cannot be read.</summary>
    public HashSet<DraftId> Unreadable { get; } = [];

    public Task<VersionRecord?> OfDraftAsync(DraftId draft, CancellationToken ct) => Unreadable.Contains(draft)
        ? throw new InvalidOperationException("planned read failure") : Task.FromResult(Versions.FirstOrDefault(v => v.Version.Draft == draft));

    public Task<VersionRecord?> GetAsync(long version, CancellationToken ct) => Task.FromResult(Versions.FirstOrDefault(v => v.Version.Version == version));

    public Task<IReadOnlyList<ConfigVersion>> ListAsync(VersionQuery query, int skip, int take, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ConfigVersion>>([.. Versions
            .Where(v => (query.Type is null || v.Entries.Any(e => e.Ref.Type == query.Type)) && (query.ObjectId is null || v.Entries.Any(e => e.Ref.Id == query.ObjectId)))
            .OrderByDescending(v => v.Version.Version).Skip(skip).Take(take).Select(v => v.Version)]);

    public Task<IReadOnlyList<VersionRecord>> AfterAsync(long version, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<VersionRecord>>([.. Versions.Where(v => v.Version.Version > version).OrderByDescending(v => v.Version.Version)]);

    public Task<AppliedEntry?> ObjectAtAsync(ConfigObjectRef obj, long version, CancellationToken ct) =>
        Task.FromResult(Versions.Where(v => v.Version.Version <= version).OrderByDescending(v => v.Version.Version)
            .SelectMany(v => v.Entries).FirstOrDefault(e => e.Ref == obj));

    public Task<IReadOnlyList<AppliedEntry>> LastAsync(IReadOnlyCollection<ConfigObjectRef> objects, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AppliedEntry>>([.. Versions.OrderByDescending(v => v.Version.Version).SelectMany(v => v.Entries)
            .Where(e => objects.Contains(e.Ref)).DistinctBy(e => e.Ref)]);

    public Task<AppliedEntry?> RevisionAsync(ConfigObjectRef obj, long objectVersion, CancellationToken ct) =>
        Task.FromResult(Versions.OrderByDescending(v => v.Version.Version).SelectMany(v => v.Entries)
            .FirstOrDefault(e => e.Ref == obj && e.NewVersion == objectVersion && e.After is not null));

    private sealed class FakeTransaction(FakePublishStore store) : IPublishTransaction
    {
        private VersionRecord? _pending;
        private bool _done;
        private bool _released;

        public DbConnection Connection { get; } = store.Current = new FakeDbConnection();

        public DbTransaction Transaction { get; } = new FakeDbTransaction();

        public Task<long> NextVersionAsync(CancellationToken ct) => Task.FromResult(store.Versions.Count + 1L);

        public Task WriteAsync(VersionRecord record, CancellationToken ct)
        {
            _pending = record;
            return Task.CompletedTask;
        }

        public Task CommitAsync(CancellationToken ct)
        {
            if (store.LoseAnswer is { } written)
            {
                store.LoseAnswer = null;
                ((FakeDbConnection)Connection).Lost = true;
                if (written)
                {
                    lock (store._versions)
                    {
                        store._versions.Add(_pending!);
                    }
                }

                store.OnLost?.Invoke();
                throw new DatabaseAwayException();
            }

            lock (store._versions)
            {
                store._versions.Add(_pending!);
            }

            store.Commits++;
            _done = true;
            return Task.CompletedTask;
        }

        public Task RollbackAsync() => Task.CompletedTask;

        public Task BeginAgainAsync(CancellationToken ct)
        {
            store.Restarts++;
            _pending = null;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (_released)
            {
                return ValueTask.CompletedTask;
            }

            _released = true;
            if (!_done)
            {
                store.Rollbacks++;
            }

            Interlocked.Decrement(ref store._inside);
            store._lock.Release();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class FakeSink : IConfigPublishedSink
{
    public List<(ConfigPublishedBody Body, UserId Actor)> Records { get; } = [];

    public bool Fail { get; set; }

    public ValueTask AppendAsync(ConfigPublishedBody body, UserId actor, DateTimeOffset at, CancellationToken ct)
    {
        if (Fail)
        {
            throw new InvalidOperationException("no stream");
        }

        Records.Add((body, actor));
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeAudit : IConfigAudit
{
    public List<(ConfigVersion Version, ApprovalInfo? Approval, DraftRollback? Rollback, IReadOnlyList<AppliedEntry> Entries)> Records { get; } = [];

    public List<(ConfigAuditStep Step, UserId Actor, string? Reason, ApprovalInfo? Approval)> Steps { get; } = [];

    public ValueTask PublishedAsync(ConfigVersion version, ApprovalInfo? approval, DraftRollback? rollback, IReadOnlyList<AppliedEntry> entries, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Records.Add((version, approval, rollback, entries));
        return ValueTask.CompletedTask;
    }

    /// <summary>Broken locks, imports and exports: what, by whom, detail, objects.</summary>
    public List<(string What, UserId Actor, string Detail, IReadOnlyList<ConfigObjectRef> Objects)> Others { get; } = [];

    /// <summary>The audit cannot be written.</summary>
    public bool Fail { get; set; }

    public ValueTask LockBrokenAsync(SoftLock broken, UserId actor, string reason, CancellationToken ct) => Other("lockBroken", actor, reason + " " + broken.User.Value, [broken.Ref]);

    public ValueTask ImportedAsync(DraftId draft, UserId actor, string format, IReadOnlyList<ConfigObjectRef> objects, ImportedFiles? files, CancellationToken ct)
    {
        ImportedFiles.Add(files);
        return Other("imported", actor, format, objects);
    }

    public List<ImportedFiles?> ImportedFiles { get; } = [];

    public ValueTask ExportedAsync(UserId actor, string format, IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => Other("exported", actor, format, objects);

    public ValueTask ChangedDirectlyAsync(UserId actor, IReadOnlyList<ConfigObjectRef> objects, string? comment, CancellationToken ct) => Other("changedDirectly", actor, comment ?? "", objects);

    private ValueTask Other(string what, UserId actor, string detail, IReadOnlyList<ConfigObjectRef> objects)
    {
        if (Fail)
        {
            throw new InvalidOperationException("no audit");
        }

        Others.Add((what, actor, detail, objects));
        return ValueTask.CompletedTask;
    }

    public ValueTask ApprovalAsync(ConfigAuditStep auditStep, Draft draft, UserId actor, string? reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Steps.Add((auditStep, actor, reason, draft.Approval));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Accepts the proof "fresh".</summary>
internal sealed class FakeStepUp : IPublishStepUp
{
    public Result Validate(PublishProof proof) => proof.StepUpToken == "fresh" ? Result.Success() : IdentityErrors.StepUpInvalid();
}

/// <summary>Who was told that a scheduled publish failed.</summary>
internal sealed class FakeNotices : IConfigNotices
{
    public List<(DraftId Draft, UserId Who)> Told { get; } = [];

    public bool Fail { get; set; }

    public ValueTask ScheduledPublishFailedAsync(Draft draft, UserId who, CancellationToken ct)
    {
        Told.Add((draft.Id, who));
        return Fail ? throw new InvalidOperationException("no notifications") : ValueTask.CompletedTask;
    }
}

/// <summary>Schedules kept until the test fires them.</summary>
internal sealed class FakeScheduler : IConfigScheduler
{
    public Dictionary<string, (DateTimeOffset At, Func<CancellationToken, ValueTask> Callback)> Pending { get; } = [];

    public IDisposable At(string key, DateTimeOffset instant, Func<CancellationToken, ValueTask> callback)
    {
        Pending[key] = (instant, callback);
        return new Handle(() => Pending.Remove(key));
    }

    public async Task FireAsync(string key)
    {
        var armed = Pending[key];
        Pending.Remove(key);
        try
        {
            await armed.Callback(CancellationToken.None);
        }
        catch
        {
            Pending.TryAdd(key, armed); // it comes again a minute later (SCH, FireOnce)
            throw;
        }
    }

    private sealed class Handle(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}

[SuppressMessage("Design", "CA1065:Do not raise exceptions in unexpected locations", Justification = "Test double: never opened.")]
internal sealed class FakeDbConnection : DbConnection
{
    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "0";

    public bool Lost { get; set; }

    public override ConnectionState State => Lost ? ConnectionState.Closed : ConnectionState.Open;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close()
    {
    }

    public override void Open()
    {
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new FakeDbTransaction();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}

internal sealed class FakeDbTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => null;

    public override void Commit()
    {
    }

    public override void Rollback()
    {
    }
}

/// <summary>JSON helpers of the tests.</summary>
internal static class Json
{
    public static string Text(JsonElement element) => JsonNode.Parse(element.GetRawText())!.ToJsonString();

    public static LocalizedName Name(string text) => LocalizedName.Of(text);
}
