using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using AlarmActor = Watchpoint.Alarms.Contracts.AlarmActor;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Alarms.Tests;

internal sealed class FakeEmitter(int partition, DateTimeOffset now, List<LogEnvelope> records, bool recovering = false, List<SideEffect>? effects = null) : IAlarmEmitter
{
    public bool IsRecovering => recovering;

    public int Partition => partition;

    public DateTimeOffset Now => now;

    /// <summary>Some tests have a second thread that writes.</summary>
    public void Emit(LogEnvelope record)
    {
        lock (records)
        {
            records.Add(record);
        }
    }

    // As the partition context: side effects are ignored during a replay.
    public void EnqueueSideEffect(SideEffect effect)
    {
        if (!recovering)
        {
            effects?.Add(effect);
        }
    }
}

internal sealed class FakePartitions(DateTimeOffset now) : IAlarmPartitions
{
    public List<LogEnvelope> Records { get; } = [];

    public List<SideEffect> Effects { get; } = [];

    public List<int> Ran { get; } = [];

    public DateTimeOffset Now { get; set; } = now;

    /// <summary>The partitions of another node.</summary>
    public Func<int, bool>? Refuses { get; set; }

    public Action? Refusing { get; set; }

    public Task<T> RunAsync<T>(int partition, Func<IAlarmEmitter, T> work, CancellationToken ct)
    {
        Ran.Add(partition);
        if (Refuses?.Invoke(partition) == true)
        {
            Refusing?.Invoke();
            throw new PipelineException(PipelineErrors.PartitionNotOwned(partition));
        }

        return Task.FromResult(work(new FakeEmitter(partition, Now, Records, effects: Effects)));
    }
}

/// <summary>The operations of a cluster in one process: they run at once on <see cref="FakePartitions"/>, here or as on another node.</summary>
internal sealed class FakeOperations(AlarmActionHandler handler, FakePartitions partitions, AutomationAlarmHandler? raises = null) : IPartitionOperations
{
    private readonly HashSet<Guid> _asked = [];

    /// <summary>The operations asked for.</summary>
    public List<(int Partition, Guid Id)> Asked { get; } = [];

    /// <summary>The partitions of another node.</summary>
    public Func<int, bool> Elsewhere { get; set; } = _ => false;

    /// <summary>The partitions whose owner does it and is gone before it answers.</summary>
    public Func<int, bool> LosesAnswer { get; set; } = _ => false;

    /// <summary>The kinds of records the log refuses for good.</summary>
    public Func<string, bool> LogRefuses { get; set; } = _ => false;

    /// <summary>Hears of each record that is in the log.</summary>
    public Action<LogEnvelope>? Kept { get; set; }

    public async Task<PartitionOperationResult> InvokeAsync(int partition, string name, Guid id, ReadOnlyMemory<byte> request, CancellationToken ct)
    {
        name.ShouldBeOneOf(handler.Name, raises?.Name ?? handler.Name);
        Asked.Add((partition, id));

        // As the next owner, which reads the log.
        var recorded = _asked.Add(id) ? null : partitions.Records.Select(r => r.Id).ToHashSet();
        var before = partitions.Records.Count;
        var answer = await partitions.RunAsync(partition, emitter => name == raises?.Name
            ? raises.Run(emitter, new PartitionOperation(id, request, recorded)) : handler.Run(emitter, new PartitionOperation(id, request, recorded)), ct);
        if (answer is null)
        {
            throw new PipelineException(PipelineErrors.OperationNotYet());
        }


        // As the worker: it appends what was emitted, and then says what was refused.
        var refused = partitions.Records.Skip(before).Where(r => LogRefuses(r.Kind)).ToList();
        partitions.Records.RemoveAll(refused.Contains);
        partitions.Records.Skip(before).ToList().ForEach(r => Kept?.Invoke(r));
        if (refused.Count > 0)
        {
            answer.Refused?.Invoke();
            throw new PipelineException(PipelineErrors.OperationNotConfirmed());
        }

        return LosesAnswer(partition)
            ? throw new PipelineException(PipelineErrors.OperationNotConfirmed())
            : new PartitionOperationResult(answer.Body, !Elsewhere(partition));
    }
}

/// <summary>Who may do what: everybody everything, until a test says otherwise.</summary>
internal sealed class FakeRights : IAlarmAuthorizer
{
    public Func<UserId, string, Alarm, AlarmRight> Grants { get; set; } = (_, _, _) => new AlarmRight(true);

    public Dictionary<UserGroupId, UserId[]> Groups { get; } = [];

    public List<ClientKind?> Clients { get; } = [];

    public Dictionary<UserId, AlarmSight[]> Sights { get; } = [];

    public Func<UserGroupId, string, string?> GroupNames { get; set; } = (_, _) => null;

    public IReadOnlyList<AlarmSight> SightOf(UserId identity) => Sights.GetValueOrDefault(identity, []);

    public string? GroupName(UserGroupId group, string language) => GroupNames(group, language);

    public Error? Unconfirmed { get; set; }

    public AlarmRight Decide(UserId identity, string permission, Alarm alarm, ClientKind? client = null)
    {
        Clients.Add(client);
        return Grants(identity, permission, alarm);
    }

    public IReadOnlyCollection<UserId> MembersOf(UserGroupId group) => Groups.GetValueOrDefault(group, []);
}

internal sealed class RecordingHook : IAlarmNotificationHook
{
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _known = [];
    private int _tries;

    public List<AlarmNotification> Sent { get; } = [];

    public List<(AlarmNotification Notification, AlarmNotificationSkip Why)> Skipped { get; } = [];

    public string? Policy { get; set; }

    public int Tries => _tries;

    public Func<AlarmNotification, Exception?> Fails { get; set; } = _ => null;

    public Func<AlarmNotification, Exception?> SkipFails { get; set; } = _ => null;

    public string? PolicyNow(DeviceId? device) => Policy;

    // As the outbox: one request per id.
    public Task<bool> NotifyAsync(AlarmNotification notification, CancellationToken ct) => Store(notification, () => Sent.Add(notification), Fails);

    public Task<bool> SkipAsync(AlarmNotification notification, AlarmNotificationSkip why, CancellationToken ct) => Store(notification, () => Skipped.Add((notification, why)), SkipFails);

    private Task<bool> Store(AlarmNotification notification, Action add, Func<AlarmNotification, Exception?> fails)
    {
        Interlocked.Increment(ref _tries);
        lock (_gate)
        {
            if (fails(notification) is { } error)
            {
                return Task.FromException<bool>(error);
            }

            if (!_known.Add(notification.Id))
            {
                return Task.FromResult(false);
            }

            add();
            return Task.FromResult(true);
        }
    }
}

internal sealed class Scope(params DeviceId[] devices) : IVisibleScope
{
    public bool IsEverything => devices.Length == 0;

    public IReadOnlySet<DeviceId>? Devices => IsEverything ? null : devices.ToHashSet();
}

/// <summary>The alarm runtime over fakes: partitions that run inline and record what they emit, a rule set, the service and the queries.</summary>
public abstract class AlarmRig : IDisposable
{
    internal static readonly DateTimeOffset _t0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    internal static readonly AlarmActor _op = new(UserId.New(), SessionId.New(), ClientKind.Web);
    internal readonly Harness _h = new();
    internal readonly RuleSet _rules = new();
    internal readonly AlarmRuntime _runtime;
    internal readonly FakePartitions _partitions = new(_t0);
    internal readonly AlarmService _service;
    internal readonly FakeRights _granted = new();
    internal readonly AlarmActionRights _rights;
    internal readonly AlarmQuery _query;
    internal readonly PriorityBands _bands = new();
    internal readonly RecordingHook _hook = new();
    internal readonly Watchpoint.Alarms.Internal.Procedures.ProcedureService _procedures = new(new Watchpoint.Alarms.Internal.Storage.InMemoryProcedureStore());

