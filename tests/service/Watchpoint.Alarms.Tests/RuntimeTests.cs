using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using AlarmActor = Watchpoint.Alarms.Contracts.AlarmActor;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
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

        await processor.ProcessAsync(new SysEventBody("identity.accountLocked", new Dictionary<string, Watchpoint.Kernel.Values.WpValue>()), _t0, false, TestContext.Current.CancellationToken);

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

        await processor.ProcessAsync(new SysEventBody("other.event", new Dictionary<string, Watchpoint.Kernel.Values.WpValue>()), _t0.AddSeconds(1), false, TestContext.Current.CancellationToken);
        runtime.Partition(partition).All.ShouldHaveSingleItem();
    }
}
