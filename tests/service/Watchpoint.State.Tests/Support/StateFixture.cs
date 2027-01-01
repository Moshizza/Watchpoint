using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Testing;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Fakes;

namespace Watchpoint.State.Tests.Support;

/// <summary>Runs posted partition work synchronously, in place (spec STA §13's unit layer has no real pipeline).</summary>
internal sealed class SynchronousPartitionWork : IPartitionWork
{
    public Task RunAsync(int partition, Action work, CancellationToken ct)
    {
        work();
        return Task.CompletedTask;
    }
}

/// <summary>Wires the state engine with fakes, for unit tests (spec STA §13).</summary>
internal sealed class StateFixture
{
    public StateFixture(int ringCapacity = 10_000, StateFixture? previous = null, IReadOnlyList<ISnapshotParticipant>? participants = null, IWorkOwnership? ownership = null, IRecordsAside? aside = null)
    {
        Time = previous?.Time ?? TestTime.CreateProvider();
        Registry = previous?.Registry ?? new FakeRegistryReader();
        Types = previous?.Types ?? new FakeTypeCatalog();
        Evaluator = new FakeStateSummaryEvaluator();
        RecordTypes = new TestRecordTypeRegistry();
        RecordTypes.Register<PropertyRecordBody>(RecordKinds.Property, 1, null!);
        RecordTypes.Register<PropertyClearedBody>(RecordKinds.PropertyCleared, 1, null!);
        RecordTypes.Register<EventRecordBody>(RecordKinds.Event, 1, null!);
        RecordTypes.Register<HealthRecordBody>(RecordKinds.Health, 1, null!);
        Records = previous?.Records ?? new RecordBuilders(RecordTypes, Time);
        Persistence = previous?.Persistence ?? new FakeStateStore();
        Aggregates = new AggregateCounters();
        Ring = new RecentChangesRing(ringCapacity);
        Fanout = new ChangeFanout(Ring, NullLogger<ChangeFanout>.Instance);
        Retention = previous?.Retention ?? new RetainedLog();
        Store = new StateStore(Types, Evaluator, Registry, RecordTypes, Aggregates, Ring, Fanout);
        Limit = previous?.Limit ?? new SiteLimit();
        Personal = new PersonalStates(Store, new PersonalData(Types), RecordTypes, Limit);
        Work = new SynchronousPartitionWork();
        Cascade = new ServerAvailabilityCascade(Registry, Work, Store, Time);
        Snapshotter = new Snapshotter(Store, Work, Persistence, participants ?? [], new StateOptions(), Time, NullLogger<Snapshotter>.Instance, ownership, aside);
        Recovery = new StateRecovery(Store, Snapshotter, Persistence, Registry, Time, NullLogger<StateRecovery>.Instance, Retention);
        Subscriber = new StateSubscriber(Store, Cascade, Recovery);
        Tracker = new MembershipTracker(Registry, Store, Work, Time);
        Tracker.Subscribe();
    }

    /// <summary>The limit of the site for personal data; none unless a test sets it.</summary>
    public SiteLimit Limit { get; }

    public PersonalStates Personal { get; }

    /// <summary>Appends what the worker of the partition would append, and applies it.</summary>
    public IReadOnlyList<LogRecord> Append(IReadOnlyList<LogEnvelope> emitted)
    {
        IReadOnlyList<LogRecord> records = [.. emitted.Select(Records.Append)];
        if (records.Count > 0)
        {
            Apply(records);
        }

        return records;
    }

    /// <summary>What the retention left of the streams.</summary>
    public RetainedLog Retention { get; }

    public FakeTimeProvider Time { get; }

    public FakeRegistryReader Registry { get; }

    public FakeTypeCatalog Types { get; }

    public FakeStateSummaryEvaluator Evaluator { get; }

    public TestRecordTypeRegistry RecordTypes { get; }

    public RecordBuilders Records { get; }

    public AggregateCounters Aggregates { get; }

    public RecentChangesRing Ring { get; }

    public ChangeFanout Fanout { get; }

    public StateStore Store { get; }

    public IPartitionWork Work { get; }

    public ServerAvailabilityCascade Cascade { get; }

    public StateSubscriber Subscriber { get; }

    public FakeStateStore Persistence { get; }

    public Snapshotter Snapshotter { get; }

    public StateRecovery Recovery { get; }

    /// <summary>Every record applied through <see cref="Apply(IReadOnlyList{LogRecord}, bool)"/>: the event log of the test.</summary>
    public List<LogRecord> Log { get; } = [];

    /// <summary>
    /// Simulates a restart: this fixture stops listening to the registry and a new one shares the registry, types,
    /// clock, record builder and persisted snapshot (not the in-memory state). The log is carried over.
    /// </summary>
    public StateFixture Restart(IReadOnlyList<ISnapshotParticipant>? participants = null)
    {
        Tracker.Unsubscribe();
        var next = new StateFixture(previous: this, participants: participants);
        next.Log.AddRange(Log);
        return next;
    }