    protected AlarmRig()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWatchpointPipeline(new ConfigurationBuilder().Build());
        var registry = services.BuildServiceProvider().GetRequiredService<ILogRecordTypeRegistry>();
        var codec = new AlarmRecordCodec(registry);
        codec.Register();
        _runtime = new AlarmRuntime(_rules, codec, registry, notifications: _hook, procedures: _procedures);
        _rights = new AlarmActionRights(_granted);
        var log = new FakeOperations(new AlarmActionHandler(_runtime, _rights, new FixedTime(_t0)), _partitions) { Kept = record => _runtime.Written(record.P, record) };
        _service = new AlarmService(_runtime, log, _rights, new FixedTime(_t0));
        _query = new AlarmQuery(_runtime, _h.Facts, _bands);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal AlarmRule Load(string key = "forced", LifecyclePolicy? policy = null, int priority = 400, TimeSpan? start = null)
    {
        var rule = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate()), key: key, priority: priority, start: start) with
        {
            Lifecycle = policy ?? new LifecyclePolicy(),
        };
        _h.Load(rule);
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
        return rule;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _procedures.Dispose();
        }
    }

    internal AlarmRule Use(AlarmRule rule)
    {
        _h.Load(rule);
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
        return rule;
    }

    internal FakeEmitter Emitter(DeviceId device, int s = 0, bool recovering = false) => new(Partitioning.Of(device), _t0.AddSeconds(s), _partitions.Records, recovering);

    internal void Tick(DeviceId device, int s, bool recovering = false) => _runtime.Tick(Emitter(device, s, recovering));

    internal Alarm Current(AlarmId id) => _runtime.Find(id)!;

    /// <summary>A second runtime that restores the given snapshot items (recovery) over the same rules.</summary>
    internal AlarmRuntime Restored(RuleSet rules, AlarmRule rule, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem> items, int partition)
    {
        var registry = _runtime.Registry;
        var runtime = new AlarmRuntime(rules, new AlarmRecordCodec(registry), registry);
        new AlarmSnapshot(runtime, new AlarmEvaluators(_h.NewEvaluator)).Restore(partition, items);
        return runtime;
    }

    internal Alarm Raise(AlarmRule rule, DeviceId device, int priority = 400, int s = 0)
    {
        var emitter = new FakeEmitter(Partitioning.Of(device), _t0, _partitions.Records);
        _runtime.Handle(emitter, [new AlarmRequest.Raise(rule.Id, device, _t0.AddSeconds(s), false, priority, "event")]);
        _runtime.Written(emitter.Partition, _partitions.Records[^1]);
        return _runtime.Partitions.SelectMany(p => p.All).Single(a => a.RuleId == rule.Id && a.Source.Device == device && a.IsOpen);
    }
}

