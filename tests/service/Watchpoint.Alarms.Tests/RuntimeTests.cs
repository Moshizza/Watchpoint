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
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Alarms.Tests;

internal sealed class FakeEmitter(int partition, DateTimeOffset now, List<LogEnvelope> records, bool recovering = false, List<SideEffect>? effects = null) : IAlarmEmitter
{
    public bool IsRecovering => recovering;

    public int Partition => partition;

    public DateTimeOffset Now => now;

    public void Emit(LogEnvelope record) => records.Add(record);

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

    public Task<T> RunAsync<T>(int partition, Func<IAlarmEmitter, T> work, CancellationToken ct)
    {
        Ran.Add(partition);
        return Task.FromResult(work(new FakeEmitter(partition, Now, Records, effects: Effects)));
    }
}

internal sealed class RecordingHook : IAlarmNotificationHook
{
    public List<AlarmNotification> Sent { get; } = [];

    public void Notify(AlarmNotification notification) => Sent.Add(notification);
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
        _service = new AlarmService(_runtime, _partitions, new FallbackAlarmPermissions(), new FixedTime(_t0));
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
    public async Task ALM_U_070_Fallback_permissions_limit_shelving_to_one_hour_and_need_an_authenticated_user()
    {
        var alarm = Raise(Load(), Ids.D1);

        (await _service.AcknowledgeAsync(alarm.Id, AlarmActor.System, TestContext.Current.CancellationToken)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        (await _service.ShelveAsync(alarm.Id, _op, TimeSpan.FromHours(2), "x", TestContext.Current.CancellationToken)).Error.Code.Value.ShouldBe(AlarmErrors.ShelveTooLong);
        (await _service.ShelveAsync(alarm.Id, _op, TimeSpan.FromHours(1), "x", TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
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

        public void Append(LogEnvelope record) => Records.Add(record);

        public bool WroteHere(Guid id) => Records.Any(r => r.Id == id);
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
    private sealed class Run(SystemAlarmTests test)
    {
        private readonly CapturingLog _written = new();
        private readonly AlarmEvaluators _evaluators = new(test._h.NewEvaluator);
        private AlarmRuntime? _runtime;
        private SystemAlarmProcessor? _processor;

        public AlarmRuntime Runtime => _runtime ??= new AlarmRuntime(test._rules, new AlarmRecordCodec(test._runtime.Registry), test._runtime.Registry, _written);

        public SystemAlarmProcessor Processor => _processor ??= new SystemAlarmProcessor(test._rules, _evaluators, Runtime, test._partitions);

        public List<(string Key, AlarmState State, int Count)> Alarms =>
            [.. Runtime.Partitions.SelectMany(p => p.All).OrderBy(a => a.RuleKey, StringComparer.Ordinal).Select(a => (a.RuleKey, a.State, a.Count))];

        public async Task EventsAsync(params LogRecord[] events)
        {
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

            var from = (await Processor.ReplayFromAsync(Ct))!.Value;
            foreach (var record in stream.Where(r => r.Sequence >= from))
            {
                await (record.Envelope.Kind == HistoryRecordKinds.SysEvent ? Processor.ProcessAsync(record, true, Ct) : Processor.ReplayAsync(record, Ct));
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
        var topic = new AlarmsTopic(node.Runtime, new AlarmQuery(node.Runtime, _h.Facts, _bands), _bands, new DiscardingNoticeSender());
        var client = new LiveClientModel(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);
        await using var subscription = (await topic.CreateAsync(new LiveOrderTests.User(), JsonDocument.Parse("{}").RootElement, null, client, ct)).Value;
        await subscription.StartAsync(ct);

        await node.RecoverAsync([raised, .. live.Written(2)]);

        await subscription.SettledAsync();
        client.View.Values.Cast<AlarmDto>().Select(a => a.RuleKey).ShouldBe(["locked", "locked.too"], ignoreOrder: true);
        client.Snapshots.ShouldBe(2, "one when the list was opened, one for the replay");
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
    public async Task ALM_U_134_A_system_event_raises_an_alarm_in_the_partition_of_the_rule_with_its_record_in_the_system_stream()
    {
        var rule = _h.Load(Harness.Rule(new RuleTrigger.OnEvent(["sysevent:identity.accountLocked"], null, new EndMode.Manual()), key: "std.system.accountLocked",
            scope: new RuleScope(System: true), priority: 600));
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
        var log = new CapturingLog();
        var runtime = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, log);
        var evaluators = new AlarmEvaluators(_h.NewEvaluator);
        var processor = new SystemAlarmProcessor(_rules, evaluators, runtime, _partitions);

        await processor.ProcessAsync(SysEvent(1, "identity.accountLocked", 0), false, TestContext.Current.CancellationToken);

        var partition = AlarmFunctions.SystemPartition(rule.Rule.Id);
        _partitions.Ran.ShouldBe([partition]);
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
}