    /// <summary>
    /// Runs the recovery as the host and the pipeline do (spec STA §8.2, PIP §7.4): restore, replay of the log after
    /// each partition's checkpoint, last values to <paramref name="sink"/>, then completion of every partition.
    /// </summary>
    public async Task RecoverAsync(ILastValueSink? sink = null)
    {
        await Recovery.RestoreAsync(CancellationToken.None);
        foreach (var group in Log.GroupBy(r => r.Envelope.P))
        {
            var checkpoint = Subscriber.GetRecoveryCheckpoint(group.Key) ?? 0;
            var replay = group.Where(r => r.Sequence > checkpoint).OrderBy(r => r.Sequence).ToList();
            if (replay.Count > 0)
            {
                Recovery.CountReplayed(replay.Count);
                Store.ApplyRecords(group.Key, Time.GetUtcNow(), true, replay);
            }
        }

        for (var p = 0; p < Partitioning.PartitionCount; p++)
        {
            if (sink is not null)
            {
                Store.ProvideLastValues(p, sink);
            }

            Subscriber.OnRecoveryCompleted(p, 0);
        }

        ((IPartitionSubscriber)Subscriber).OnPartitionsRecovered([.. Enumerable.Range(0, Partitioning.PartitionCount)]);
    }

    /// <summary>
    /// A running node gains partitions (spec CLU §7, PIP §7.4): the records another node wrote are replayed, then the
    /// partitions are complete. Nothing else is restored.
    /// </summary>
    public void Gain(IReadOnlyCollection<int> partitions, params LogRecord[] tail)
    {
        foreach (var group in tail.GroupBy(r => r.Envelope.P))
        {
            Store.ApplyRecords(group.Key, Time.GetUtcNow(), true, [.. group]);
        }

        foreach (var partition in partitions)
        {
            Subscriber.OnRecoveryCompleted(partition, 0);
        }

        ((IPartitionSubscriber)Subscriber).OnPartitionsRecovered(partitions);
    }

    public MembershipTracker Tracker { get; }

    /// <summary>
    /// Applies a single record directly on <see cref="Store"/> (spec STA §6.1), and — exactly as
    /// <see cref="StateSubscriber.OnRecords"/> does — runs any resulting server-availability transition through
    /// <see cref="Cascade"/>. <see cref="PartitionContext"/> is internal to <c>Watchpoint.Pipeline</c>, so unit tests
    /// drive the engine directly rather than through <see cref="IPartitionSubscriber"/>.
    /// </summary>
    public void Apply(LogRecord record, bool isRecovering = false) => Apply([record], isRecovering);

    /// <summary>Applies several records of the same partition in one batch.</summary>
    public void Apply(IReadOnlyList<LogRecord> records, bool isRecovering = false)
    {
        Log.AddRange(records);
        var transitions = Store.ApplyRecords(records[0].Envelope.P, Time.GetUtcNow(), isRecovering, records);
        foreach (var (server, unavailable) in transitions)
        {
            Cascade.OnServerHealthChanged(server, unavailable);
        }
    }

    public void Tick(int partition) => Store.Tick(partition, Time.GetUtcNow());

    public void Touch(TouchInfo touch, int partition) => Store.ApplyTouch(partition, Time.GetUtcNow(), touch);
}

/// <summary>The limit for personal data, as a test sets it.</summary>
internal sealed class SiteLimit : IPersonalDataLimit
{
    public TimeSpan? Limit { get; set; }
}

/// <summary>The first records the event log still has; only what a recovery asks about the retention.</summary>
internal sealed class RetainedLog : IEventLogReader
{
    public long First { get; set; } = 1;

    public long FirstSystem { get; set; } = 1;

    /// <summary>The ends of the streams; unknown unless a test sets them.</summary>
    public LogStreamEnd? End { get; set; }

    public LogStreamEnd? SystemEnd { get; set; }

    public bool FailEnd { get; set; }

    public ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct) => FailEnd
        ? throw new PipelineException(PipelineErrors.LogUnavailable("No leader."))
        : ValueTask.FromResult(stream == LogStream.Sys ? SystemEnd : End);

    public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => ValueTask.FromResult(First);

    public async IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        var body = System.Text.Json.JsonSerializer.SerializeToElement(0);
        yield return new LogRecord(Math.Max(fromSequence, FirstSystem), new LogEnvelope(Guid.NewGuid(), "sysevent", default, null, 0, null, null, RecordOrigin.System, RecordCorrelation.None, body));
    }

    public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => throw new NotSupportedException();
}