/// <summary>Operator service, records, queries and priority bands over the runtime (spec ALM §7–§8, ALM-U-049…063, ALM-U-070).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class RuntimeTests : AlarmRig
{
    [Fact]
    public async Task ALM_U_058_059_Every_transition_emits_a_record_with_actor_on_the_alarms_partition()
    {
        var rule = Load();
        var alarm = Raise(rule, Ids.D1);
        _partitions.Records.Single().Kind.ShouldBe("alarm.raised");

        (await _service.AcknowledgeAsync(alarm.Id, _op, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        (await _service.CommentAsync(alarm.Id, _op, "seen", null, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        _partitions.Ran.ShouldAllBe(p => p == alarm.Partition);
        _partitions.Records.Select(r => r.Kind).ShouldBe(["alarm.raised", "alarm.acknowledged", "alarm.commented"]);
        var ack = _partitions.Records[1];
        ack.P.ShouldBe(alarm.Partition);
        ack.Dev.ShouldBe(Ids.D1);
        ack.Corr.Alarm.ShouldBe(alarm.Id);
        ack.Origin.Id.ShouldBe(_op.User!.Value.Value);
        var body = ack.Body.Deserialize<AlarmTransitionBody>(Watchpoint.Alarms.Internal.Lifecycle.AlarmJson.Options)!;
        body.State.ShouldBe(AlarmHistoryState.Acknowledged);
        body.Actor!.User.ShouldBe(_op.User.Value.Value);
        body.AcknowledgedBy.ShouldBe(_op.User.Value.Value);
    }

    [Fact]
    public async Task ALM_U_049_Two_clients_acknowledging_get_one_success_and_one_already_acknowledged()
    {
        var alarm = Raise(Load(), Ids.D1);
        var other = new AlarmActor(UserId.New(), SessionId.New(), ClientKind.Desktop);

        var results = await Task.WhenAll(_service.AcknowledgeAsync(alarm.Id, _op, TestContext.Current.CancellationToken), _service.AcknowledgeAsync(alarm.Id, other, TestContext.Current.CancellationToken));

        results.Count(r => r.IsSuccess).ShouldBe(1);
        var failure = results.Single(r => !r.IsSuccess).Error;
        failure.Code.Value.ShouldBe(AlarmErrors.AlreadyAcknowledged);
        failure.Args.ShouldContainKey("by");
        failure.Args.ShouldContainKey("at");
    }

    [Fact]
    public async Task ALM_U_050_Acknowledge_many_returns_one_result_per_id_up_to_500()
    {
        var rule = Load();
        var a = Raise(rule, Ids.D1);
        var b = Raise(rule, Ids.D2);
        var missing = AlarmId.New();

        var result = (await _service.AcknowledgeManyAsync([a.Id, missing, b.Id], _op, TestContext.Current.CancellationToken)).Value;
        result.Items.Select(i => i.Error?.Code.Value).ShouldBe([null, AlarmErrors.NotFound, null]);

        var tooMany = await _service.AcknowledgeManyAsync([.. Enumerable.Range(0, 501).Select(_ => AlarmId.New())], _op, TestContext.Current.CancellationToken);
        tooMany.IsSuccess.ShouldBeFalse();
        tooMany.Error.Code.Value.ShouldBe(AlarmErrors.BatchTooLarge);
    }

    [Fact]
    public async Task ALM_U_070_An_action_needs_somebody_whose_rights_can_be_asked()
    {
        var alarm = Raise(Load(), Ids.D1);

        (await _service.AcknowledgeAsync(alarm.Id, AlarmActor.System, TestContext.Current.CancellationToken)).Error.Code.Value.ShouldBe(AlarmErrors.NotFound);
    }

    [Fact]
    public async Task ALM_U_060_Active_alarms_are_filtered()
    {
        var rule = Load(priority: 150);
        var other = Load("other", priority: 700);
        var a = Raise(rule, Ids.D1, 150);
        var b = Raise(other, Ids.D2, 700);
        var c = Raise(rule, Ids.D3, 150, 2);
        await _service.AcknowledgeAsync(b.Id, _op, TestContext.Current.CancellationToken);
        await _service.TakeOwnershipAsync(c.Id, _op, TestContext.Current.CancellationToken);
        var everything = new Scope();

        _query.GetActive(AlarmFilter.All, everything).Select(x => x.Id).ShouldBe([a.Id, c.Id, b.Id], ignoreOrder: false);
        _query.GetActive(new AlarmFilter(MaxPriority: 200), everything).Count.ShouldBe(2);
        _query.GetActive(new AlarmFilter(MinPriority: 500), everything).Single().Id.ShouldBe(b.Id);
        _query.GetActive(new AlarmFilter(States: [AlarmState.Acknowledged]), everything).Single().Id.ShouldBe(b.Id);
        _query.GetActive(new AlarmFilter(LocationsSubtree: [Ids.Floor]), everything).Select(x => x.Id).ShouldBe([a.Id, b.Id], ignoreOrder: true);
        _query.GetActive(new AlarmFilter(Mine: true, ForUser: _op.User), everything).Single().Id.ShouldBe(c.Id);
        _query.GetActive(new AlarmFilter(Unassigned: true), everything).Count.ShouldBe(2);
        _query.GetActive(AlarmFilter.All, new Scope(Ids.D1)).Single().Id.ShouldBe(a.Id);
    }

    [Fact]
    public async Task ALM_U_061_Counters_by_band()
    {
        var rule = Load(priority: 50);
        var low = Load("low", priority: 800);
        Raise(rule, Ids.D1, 50);
        var a = Raise(low, Ids.D2, 800);
        Raise(low, Ids.D3, 800);
        await _service.AcknowledgeAsync(a.Id, _op, TestContext.Current.CancellationToken);
        await _service.TakeOwnershipAsync(a.Id, _op, TestContext.Current.CancellationToken);

        var counters = _query.GetCounters(new AlarmFilter(ForUser: _op.User), new Scope());

        counters.Active.ShouldBe(3);
        counters.Unacknowledged.ShouldBe(2);
        counters.Mine.ShouldBe(1);
        counters.ByBand["critical"].ShouldBe(1);
        counters.ByBand["low"].ShouldBe(2);
        counters.ByBand["high"].ShouldBe(0);
    }

    [Fact]
    public async Task ALM_U_062_Recently_closed_alarms_stay_available_for_24_hours()
    {
        var alarm = Raise(Load("closing", new LifecyclePolicy(AcknowledgeRequired: false)), Ids.D1);
        _runtime.Handle(new FakeEmitter(alarm.Partition, _t0, _partitions.Records), [new AlarmRequest.Resolve(alarm.RuleId, Ids.D1, _t0.AddSeconds(1), false)]);

        _query.GetActive(AlarmFilter.All, new Scope()).ShouldBeEmpty();
        _query.Get(alarm.Id).Value.State.ShouldBe(AlarmState.Closed);

        _runtime.Tick(new FakeEmitter(alarm.Partition, _t0.AddHours(25), _partitions.Records));
        _query.Get(alarm.Id).IsSuccess.ShouldBeFalse();
        await Task.CompletedTask;
    }

    [Fact]
    public void ALM_U_063_Priority_bands_default_and_custom()
    {
        _bands.BandOf(1).ShouldBe("critical");
        _bands.BandOf(99).ShouldBe("critical");
        _bands.BandOf(100).ShouldBe("high");
        _bands.BandOf(450).ShouldBe("medium");
        _bands.BandOf(899).ShouldBe("low");
        _bands.BandOf(1000).ShouldBe("info");

        _bands.TryReplace([new PriorityBand("urgent", 1, 500), new PriorityBand("routine", 501, 1000)]).ShouldBeTrue();
        _bands.BandOf(500).ShouldBe("urgent");
        _bands.BandOf(501).ShouldBe("routine");
        _bands.TryReplace([new PriorityBand("gap", 1, 10), new PriorityBand("rest", 20, 1000)]).ShouldBeFalse();
        _bands.Bands.Count.ShouldBe(2);
    }
}

/// <summary>System alarms: records go to the system stream, not to a device partition (spec ALM §5).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class SystemAlarmTests : AlarmRig
{
    private sealed class CapturingLog : ISystemAlarmLog
    {
        public List<LogEnvelope> Records { get; } = [];

        public void Append(int partition, LogEnvelope record) => Records.Add(record);

        public bool WroteHere(Guid id) => Records.Any(r => r.Id == id);

        public void Forget(int partition)
        {
        }
    }

    public SystemAlarmTests()
    {
        // The history module registers the kind in a node.
        var options = Watchpoint.Kernel.Json.WatchpointJson.Create(Watchpoint.Kernel.Json.JsonProfile.Log, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver());
        _runtime.Registry.Register(HistoryRecordKinds.SysEvent, 1, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<SysEventBody>)options.GetTypeInfo(typeof(SysEventBody)));
    }

    private LogRecord SysEvent(long sequence, string kind, int s) => new(sequence, new LogEnvelope(Guid.CreateVersion7(), HistoryRecordKinds.SysEvent, _t0.AddSeconds(s), null, 0, null, null,
        RecordOrigin.System, RecordCorrelation.None, _runtime.Registry.SerializeBody(HistoryRecordKinds.SysEvent, new SysEventBody(kind, new Dictionary<string, Watchpoint.Kernel.Values.WpValue>()))));

    private AlarmRule SystemRule(RuleTrigger trigger, string key, DateTimeOffset? created = null)
    {
        var rule = Harness.Rule(trigger, key, new RuleScope(System: true)) with { Id = AlarmRuleId.From(Guid.CreateVersion7(created ?? _t0.AddDays(-1))) };
        return Use(rule);
    }

    /// <summary>One run of the node for the system rules, over the stream it reads and writes.</summary>
    private sealed class Run(SystemAlarmTests test, Ownership? ownership = null)
    {
        private readonly CapturingLog _written = new();
        private readonly AlarmEvaluators _evaluators = new(test._h.NewEvaluator);
        private AlarmRuntime? _runtime;
        private SystemAlarmProcessor? _processor;
        private bool _started;

        public AlarmRuntime Runtime => _runtime ??= new AlarmRuntime(test._rules, new AlarmRecordCodec(test._runtime.Registry), test._runtime.Registry, _written);

        public SystemAlarmProcessor Processor => _processor ??= new SystemAlarmProcessor(test._rules, _evaluators, Runtime, test._partitions, ownership);

        public List<(string Key, AlarmState State, int Count)> Alarms =>
            [.. Runtime.Partitions.SelectMany(p => p.All).OrderBy(a => a.RuleKey, StringComparer.Ordinal).Select(a => (a.RuleKey, a.State, a.Count))];

        /// <summary>Events that come live; a node replays what it owns first, here an empty stream.</summary>
        public async Task EventsAsync(params LogRecord[] events)
        {
            if (!_started)
            {
                await RecoverAsync([]);
            }

            foreach (var record in events)
            {
                await Processor.ProcessAsync(record, false, Ct);
            }
        }

        /// <summary>The alarm records written since the last call, as they are in the stream.</summary>
        public List<LogRecord> Written(long firstSequence)
        {
            var records = _written.Records.Select((r, i) => new LogRecord(firstSequence + i, r)).ToList();
            _written.Records.Clear();
            return records;
        }

        public List<(int, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem>, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem>)> Snapshot() =>
            [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(p =>
                (p, new AlarmSnapshot(Runtime, _evaluators).Collect(p).Upserts, new AlarmEvaluationSnapshot(_evaluators).Collect(p).Upserts))];

        /// <summary>Restores a snapshot, then replays the stream as the worker does.</summary>
        public async Task RecoverAsync(IEnumerable<LogRecord> stream, List<(int, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem>, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem>)>? snapshot = null)
        {
            foreach (var (partition, alarms, evaluation) in snapshot ?? [])
            {
                new AlarmSnapshot(Runtime, _evaluators).Restore(partition, alarms);
                new AlarmEvaluationSnapshot(_evaluators).Restore(partition, evaluation);
            }

            _started = true;
            var from = await Processor.ReplayFromAsync(Ct);
            foreach (var record in stream.Where(r => r.Sequence >= from))
            {
                await (record.Envelope.Kind == HistoryRecordKinds.SysEvent ? Processor.ProcessAsync(record, true, Ct) : Processor.ReplayAsync(record, false, Ct));
            }

            await Processor.CompleteReplayAsync(Ct);
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;
    }

    private static RuleTrigger Locked => new RuleTrigger.OnEvent(["sysevent:identity.accountLocked"], null, new EndMode.Manual());

    private static RuleTrigger LockedTwice => new RuleTrigger.OnCount(["sysevent:identity.accountLocked"], null, 2, TimeSpan.FromMinutes(5), false, new EndMode.Manual());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALM_U_152_System_events_replayed_or_delivered_again_count_once(bool snapshot)
    {
        SystemRule(Locked, "locked");
        SystemRule(LockedTwice, "twice");
        var live = new Run(this);
        var first = SysEvent(1, "identity.accountLocked", 1);
        await live.EventsAsync(first);
        var stream = new List<LogRecord> { first };
        stream.AddRange(live.Written(2));
        var saved = live.Snapshot();
        var second = SysEvent(3, "identity.accountLocked", 2);
        var third = SysEvent(4, "identity.accountLocked", 3);
        await live.EventsAsync(second, third);
        stream.AddRange([second, third, .. live.Written(5)]);
        List<(string, AlarmState, int)> expected = [("locked", AlarmState.Active, 3), ("twice", AlarmState.Active, 1)];
        live.Alarms.ShouldBe(expected);

        var node = new Run(this);
        await node.RecoverAsync(stream, snapshot ? saved : null);

        node.Alarms.ShouldBe(expected);

        // The durable consumer delivers again what was not acknowledged.
        await node.EventsAsync(first, second, third);
        node.Alarms.ShouldBe(expected);
        node.Written(1).ShouldBeEmpty();

        // The window of the count rule was restored too: one event was left in it.
        await node.EventsAsync(SysEvent(100, "identity.accountLocked", 4));
        node.Alarms.ShouldBe([("locked", AlarmState.Active, 4), ("twice", AlarmState.Active, 2)]);
    }

    [Fact]
    public async Task ALM_U_153_A_system_alarm_raised_after_the_last_snapshot_is_restored_from_the_stream()
    {
        SystemRule(Locked, "locked");
        var live = new Run(this);
        var saved = live.Snapshot();
        var raised = SysEvent(1, "identity.accountLocked", 1);
        await live.EventsAsync(raised);
        var alarm = live.Runtime.Partitions.SelectMany(p => p.All).Single();
        live.Runtime.Publish(new FakeEmitter(alarm.Partition, _t0, []), live.Runtime.Partition(alarm.Partition).Acknowledge(alarm.Id, _op, _t0.AddSeconds(2)).Value);

        var node = new Run(this);
        await node.RecoverAsync([raised, .. live.Written(2)], saved);

        node.Runtime.Find(alarm.Id)!.State.ShouldBe(AlarmState.Acknowledged);
        node.Runtime.Find(alarm.Id)!.AcknowledgedBy.ShouldBe(_op.User);
        node.Written(1).ShouldBeEmpty();
        node.Snapshot().SelectMany(s => s.Item2).Count().ShouldBe(1);
    }

    [Fact]
    public async Task ALM_U_166_System_alarms_restored_from_the_stream_reach_a_list_that_is_already_open()
    {
        var ct = TestContext.Current.CancellationToken;
        SystemRule(Locked, "locked");
        SystemRule(Locked, "locked.too");
        var live = new Run(this);
        var raised = SysEvent(1, "identity.accountLocked", 1);
        await live.EventsAsync(raised);
        var node = new Run(this);
        var topic = new AlarmsTopic(node.Runtime, new AlarmQuery(node.Runtime, _h.Facts, _bands), _bands);
        var client = new LiveClientModel(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);
        await using var subscription = (await topic.CreateAsync(new LiveOrderTests.User(), JsonDocument.Parse("{}").RootElement, null, client, ct)).Value;
        await subscription.StartAsync(ct);

        await node.RecoverAsync([raised, .. live.Written(2)]);

        await subscription.SettledAsync();
        client.View.Values.Cast<AlarmDto>().Select(a => a.RuleKey).ShouldBe(["locked", "locked.too"], ignoreOrder: true);
        client.Snapshots.ShouldBe(2, "one when the list was opened, one for the replay");
    }

    [Fact]
    public async Task ALM_U_166_System_alarms_of_a_partition_gained_while_the_node_runs_reach_the_open_list()
    {
        var ct = TestContext.Current.CancellationToken;
        var gained = AlarmFunctions.SystemPartition(SystemRule(Locked, "locked").Id);
        var former = new Run(this);
        var raised = SysEvent(1, "identity.accountLocked", 1);
        await former.EventsAsync(raised);
        var ownership = new Ownership();
        var node = new Run(this, ownership);
        await node.RecoverAsync([]);
        var topic = new AlarmsTopic(node.Runtime, new AlarmQuery(node.Runtime, _h.Facts, _bands), _bands);
        var client = new LiveClientModel(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);
        await using var subscription = (await topic.CreateAsync(new LiveOrderTests.User(), JsonDocument.Parse("{}").RootElement, null, client, ct)).Value;
        await subscription.StartAsync(ct);

        ownership[gained] = 7;
        await node.RecoverAsync([raised, .. former.Written(2)]);

        await subscription.SettledAsync();
        client.View.Values.Cast<AlarmDto>().Select(a => a.RuleKey).ShouldBe(["locked"]);
        client.Snapshots.ShouldBe(2, "one when the list was opened, one for the replay");

        // A replay that restores nothing sends nothing.
        await node.RecoverAsync([]);
        await subscription.SettledAsync();
        client.Snapshots.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALM_U_280_A_system_alarm_a_node_first_sees_when_it_gains_the_partition_gives_one_popup(bool stored)
    {
        var gained = AlarmFunctions.SystemPartition(SystemRule(Locked, "locked").Id);
        var popups = new List<AlarmId>();
        Run Started(Ownership ownership)
        {
            var run = new Run(this, ownership);
            run.Runtime.Raised += alarm => popups.Add(alarm.Id);
            return run;
        }

        var ownership = new Ownership();
        var node = Started(ownership);
        await node.RecoverAsync([]);

        // Another node raises it; this node gains the partition before it has read that.
        var former = new Run(this);
        var raised = SysEvent(1, "identity.accountLocked", 1);
        await former.EventsAsync(raised);
        List<LogRecord> stream = [raised, .. former.Written(2)];
        ownership[gained] = 2;
        await node.RecoverAsync(stream, stored ? former.Snapshot() : null);
        popups.ShouldBe([node.Runtime.Partitions.SelectMany(p => p.All).Single().Id]);

        ownership[gained] = 3;
        await node.RecoverAsync(stream, stored ? former.Snapshot() : null);
        popups.Count.ShouldBe(1);

        // For a node that starts now, it is old.
        popups.Clear();
        var late = Started(new Ownership { [gained] = 4 });
        await late.RecoverAsync(stream, stored ? former.Snapshot() : null);
        late.Alarms.Count.ShouldBe(1);
        popups.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALM_U_154_A_system_event_nobody_handled_raises_its_alarm_once_after_the_replay()
    {
        SystemRule(Locked, "locked");
        SystemRule(Locked, "newer", _t0.AddMinutes(1));
        var missed = SysEvent(1, "identity.accountLocked", 1);

        var node = new Run(this);
        await node.RecoverAsync([missed]);
        await node.EventsAsync(missed);

        node.Alarms.ShouldBe([("locked", AlarmState.Active, 1)], "a rule created after the event does not raise for it");
        node.Written(2).Select(r => r.Envelope.Kind).ShouldBe(["alarm.raised"]);
    }

    [Fact]
    public async Task ALM_U_168_A_node_handles_the_system_rules_of_its_own_partitions_and_catches_up_on_a_gained_one()
    {
        var here = AlarmFunctions.SystemPartition(SystemRule(Locked, "here").Id);
        var tries = 0;
        AlarmRule other;
        do
        {
            other = SystemRule(Locked, "there" + ++tries, _t0.AddDays(-1));
        }
        while (AlarmFunctions.SystemPartition(other.Id) == here);
        var there = AlarmFunctions.SystemPartition(other.Id);
        var ownership = new Ownership { [here] = 1 };
        _partitions.Refuses = p => !ownership.OwnsPartition(p);
        var node = new Run(this, ownership);
        var first = SysEvent(1, "identity.accountLocked", 1);
        await node.RecoverAsync([]);
        await node.EventsAsync(first);
        node.Alarms.Select(a => a.Key).ShouldNotContain(other.Key);
        node.Alarms.ShouldContain(("here", AlarmState.Active, 1));

        // Another partition is gained: only it is replayed, and only it lacks the first event.
        ownership[there] = 7;
        await node.EventsAsync(SysEvent(2, "identity.accountLocked", 2));
        node.Alarms.Select(a => a.Key).ShouldNotContain(other.Key, "not live before its replay");
        await node.RecoverAsync([first, SysEvent(2, "identity.accountLocked", 2)]);
        node.Alarms.ShouldContain((other.Key, AlarmState.Active, 2));
        node.Alarms.ShouldContain(("here", AlarmState.Active, 2));

        // Lost while the event is on its way: no error, and the other partition goes on.
        _partitions.Refuses = p => p == there;
        _partitions.Refusing = () => ownership.Remove(there);
        await node.EventsAsync(SysEvent(3, "identity.accountLocked", 3));
        node.Alarms.ShouldContain(("here", AlarmState.Active, 3));

        // Lost and gained again between two events (another lease): the events are not handled before the replay.
        _partitions.Refuses = _ => false;
        ownership[there] = 9;
        await node.EventsAsync(SysEvent(4, "identity.accountLocked", 4));
        node.Alarms.ShouldContain((other.Key, AlarmState.Active, 2));
    }

    [Fact]
    public async Task ALM_U_169_A_queued_record_of_a_system_alarm_is_dropped_when_its_partition_went_to_another_node()
    {
        var ownership = new Ownership { [1] = 1, [2] = 1, [3] = 1 };
        var writer = new BlockedWriter();
        using var log = new GlobalSystemAlarmLog(writer, ownership);
        LogEnvelope[] records = [.. Enumerable.Range(1, 3).Select(i => SysEvent(i, "identity.accountLocked", i).Envelope)];
        for (var i = 0; i < records.Length; i++)
        {
            log.Append(i + 1, records[i]);
        }

        // The log is away when partition 1 is lost, and 2 is lost and gained again.
        ownership.Remove(1);
        ownership[2] = 5;
        await log.StartAsync(TestContext.Current.CancellationToken);
        (await writer.Written.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ShouldBe(records[2].Id);
        records.Select(r => log.WroteHere(r.Id)).ShouldBe([false, false, true], "a replay applies the next owner's record");
        await log.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The partitions a node holds, with the lease of each.</summary>
    [Fact]
    public async Task ALM_U_170_What_this_node_wrote_after_the_loaded_snapshot_of_a_gained_partition_is_replayed()
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var ownership = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        ownership.Gain(partition, 1);
        var stream = new SystemStream();
        using var log = new GlobalSystemAlarmLog(stream, ownership);
        var evaluators = new AlarmEvaluators(_h.NewEvaluator);
        var runtime = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, log);
        var processor = new SystemAlarmProcessor(_rules, evaluators, runtime, _partitions, ownership);
        using var worker = new SystemAlarmWorker(stream, stream, _runtime.Registry, processor, log, Microsoft.Extensions.Logging.Abstractions.NullLogger<SystemAlarmWorker>.Instance, ownership);
        Watchpoint.State.Contracts.ISnapshotParticipant[] participants = [new AlarmSnapshot(runtime, evaluators), new AlarmEvaluationSnapshot(evaluators, log)];
        await log.StartAsync(Ct);
        await worker.StartAsync(Ct);
        Alarm? Current() => runtime.Partitions.SelectMany(p => p.All).SingleOrDefault();

        // Held: an alarm, a snapshot, then an acknowledgement and a second event that this node writes itself.
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => Current()?.Count == 1 && stream.Count == 2, ct: Ct);
        var saved = participants.Select(p => p.Collect(partition).Upserts).ToList();
        runtime.Publish(new FakeEmitter(partition, _t0, []), runtime.Partition(partition).Acknowledge(Current()!.Id, _op, _t0.AddSeconds(2)).Value);
        stream.Add(SysEvent(0, "identity.accountLocked", 3).Envelope);
        await Eventually.UntilAsync(() => Current()?.Count == 2 && stream.Count == 5, ct: Ct);
        var expected = (Current()!.State, Current()!.Count, Current()!.AcknowledgedBy);

        // Lost, and gained again: the stored snapshot is the older one.
        ownership.Lose(partition);
        ownership.Gain(partition, 2);
        for (var i = 0; i < participants.Length; i++)
        {
            participants[i].Restore(partition, saved[i]);
            participants[i].RestoreCheckpoint(partition, 0);
        }

        await Eventually.UntilAsync(() => Current() is { } a && (a.State, a.Count, a.AcknowledgedBy) == expected, because: "the stream after the snapshot is applied to it", ct: Ct);
        await worker.StopAsync(Ct);
        await log.StopAsync(Ct);
    }

    [Fact]
    public async Task ALM_U_195_System_alarms_of_partitions_of_other_nodes_are_shown_and_never_written()
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var ownsA = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        var ownsB = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        ownsA.Gain(partition, 1);
        using var a = new SystemNode(this, stream, ownsA);
        await a.StartAsync();
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => a.Current?.Count == 1 && stream.Count == 2, ct: Ct);

        // B starts later: the alarm is there, without having been announced; what follows is announced.
        using var b = new SystemNode(this, stream, ownsB);
        await b.StartAsync();
        await Eventually.UntilAsync(() => b.Current?.Count == 1, ct: Ct);
        b.Announced.ShouldBeEmpty();
        stream.Add(SysEvent(0, "identity.accountLocked", 2).Envelope);
        await Eventually.UntilAsync(() => b.Current?.Count == 2 && stream.Count == 4, ct: Ct);
        b.Announced.ShouldBe(["alarm.occurred"]);

        // B gains the partition: the same alarm goes on there, once.
        ownsA.Lose(partition);
        ownsB.Gain(partition, 2);
        stream.Add(SysEvent(0, "identity.accountLocked", 3).Envelope);
        await Eventually.UntilAsync(() => a.Current?.Count == 3 && b.Current?.Count == 3, ct: Ct);
        stream.Count.ShouldBe(6, "three events, one record each");
        await a.StopAsync();
        await b.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALM_U_275_A_system_alarm_raised_while_a_node_starts_is_announced_there_once(bool interrupted)
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var ownsA = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        var ownsB = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        ownsA.Gain(partition, 1);
        using var a = new SystemNode(this, stream, ownsA);
        await a.StartAsync();
        await Eventually.UntilAsync(() => stream.Followers == 1, ct: Ct);

        // B has begun to start, and reads what is there only after the alarm was raised.
        var (before, after) = (new Gate(), new Gate());
        (stream.BeforeRead, stream.AfterRead) = (before, after);
        using var b = new SystemNode(this, stream, ownsB);
        await b.StartAsync();
        await before.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => stream.Count == 2, ct: Ct);
        before.Open();
        await after.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        if (interrupted)
        {
            // The start begins again before it is complete.
            ownsB.Gain((partition + 1) % Partitioning.PartitionCount, 1);
        }

        after.Open();
        stream.Add(SysEvent(0, "identity.accountLocked", 2).Envelope);
        await Eventually.UntilAsync(() => b.Current?.Count == 2 && stream.Count == 4, ct: Ct);

        b.Announced.Order().ShouldBe(["alarm.occurred", "alarm.raised"]);
        b.Raised.ShouldBe([b.Current!.Id]);
        await a.StopAsync();
        await b.StopAsync();
    }

    [Fact]
    public async Task ALM_U_276_A_system_alarm_of_another_node_is_announced_once_also_when_partitions_move_while_it_waits()
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var ownsA = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        var ownsB = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        ownsA.Gain(partition, 1);
        using var a = new SystemNode(this, stream, ownsA);
        var workers = new BusyPartitions(_partitions);
        using var b = new SystemNode(this, stream, ownsB, workers);
        await a.StartAsync();
        await b.StartAsync();
        await Eventually.UntilAsync(() => stream.Followers == 2, ct: Ct);

        workers.Hold();
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => workers.Queued == 1, ct: Ct);
        ownsB.Gain((partition + 1) % Partitioning.PartitionCount, 1);
        await Eventually.UntilAsync(() => workers.Queued == 2, because: "the record is read again", ct: Ct);
        workers.Release();
        stream.Add(SysEvent(0, "identity.accountLocked", 2).Envelope);
        await Eventually.UntilAsync(() => b.Current?.Count == 2 && stream.Count == 4, ct: Ct);

        b.Announced.Order().ShouldBe(["alarm.occurred", "alarm.raised"]);
        b.Raised.ShouldBe([b.Current!.Id]);
        await a.StopAsync();
        await b.StopAsync();
    }

    [Fact]
    public async Task ALM_U_277_What_a_node_announced_when_it_gained_a_partition_is_not_announced_again_when_it_loses_it()
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var ownsA = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        var ownsB = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        ownsA.Gain(partition, 1);
        using var a = new SystemNode(this, stream, ownsA);
        await a.StartAsync();
        await Eventually.UntilAsync(() => stream.Followers == 1, ct: Ct);
        var follow = new Gate();
        stream.BeforeFollow = follow;
        using var b = new SystemNode(this, stream, ownsB);
        await b.StartAsync();
        await follow.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => stream.Count == 2, ct: Ct);

        // B has not read it yet when it gains the partition; then the partition goes back.
        ownsA.Lose(partition);
        ownsB.Gain(partition, 2);
        await Eventually.UntilAsync(() => b.Raised.Count == 1, ct: Ct);
        ownsB.Lose(partition);
        follow.Open();
        ownsA.Gain(partition, 3);
        stream.Add(SysEvent(0, "identity.accountLocked", 2).Envelope);
        await Eventually.UntilAsync(() => b.Current?.Count == 2 && stream.Count == 4, ct: Ct);

        b.Announced.Order().ShouldBe(["alarm.occurred", "alarm.raised"]);
        b.Raised.ShouldBe([b.Current!.Id]);
        await a.StopAsync();
        await b.StopAsync();
    }

    [Fact]
    public async Task ALM_U_198_A_system_alarm_that_did_not_reach_the_stream_is_raised_once_by_the_next_node()
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var ownsA = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        var ownsB = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        ownsA.Gain(partition, 1);
        using var a = new SystemNode(this, stream, ownsA);
        using var b = new SystemNode(this, stream, ownsB);
        await a.StartAsync();
        await b.StartAsync();

        stream.Refuses = true;
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => a.Current?.Count == 1, ct: Ct);
        a.Raised.ShouldBeEmpty("the next owner would raise it again");
        ownsA.Lose(partition);
        await Eventually.UntilAsync(() => a.Current is null, because: "it is not in the stream", ct: Ct);
        stream.Refuses = false;
        ownsB.Gain(partition, 2);

        await Eventually.UntilAsync(() => a.Raised.Count == 1 && b.Raised.Count == 1, ct: Ct);
        stream.Add(SysEvent(0, "identity.accountLocked", 2).Envelope);
        await Eventually.UntilAsync(() => a.Current?.Count == 2 && b.Current?.Count == 2 && stream.Count == 4, ct: Ct);
        (a.Raised.Single(), b.Raised.Single()).ShouldBe((a.Current!.Id, b.Current!.Id));
        a.Current.Id.ShouldBe(b.Current.Id);
        await a.StopAsync();
        await b.StopAsync();
    }

    [Fact]
    public async Task ALM_U_206_An_action_on_a_system_alarm_is_confirmed_when_its_record_is_in_the_stream()
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var owns = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        owns.Gain(partition, 1);
        using var node = new SystemNode(this, stream, owns);
        await node.StartAsync();
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => node.Current?.Count == 1 && stream.Count == 2, ct: Ct);

        // The stream takes nothing: no answer. Then it does.
        stream.Refuses = true;
        var acknowledged = node.Act(partition, new AlarmAction(AlarmActionVerb.Acknowledge, [node.Current!.Id], _op));
        await Eventually.UntilAsync(() => stream.Refused > 1, ct: Ct);
        acknowledged.IsCompleted.ShouldBeFalse();
        stream.Refuses = false;
        (await acknowledged.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        stream.Count.ShouldBe(3);

        // The partition goes to another node before the record is written: not confirmed.
        stream.Refuses = true;
        var said = node.Act(partition, new AlarmAction(AlarmActionVerb.Comment, [node.Current!.Id], _op) { Text = "seen" });
        owns.Lose(partition);
        (await said.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeFalse();
        stream.Count.ShouldBe(3);
        await node.StopAsync();
    }

    [Fact]
    public async Task ALM_U_304_A_record_of_a_system_alarm_that_the_log_refuses_for_good_holds_up_no_other()
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream { RefusesForGood = kind => kind is "alarm.raised" or "alarm.acknowledged" };
        var owns = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        owns.Gain(partition, 1);
        var logger = new EventIds();
        var sink = new ScriptAlarmTests.Sink();
        await using var audit = new AlarmAudit(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AlarmAudit>.Instance, sink);
        using var node = new SystemNode(this, stream, owns, logger: logger, audit: audit);
        await node.StartAsync();

        // The raising is refused: the alarm stays visible.
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => logger.Ids.Count == 1 && node.Current is not null, ct: Ct);
        var raised = node.Current!;

        // An acknowledgement that is refused is not confirmed and not shown; the alarm is still there.
        (await node.Act(partition, new AlarmAction(AlarmActionVerb.Acknowledge, [raised.Id], _op)).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeFalse();
        await Eventually.UntilAsync(() => node.Current?.State == raised.State, ct: Ct);
        node.Current!.Id.ShouldBe(raised.Id);

        // What comes after them is written.
        (await node.Act(partition, new AlarmAction(AlarmActionVerb.Comment, [raised.Id], _op) { Text = "seen" }).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        stream.Count.ShouldBe(2);
        logger.Ids.ShouldBe([2661, 2661]);

        // A log that only does not answer is waited for, and nobody is told that something is lost.
        stream.RefusesForGood = null;
        stream.Refuses = true;
        var waits = node.Act(partition, new AlarmAction(AlarmActionVerb.Acknowledge, [raised.Id], _op));
        var behind = node.Act(partition, new AlarmAction(AlarmActionVerb.Comment, [raised.Id], _op) { Text = "door locked" });
        var refused = stream.Refused;
        await Eventually.UntilAsync(() => stream.Refused > refused, ct: Ct);
        waits.IsCompleted.ShouldBeFalse();
        logger.Ids.Count.ShouldBe(2);

        // It is back and refuses the acknowledgement. The comment behind it says the whole alarm: what is shown is what the log then has.
        stream.RefusesForGood = kind => kind == "alarm.acknowledged";
        stream.Refuses = false;
        (await waits.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeFalse();
        (await behind.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        logger.Ids.Count.ShouldBe(3);
        stream.Count.ShouldBe(3);
        node.Current!.State.ShouldBe(AlarmState.Acknowledged);
        stream.Last.Body.GetProperty("state").GetString().ShouldBe("acknowledged");

        // The audit knows what is in the log, and no acknowledgement that was refused.
        (await node.Act(partition, new AlarmAction(AlarmActionVerb.Shelve, [raised.Id], _op) { Text = "works", Duration = TimeSpan.FromHours(1) }).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        await Eventually.UntilAsync(() => !sink.Records.IsEmpty, ct: Ct);
        sink.Records.ShouldHaveSingleItem().Action.Value.ShouldBe("alarms.shelved");
        await node.StopAsync();
    }

    public static TheoryData<Exception> Unexpected => [new InvalidOperationException("test"), new ObjectDisposedException("test"), new IOException("test"), new TaskCanceledException("test")];

    [Theory]
    [MemberData(nameof(Unexpected), DisableDiscoveryEnumeration = true)]
    public async Task ALM_U_336_What_nobody_expected_from_the_log_ends_nothing_the_record_waits_and_is_written_with_the_one_after_it(Exception unexpected)
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var owns = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        owns.Gain(partition, 1);
        var logger = new EventIds();
        using var node = new SystemNode(this, stream, owns, logger: logger);
        await node.StartAsync();
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => stream.Count == 2, ct: Ct);
        var raised = node.Current!;

        stream.Throws = unexpected;
        var first = node.Act(partition, new AlarmAction(AlarmActionVerb.Acknowledge, [raised.Id], _op));
        var second = node.Act(partition, new AlarmAction(AlarmActionVerb.Comment, [raised.Id], _op) { Text = "seen" });
        (await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe([true, true]);
        stream.Count.ShouldBe(4);
        logger.Ids.ShouldBe([2662]);
        await node.StopAsync();
    }

    public static TheoryData<string> Passing => [PipelineErrors.LogUnavailableCode, PipelineErrors.FencedOutCode, PipelineErrors.PartitionNotOwnedCode];

    [Theory]
    [MemberData(nameof(Passing))]
    public async Task ALM_U_332_A_record_of_a_system_alarm_waits_for_what_passes_and_is_dropped_when_the_partition_goes(string code)
    {
        var rule = SystemRule(Locked, "locked");
        var partition = AlarmFunctions.SystemPartition(rule.Id);
        var stream = new SystemStream();
        var owns = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        owns.Gain(partition, 1);
        var logger = new EventIds();
        using var node = new SystemNode(this, stream, owns, logger: logger);
        await node.StartAsync();
        stream.Add(SysEvent(0, "identity.accountLocked", 1).Envelope);
        await Eventually.UntilAsync(() => stream.Count == 2, ct: Ct);
        var raised = node.Current!;
        Task<bool> Act(AlarmActionVerb verb) => node.Act(partition, new AlarmAction(verb, [raised.Id], _op) { Text = "seen" });

        // It waits, and is written when that is over.
        stream.RefusesWith = Error.Create(ErrorKind.Unavailable, code);
        stream.Refuses = true;
        var waits = Act(AlarmActionVerb.Comment);
        await Eventually.UntilAsync(() => stream.Refused > 0, ct: Ct);
        waits.IsCompleted.ShouldBeFalse();
        stream.Refuses = false;
        (await waits.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        logger.Ids.ShouldBeEmpty();

        // The partition goes meanwhile: the next owner has done it itself.
        stream.Refuses = true;
        var refused = stream.Refused;
        var dropped = Act(AlarmActionVerb.Acknowledge);
        await Eventually.UntilAsync(() => stream.Refused > refused, ct: Ct);
        owns.Lose(partition);
        (await dropped.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeFalse();
        logger.Ids.ShouldNotContain(2661);
        stream.Count.ShouldBe(3);
        await node.StopAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALM_U_333_An_alarm_without_a_device_that_the_log_refuses_for_good_is_answered_like_one_on_a_device(bool byScript)
    {
        var script = new ScriptCause(ScriptId.New(), null, 1);
        var automation = AutomationId.New();
        var alarm = byScript
            ? new AutomationAlarm(AlarmId.New(), null, null, "No visitors left", 300, null, UserId.New()) { Script = script, ScriptRule = "script.doors" }
            : new AutomationAlarm(AlarmId.New(), automation, AutomationRunId.New(), "No visitors left", 300, null, UserId.New());
        var partition = AutomationAlarmHandler.PartitionOf(alarm);
        var stream = new SystemStream { RefusesForGood = kind => kind == "alarm.raised" };
        var owns = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        owns.Gain(partition, 1);
        var logger = new EventIds();
        using var logs = new Watchpoint.Testing.Logging.LogCollector();
        using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(b => b.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        using var node = new SystemNode(this, stream, owns, logger: logger) { Raising = new Microsoft.Extensions.Logging.Logger<AutomationAlarmHandler>(factory) };
        await node.StartAsync();

        // The owner of the partition answers "done" and calls Refused (PIP-U-183): the alarm stays, and the log names who raised it.
        var answer = node.Ask(alarm);
        (await answer.Written!.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeFalse();
        answer.Refused!();
        await Eventually.UntilAsync(() => !logger.Ids.IsEmpty, ct: Ct);
        logger.Ids.ShouldBe([2661]);
        logs.WithEventId(2660).ShouldHaveSingleItem().RenderedMessage.ShouldContain(byScript ? $"script {script.Id.Value}" : $"automation {automation.Value}");
        await Eventually.UntilAsync(() => node.Current?.Id == alarm.Id, ct: Ct);

        // Asked again it is the same alarm, and not a second one.
        node.Ask(alarm).Body.ToArray().ShouldBe(answer.Body.ToArray());
        node.Current!.Count.ShouldBe(1);
        stream.Count.ShouldBe(0);
        await node.StopAsync();
    }

    [Fact]
    public async Task ALM_U_335_An_alarm_without_a_device_whose_partition_goes_in_that_moment_is_not_said_to_be_raised()
    {
        var alarm = new AutomationAlarm(AlarmId.New(), AutomationId.New(), AutomationRunId.New(), "No visitors left", 300, null, UserId.New());
        var partition = AutomationAlarmHandler.PartitionOf(alarm);
        var stream = new SystemStream();
        var owns = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        owns.Gain(partition, 1);
        var logger = new EventIds();
        using var node = new SystemNode(this, stream, owns, logger: logger);
        await node.StartAsync();

        // The worker still runs it, and the log already sees that the partition is gone.
        owns.Lose(partition);
        (await node.Ask(alarm).Written.ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeFalse("the next owner has to raise it");
        await Eventually.UntilAsync(() => !logger.Ids.IsEmpty, ct: Ct);
        logger.Ids.ShouldBe([2645]);
        stream.Count.ShouldBe(0);
        await node.StopAsync();
    }

    [Fact]
    public async Task ALM_U_293_What_a_script_does_to_an_alarm_without_a_device_is_in_the_audit_once_through_the_system_stream()
    {
        SystemRule(Locked, "locked");
        var alarm = new AutomationAlarm(AlarmId.New(), null, null, "No visitors left", 300, null, UserId.New()) { Script = new ScriptCause(ScriptId.New(), null, 1), ScriptRule = "script.doors" };
        var partition = AutomationAlarmHandler.PartitionOf(alarm);
        var stream = new SystemStream();
        var ownsA = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        var ownsB = new Watchpoint.Kernel.Testing.TestWorkOwnership();
        ownsA.Gain(partition, 1);
        var (sinkA, sinkB) = (new ScriptAlarmTests.Sink(), new ScriptAlarmTests.Sink());
        await using var auditA = new AlarmAudit(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AlarmAudit>.Instance, sinkA);
        await using var auditB = new AlarmAudit(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AlarmAudit>.Instance, sinkB);
        using var a = new SystemNode(this, stream, ownsA, audit: auditA);
        using var b = new SystemNode(this, stream, ownsB, audit: auditB);
        await a.StartAsync();
        await b.StartAsync();
        await Eventually.UntilAsync(() => stream.Followers == 2, ct: Ct);

        (await a.Raise(alarm).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        var script = new AlarmActor(alarm.Identity, null, ClientKind.Api) { Request = Guid.NewGuid(), Script = alarm.Script };
        (await a.Act(partition, new AlarmAction(AlarmActionVerb.Comment, [alarm.Id], script) { Text = "seen" }).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        (await a.Act(partition, new AlarmAction(AlarmActionVerb.Finish, [alarm.Id], script)).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        await Eventually.UntilAsync(() => sinkA.Records.Count == 4 && b.Announced.Count == 4, ct: Ct);
        string[] actions = ["alarms.raised", "alarms.commented", "alarms.acknowledged", "alarms.closed"];
        sinkA.Records.Select(r => r.Action.Value).ShouldBe(actions);
        sinkA.Records.ShouldAllBe(r => r.Actor.Kind == Watchpoint.Audit.Contracts.ActorKind.Script && r.CorrelationId == alarm.Id.Value && r.Objects.Count == 1);
        sinkB.Records.ShouldBeEmpty("it only shows what the other node did");

        // The next owner reads the stream: the same ids, which the audit stores once.
        ownsA.Lose(partition);
        ownsB.Gain(partition, 2);
        await Eventually.UntilAsync(() => sinkB.Records.Count == 4, ct: Ct);
        await a.StopAsync();
        await b.StopAsync();
        sinkB.Records.Select(r => r.RecordId).ShouldBe(sinkA.Records.Select(r => r.RecordId));
        sinkA.Records.Count.ShouldBe(4);
    }

    /// <summary>Keeps the ids of what is logged.</summary>
    private sealed class EventIds : Microsoft.Extensions.Logging.ILogger<GlobalSystemAlarmLog>
    {
        public System.Collections.Concurrent.ConcurrentQueue<int> Ids { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Ids.Enqueue(eventId.Id);
    }

    private sealed class SystemNode : IDisposable
    {
        private readonly GlobalSystemAlarmLog _log;
        private readonly SystemAlarmWorker _worker;
        private readonly AlarmRuntime _runtime;

        public SystemNode(SystemAlarmTests test, SystemStream stream, IWorkOwnership ownership, IAlarmPartitions? partitions = null,
            Microsoft.Extensions.Logging.ILogger<GlobalSystemAlarmLog>? logger = null, AlarmAudit? audit = null)
        {
            _log = new GlobalSystemAlarmLog(stream, ownership, logger);
            _runtime = new AlarmRuntime(test._rules, new AlarmRecordCodec(test._runtime.Registry), test._runtime.Registry, _log, audit: audit);
            _runtime.Transitioned += t => Announced.Add(t.Kind);
            _runtime.Raised += alarm => Raised.Add(alarm.Id);
            var processor = new SystemAlarmProcessor(test._rules, new AlarmEvaluators(test._h.NewEvaluator), _runtime, partitions ?? test._partitions, ownership);
            _worker = new SystemAlarmWorker(stream, stream, test._runtime.Registry, processor, _log,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SystemAlarmWorker>.Instance, ownership);
        }

        public System.Collections.Concurrent.ConcurrentBag<string> Announced { get; } = [];

        /// <summary>The alarms for which this node may show a popup.</summary>
        public System.Collections.Concurrent.ConcurrentBag<AlarmId> Raised { get; } = [];

        public Alarm? Current => _runtime.Partitions.SelectMany(p => p.All).SingleOrDefault();

        /// <summary>Does what a person asks for; ends with whether it is in the stream.</summary>
        public Task<bool> Act(int partition, AlarmAction action)
        {
            var request = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(action, AlarmJson.Info<AlarmAction>());
            return new AlarmActionHandler(_runtime, new AlarmActionRights(new FakeRights()), TimeProvider.System, _log)
                .Run(new FakeEmitter(partition, _t0, []), new PartitionOperation(Guid.NewGuid(), request)).Written.ShouldNotBeNull();
        }

        /// <summary>Raises what a script asks for; ends with whether it is in the stream.</summary>
        public Task<bool> Raise(AutomationAlarm alarm) => Ask(alarm).Written.ShouldNotBeNull();

        /// <summary>The same, with the whole answer.</summary>
        public PartitionOperationAnswer Ask(AutomationAlarm alarm) =>
            new AutomationAlarmHandler(_runtime, new FakeRights(), TimeProvider.System, _log, logger: Raising).Run(
                new FakeEmitter(AutomationAlarmHandler.PartitionOf(alarm), _t0, []),
                new PartitionOperation(alarm.Id.Value, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(alarm, AlarmJson.Info<AutomationAlarm>())))!;

        /// <summary>Where the raisings of automations and scripts are logged.</summary>
        public Microsoft.Extensions.Logging.ILogger<AutomationAlarmHandler>? Raising { get; init; }

        public async Task StartAsync()
        {
            await _log.StartAsync(Ct);
            await _worker.StartAsync(Ct);
        }

        public async Task StopAsync()
        {
            await _worker.StopAsync(Ct);
            await _log.StopAsync(Ct);
        }

        public void Dispose()
        {
            _worker.Dispose();
            _log.Dispose();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Workers that are busy: what a node shows of other nodes waits, also when nobody waits for it any more.</summary>
    private sealed class BusyPartitions(IAlarmPartitions inner) : IAlarmPartitions
    {
        private readonly Lock _gate = new();
        private readonly List<(Action Work, TaskCompletionSource Done)> _queued = [];
        private bool _busy;

        public int Queued
        {
            get
            {
                lock (_gate)
                {
                    return _queued.Count;
                }
            }
        }

        public void Hold()
        {
            lock (_gate)
            {
                _busy = true;
            }
        }

        public void Release()
        {
            lock (_gate)
            {
                _busy = false;
                foreach (var (work, done) in _queued)
                {
                    work();
                    done.SetResult();
                }
            }
        }

        public Task<T> RunAsync<T>(int partition, Func<IAlarmEmitter, T> work, CancellationToken ct) => inner.RunAsync(partition, work, ct);

        public Task RunLocalAsync(int partition, Action work, CancellationToken ct)
        {
            lock (_gate)
            {
                if (!_busy)
                {
                    work();
                    return Task.CompletedTask;
                }

                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _queued.Add((work, done));
                return done.Task.WaitAsync(ct);
            }
        }
    }

    /// <summary>The system stream in memory.</summary>
    private sealed class SystemStream : IEventLogWriter, IEventLogReader, ILogConsumerFactory
    {
        private readonly List<LogRecord> _records = [];
        private volatile bool _refuses;
        private int _refused;
        private int _followers;
        private TaskCompletionSource _added = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count
        {
            get
            {
                lock (_records)
                {
                    return _records.Count;
                }
            }
        }

        /// <summary>The newest record.</summary>
        public LogEnvelope Last
        {
            get
            {
                lock (_records)
                {
                    return _records[^1].Envelope;
                }
            }
        }

        public long Add(LogEnvelope envelope)
        {
            lock (_records)
            {
                _records.Add(new LogRecord(_records.Count + 1, envelope));
                _added.SetResult();
                _added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _records.Count;
            }
        }

        /// <summary>The stream takes no record of a node.</summary>
        public bool Refuses { get => _refuses; set => _refuses = value; }

        /// <summary>What it says then.</summary>
        public Error RefusesWith { get; set; } = PipelineErrors.LogUnavailable("test");

        /// <summary>What the next write throws, once.</summary>
        public Exception? Throws { get; set; }

        /// <summary>The kinds of records it will never take.</summary>
        public Func<string, bool>? RefusesForGood { get; set; }

        /// <summary>How often a node began to follow.</summary>
        public int Followers => Volatile.Read(ref _followers);

        /// <summary>How often it refused.</summary>
        public int Refused => Volatile.Read(ref _refused);

        public ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct)
        {
            if (Throws is { } thrown)
            {
                Throws = null;
                throw thrown;
            }

            if (RefusesForGood?.Invoke(record.Kind) == true)
            {
                throw new PipelineException(PipelineErrors.RecordInvalid(record.Id, "test"));
            }

            if (!_refuses)
            {
                return ValueTask.FromResult(Add(record));
            }

            Interlocked.Increment(ref _refused);
            throw new PipelineException(RefusesWith);
        }

        /// <summary>A gate before and after what a node reads at once, and one before it follows; open without one.</summary>
        public Gate? BeforeRead { get; set; }

        public Gate? AfterRead { get; set; }

        public Gate? BeforeFollow { get; set; }

        public ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct) => ValueTask.FromResult<LogStreamEnd?>(new LogStreamEnd(1, Count));

        public async IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            await Gate.PassAsync(BeforeRead, ct);
            foreach (var record in From(fromSequence))
            {
                ct.ThrowIfCancellationRequested();
                yield return record;
            }

            await Gate.PassAsync(AfterRead, ct);
        }

        public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(
            LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Gate.PassAsync(BeforeFollow, ct);
            Interlocked.Increment(ref _followers);
            var next = fromSequence ?? 1;
            while (true)
            {
                Task added;
                lock (_records)
                {
                    added = _added.Task;
                }

                var records = From(next);
                next += records.Count;
                yield return new LogFollowerBatch([.. records.Where(r => kindFilter.Count == 0 || kindFilter.Contains(r.Envelope.Kind))], next - 1);
                await added.WaitAsync(ct);
            }
        }

        public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

        private List<LogRecord> From(long sequence)
        {
            lock (_records)
            {
                return [.. _records.Where(r => r.Sequence >= sequence)];
            }
        }
    }

    /// <summary>Stops a node at a place until it is opened.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A node stands before it.</summary>
        public Task Reached => _reached.Task;

        public void Open() => _open.TrySetResult();

        public static Task PassAsync(Gate? gate, CancellationToken ct)
        {
            gate?._reached.TrySetResult();
            return gate?._open.Task.WaitAsync(ct) ?? Task.CompletedTask;
        }
    }

    private sealed class Ownership : Dictionary<int, ulong>, IWorkOwnership
    {
        public event Action<WorkOwnershipChange>? Changed
        {
            add { }
            remove { }
        }

        public bool IsClustered => true;

        public bool OwnsPartition(int partition) => ContainsKey(partition);

        public ulong? PartitionFence(int partition) => TryGetValue(partition, out var fence) ? fence : null;

        public bool OwnsConnection(ConnectionId connection) => false;

        public ulong? ConnectionFence(ConnectionId connection) => null;

        public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
        {
        }

        public void ReportFencedOut(int partition)
        {
        }
    }

    private sealed class BlockedWriter : IEventLogWriter
    {
        public TaskCompletionSource<Guid> Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct)
        {
            Written.TrySetResult(record.Id);
            return ValueTask.FromResult(1L);
        }
    }

    [Fact]
    public async Task ALM_U_134_A_system_event_raises_an_alarm_in_the_partition_of_the_rule_with_its_record_in_the_system_stream()
    {
        var rule = _h.Load(Harness.Rule(new RuleTrigger.OnEvent(["sysevent:identity.accountLocked"], null, new EndMode.Manual()), key: "std.system.accountLocked",
            scope: new RuleScope(System: true), priority: 600));
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
        var log = new CapturingLog();
        var runtime = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, log);
        var evaluators = new AlarmEvaluators(_h.NewEvaluator);
        var processor = new SystemAlarmProcessor(_rules, evaluators, runtime, _partitions);

        await processor.ReplayFromAsync(TestContext.Current.CancellationToken);
        await processor.CompleteReplayAsync(TestContext.Current.CancellationToken);
        _partitions.Ran.Clear();
        await processor.ProcessAsync(SysEvent(1, "identity.accountLocked", 0), false, TestContext.Current.CancellationToken);

        var partition = AlarmFunctions.SystemPartition(rule.Rule.Id);

        // The two rules of the automations are always there. By chance the rule of this test can share a partition with one of them.
        _partitions.Ran.Distinct().ShouldBe(AutomationRules.All.Select(r => AlarmFunctions.SystemPartition(r.Id)).Append(partition).Distinct(), ignoreOrder: true);
        var alarm = runtime.Partition(partition).All.ShouldHaveSingleItem();
        alarm.Source.Device.ShouldBeNull();
        alarm.State.ShouldBe(AlarmState.Active);
        alarm.Priority.ShouldBe(600);
        var record = log.Records.ShouldHaveSingleItem();
        record.P.ShouldBe(0);
        record.Dev.ShouldBeNull();
        record.Srv.ShouldBeNull();
        record.Validate(LogStream.Sys).IsSuccess.ShouldBeTrue();
        _partitions.Records.ShouldBeEmpty("a system alarm is not a follow-up of a device partition");

        await processor.ProcessAsync(SysEvent(2, "other.event", 1), false, TestContext.Current.CancellationToken);
        runtime.Partition(partition).All.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ALM_U_201_After_a_replaced_system_stream_its_events_count_again_and_alarms_stay()
    {
        var rule = _h.Load(Harness.Rule(new RuleTrigger.OnEvent(["sysevent:identity.accountLocked"], null, new EndMode.Manual()), key: "std.system.accountLocked",
            scope: new RuleScope(System: true), priority: 600));
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
        var runtime = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, new CapturingLog());
        var processor = new SystemAlarmProcessor(_rules, new AlarmEvaluators(_h.NewEvaluator), runtime, _partitions);
        await processor.ReplayFromAsync(Ct);
        await processor.CompleteReplayAsync(Ct);
        var partition = AlarmFunctions.SystemPartition(rule.Rule.Id);
        await processor.ProcessAsync(SysEvent(9, "identity.accountLocked", 0), false, Ct);
        runtime.Partition(partition).All.ShouldHaveSingleItem().Count.ShouldBe(1);

        await processor.OnLogReplacedAsync(2, Ct);
        await processor.ProcessAsync(SysEvent(3, "identity.accountLocked", 1), false, Ct); // a number that was in use before

        runtime.Partition(partition).All.ShouldHaveSingleItem().Count.ShouldBe(2);
    }
}
