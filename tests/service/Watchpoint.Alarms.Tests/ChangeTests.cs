using System.Diagnostics;
using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>
/// Overrides, rule and device changes, maintenance, server outages, titles, the DTO, the timeline order, batch permissions and query
/// performance (spec ALM §4, §7, §10, §13; ALM-U-099…110).
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class ChangeTests : AlarmRig
{
    private static readonly RuleTrigger _heldOpen = new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\"");
    private static readonly RuleTrigger _forced = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());
    private readonly List<AlarmTransition> _transitions = [];

    public ChangeTests() => _runtime.Transitioned += _transitions.Add;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Reload(params AlarmRule[] rules)
    {
        _h.Reload(rules);
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
    }

    private Alarm RaiseOn(AlarmRuntime runtime, AlarmRule rule, DeviceId device, string cause = "event")
    {
        runtime.Handle(Emitter(device), [new AlarmRequest.Raise(rule.Id, device, _t0, false, rule.Priority, cause)]);
        return runtime.Partitions.SelectMany(p => p.All).Single(a => a.RuleId == rule.Id && a.Source.Device == device && a.IsOpen);
    }

    private List<string> Kinds(AlarmId id) => [.. _transitions.Where(t => t.Alarm.Id == id).Select(t => t.Kind)];

    private object? ReasonOfClose(AlarmId id) => _transitions.Last(t => t.Alarm.Id == id && t.Kind == "alarm.closed").Detail?["reason"];

    [Fact]
    public async Task ALM_U_099_Override_CRUD_validation()
    {
        using var service = new AlarmRuleService(new InMemoryAlarmRuleStore(), _h.Compiler, new RuleSet(), _h.Overrides);
        var rule = (await service.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct)).Value;
        var valid = new RuleOverride(Guid.Empty, rule.Id, new RuleScope(LocationsSubtree: [Ids.Floor]), false, 100, TimeSpan.FromSeconds(10), null, null, 0);
        (await service.SaveOverrideAsync(valid, create: true, Ct)).IsSuccess.ShouldBeTrue();

        async Task<IReadOnlyList<string>> Problems(RuleOverride o)
        {
            var result = await service.SaveOverrideAsync(o, create: true, Ct);
            result.Error.Code.Value.ShouldBe(AlarmErrors.OverrideInvalid);
            return [.. result.Error.FieldErrors.Select(f => $"{f.Path} {f.Code.Value}")];
        }

        (await Problems(valid with { AppliesTo = new RuleScope() })).ShouldBe(["/appliesTo " + AlarmErrors.OverrideScopeInvalid]);
        (await Problems(valid with { AppliesTo = new RuleScope(Types: [Ids.Door]) })).ShouldBe(["/appliesTo " + AlarmErrors.OverrideScopeInvalid]);
        (await Problems(valid with { AppliesTo = new RuleScope(Devices: [Ids.D1], Servers: [Ids.Server]) })).ShouldBe(["/appliesTo " + AlarmErrors.OverrideScopeInvalid]);
        (await Problems(valid with { AppliesTo = new RuleScope(System: true) })).ShouldBe(["/appliesTo " + AlarmErrors.OverrideScopeInvalid]);
        (await Problems(valid with { Priority = 0 })).ShouldBe(["/priority " + AlarmErrors.RulePriorityRange]);
        (await Problems(valid with { StartDelay = TimeSpan.FromHours(25), EndDelay = TimeSpan.FromSeconds(-1) }))
            .ShouldBe(["/startDelay " + AlarmErrors.RuleDelayRange, "/endDelay " + AlarmErrors.RuleDelayRange]);
        (await Problems(valid with { Procedure = ProcedureId.New() })).ShouldBe(["/procedure " + AlarmErrors.RuleProcedureUnknown]);
        (await service.SaveOverrideAsync(valid with { AppliesTo = new RuleScope(TagsAny: [Ids.Vip]) }, create: true, Ct)).IsSuccess.ShouldBeTrue();
        service.Overrides().Count.ShouldBe(2, "refused overrides are not stored");
    }

    [Fact]
    public void ALM_U_100_Rule_deletion_closes_its_open_alarms_with_a_system_reason()
    {
        var deleted = Load();
        var kept = Load("other");
        var a = Raise(deleted, Ids.D1);
        var b = Raise(kept, Ids.D2);

        new RuleSet().IsDeleted(deleted.Id).ShouldBeFalse("nothing is deleted before the rules are loaded");
        _rules.Replace(RuleIndex.Build([]), new HashSet<AlarmRuleId> { deleted.Id, kept.Id });
        Tick(Ids.D1, 5);
        Current(a.Id).IsOpen.ShouldBeTrue("a rule that fails to compile is not deleted");

        Reload(kept);
        Tick(Ids.D1, 10, recovering: true);
        Current(a.Id).IsOpen.ShouldBeTrue("not while the partition replays its log");
        Tick(Ids.D1, 10);
        Tick(Ids.D2, 10);

        Current(a.Id).State.ShouldBe(AlarmState.Closed);
        Current(a.Id).ClosedBy.ShouldBeNull();
        Kinds(a.Id).ShouldBe(["alarm.raised", "alarm.resolved", "alarm.closed"]);
        ReasonOfClose(a.Id).ShouldBe("ruleDeleted");
        Current(b.Id).IsOpen.ShouldBeTrue();

        // The evaluation state of the rule goes too.
        _h.Reload(deleted);
        _h.Devices.Position(Ids.D1, "heldOpen");
        var held = Harness.Rule(_heldOpen, key: "held");
        _h.Reload(held);
        _h.Evaluator.Process(Harness.State(Ids.D1)).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();
        _h.Reload();
        _h.Evaluator.Process(Harness.Tick(1));
        _h.Evaluator.Export().States.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_101_Rule_edits_apply_to_new_evaluations_and_open_alarms_keep_their_rule_version()
    {
        var rule = Load(priority: 400);
        var before = Raise(rule, Ids.D1);
        var edited = rule with { Version = rule.Version + 1, Priority = 200 };

        Reload(edited);
        Tick(Ids.D1, 10);
        var after = Raise(edited, Ids.D2, 200);

        Current(before.Id).IsOpen.ShouldBeTrue();
        Current(before.Id).RuleVersion.ShouldBe(rule.Version);
        Current(before.Id).Priority.ShouldBe(400);
        after.RuleVersion.ShouldBe(edited.Version);

        var h = new Harness();
        var held = Harness.Rule(_heldOpen, priority: 400);
        h.Reload(held);
        h.Devices.Position(Ids.D1, "heldOpen");
        h.Devices.Position(Ids.D2, "heldOpen");
        h.Evaluator.Process(Harness.State(Ids.D1)).OfType<AlarmRequest.Raise>().Single().Priority.ShouldBe(400);
        h.Reload(held with { Version = 2, Priority = 150 });
        h.Evaluator.Process(Harness.State(Ids.D2, 5)).OfType<AlarmRequest.Raise>().Single().Priority.ShouldBe(150);
    }

    [Fact]
    public void ALM_U_102_Rule_disable_resolves_its_state_based_alarms()
    {
        var held = Use(Harness.Rule(_heldOpen, key: "held"));
        var forced = Load("forced.rule");
        var state = RaiseOn(_runtime, held, Ids.D1, "state");
        var evented = Raise(forced, Ids.D2);

        Reload(held with { Enabled = false }, forced with { Enabled = false });
        Tick(Ids.D1, 10);
        Tick(Ids.D2, 10);

        Current(state.Id).State.ShouldBe(AlarmState.ActiveResolved);
        Current(state.Id).ConditionActive.ShouldBeFalse();
        Current(evented.Id).State.ShouldBe(AlarmState.Active, "an event alarm has no condition to end; the operator handles it");

        var h = new Harness();
        h.Reload(held);
        h.Devices.Position(Ids.D1, "heldOpen");
        h.Evaluator.Process(Harness.State(Ids.D1)).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();
        h.Reload(held with { Enabled = false });
        h.Evaluator.Process(Harness.Tick(5)).ShouldBeEmpty();
        h.Evaluator.Export().States.ShouldBeEmpty();
        h.Evaluator.Export().Open.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_103_Device_deleted_resolves_and_closes_its_alarms_with_a_reason()
    {
        var runtime = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, devices: _h.Facts);
        var transitions = new List<AlarmTransition>();
        runtime.Transitioned += transitions.Add;
        var rule = Load();
        var gone = RaiseOn(runtime, rule, Ids.D1);
        var stays = RaiseOn(runtime, rule, Ids.D2);

        _h.Facts.Devices.Remove(Ids.D1);
        runtime.Tick(Emitter(Ids.D1, 10));
        runtime.Tick(Emitter(Ids.D2, 10));

        runtime.Find(gone.Id)!.State.ShouldBe(AlarmState.Closed);
        transitions.Where(t => t.Alarm.Id == gone.Id).Select(t => (t.Kind, t.Detail?["reason"])).ShouldBe(
            [("alarm.raised", null), ("alarm.resolved", "deviceDeleted"), ("alarm.closed", "deviceDeleted")]);
        runtime.Find(stays.Id)!.IsOpen.ShouldBeTrue();

        var h = new Harness();
        h.Reload(Harness.Rule(_heldOpen));
        h.Devices.Position(Ids.D1, "heldOpen");
        h.Evaluator.Process(Harness.State(Ids.D1)).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();
        h.Facts.Devices.Remove(Ids.D1);
        h.Evaluator.Process(Harness.Tick(5)).ShouldBeEmpty();
        h.Evaluator.Export().States.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_104_Devices_in_maintenance_are_skipped_unless_the_rule_evaluates_in_maintenance()
    {
        var h = new Harness();
        var skip = h.Load(Harness.Rule(_heldOpen, key: "skip"));
        var evaluate = h.Load(Harness.Rule(_heldOpen, key: "evaluate") with { EvaluateInMaintenance = true });
        h.Facts.Devices[Ids.D1] = h.Facts.Devices[Ids.D1] with { Maintenance = true };
        h.Devices.Position(Ids.D1, "heldOpen");
        h.Devices.Position(Ids.D2, "heldOpen");

        h.Evaluator.Process(Harness.State(Ids.D1)).OfType<AlarmRequest.Raise>().Select(r => r.Rule).ShouldBe([evaluate.Rule.Id]);
        h.Evaluator.Process(Harness.State(Ids.D2)).OfType<AlarmRequest.Raise>().Select(r => r.Rule).ShouldBe([skip.Rule.Id, evaluate.Rule.Id], ignoreOrder: true);
        Harness.Rule(_forced).EvaluateInMaintenance.ShouldBeFalse("skipping is the default");
    }

    [Fact]
    public void ALM_U_105_Server_unavailable_leaves_health_to_the_server_without_a_device_flood()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnHealth([Connectivity.Offline], []), key: "r.offline"));
        h.Devices.ServerDown.UnionWith([Ids.D1, Ids.D2]);

        h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Offline, [], Ids.T0)).ShouldBeEmpty();
        h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D2, Connectivity.Offline, [], Ids.T0)).ShouldBeEmpty();
        h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D3, Connectivity.Offline, [], Ids.T0)).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();

        h.Devices.ServerDown.Clear();
        h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Offline, [], Ids.T0.AddSeconds(5))).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_106_Title_from_a_template_key_with_event_arguments()
    {
        var h = new Harness();
        var rule = Harness.Rule(_forced, key: "std.ac.door.forced") with
        {
            Display = new AlarmDisplay(TitleKey: "alarms.std.doorForced.title", TitleArgs: ["badge", "count", "missing"]),
        };
        h.Load(rule);
        var payload = new ExprObject().Set("badge", WpValue.String("B-1234")).Set("count", WpValue.Int(3));

        var raise = h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1, 0, payload)).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();
        raise.TitleArgs.ShouldNotBeNull().ShouldBe(new Dictionary<string, string> { ["badge"] = "B-1234", ["count"] = "3" }, ignoreOrder: true);

        var lifecycle = new AlarmLifecycle(0);
        var raised = lifecycle.Raise(new RaiseSpec(rule, TitleArgs: raise.TitleArgs), new AlarmSource(Ids.D1), 400, Ids.T0, Guid.Empty).Single();
        raised.Alarm.Title.Key.ShouldBe("alarms.std.doorForced.title");
        raised.Alarm.Title.Args["name"].ShouldBe("std.ac.door.forced");
        raised.Alarm.Title.Args["badge"].ShouldBe("B-1234");
        raised.Alarm.Title.Args["count"].ShouldBe("3");
        raised.Alarm.Title.Args["missing"].ShouldBeNull();

        // Replay rebuilds the title from the raised record.
        var replayed = new AlarmLifecycle(0);
        replayed.Replay(AlarmRecordCodec.Body(raised), rule, "alarm.raised");
        var title = replayed.Find(raised.Alarm.Id)!.Title;
        title.Key.ShouldBe(raised.Alarm.Title.Key);
        title.Args.ShouldBe(raised.Alarm.Title.Args, ignoreOrder: true);

        // Without a key: alarms.title with the rule name.
        new RaiseSpec(Harness.Rule(_forced, key: "plain")).Title.Key.ShouldBe("alarms.title");

        h.Compiler.Compile(rule with { Display = new AlarmDisplay(TitleKey: "Not a key") }).Problems.Select(p => p.Code).ShouldBe([AlarmErrors.RuleTitleInvalid]);
        h.Compiler.Compile(rule with { Display = new AlarmDisplay(TitleKey: "a.b", TitleArgs: ["name"]) }).Problems.Select(p => p.Code).ShouldBe([AlarmErrors.RuleTitleInvalid]);
    }

    [Fact]
    public async Task ALM_U_107_Alarm_DTO_JSON_shape()
    {
        var rule = Load(priority: 150);
        var alarm = Raise(rule, Ids.D1, 150);
        await _service.AcknowledgeAsync(alarm.Id, _op, Ct);
        var topic = new AlarmsTopic(_runtime, _query, _bands, new DiscardingNoticeSender());

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(topic.Dto(Current(alarm.Id), "en"), ApiJson.Options));
        var root = json.RootElement;

        root.EnumerateObject().Select(p => p.Name).ShouldBe(
        [
            "id", "ruleId", "ruleKey", "device", "state", "priority", "band", "titleKey", "titleArgs", "raisedAt", "lastOccurrenceAt", "count",
            "conditionActive", "acknowledgedAt", "acknowledgedBy", "ownerUser", "ownerGroup", "shelvedUntil", "procedureId", "escalationLevel", "removed",
            "louderSound", "acknowledgedByName", "ownerUserName", "ownerGroupName",
        ], ignoreOrder: true);
        root.GetProperty("id").GetGuid().ShouldBe(alarm.Id.Value);
        root.GetProperty("state").GetString().ShouldBe("acknowledged");
        root.GetProperty("band").GetString().ShouldBe("high");
        root.GetProperty("titleKey").GetString().ShouldBe("alarms.title");
        root.GetProperty("titleArgs").GetProperty("name").GetString().ShouldBe("forced");
        root.GetProperty("acknowledgedBy").GetGuid().ShouldBe(_op.User!.Value.Value);
        root.GetProperty("raisedAt").GetString().ShouldBe("2026-01-01T12:00:00.000Z");
    }

    [Fact]
    public async Task ALM_U_108_Timeline_orders_records_of_the_same_instant_as_they_happened()
    {
        // An immediate event alarm: raised and resolved at the same instant, then acknowledged and auto-closed at the same (later) instant.
        var rule = Load();
        var at = _t0.AddSeconds(-10);
        _runtime.Handle(Emitter(Ids.D1), [new AlarmRequest.Raise(rule.Id, Ids.D1, at, false, 400, "event"), new AlarmRequest.Resolve(rule.Id, Ids.D1, at, false)]);
        var alarm = _runtime.Partitions.SelectMany(p => p.All).Single();
        await _service.AcknowledgeAsync(alarm.Id, _op, Ct);

        var records = _partitions.Records.Where(r => r.Corr.Alarm == alarm.Id).ToList();
        records.Select(r => r.Kind).ShouldBe(["alarm.raised", "alarm.resolved", "alarm.acknowledged", "alarm.closed"]);

        // The history orders a timeline by (time, record id); ids compare as their text (PostgreSQL uuid order).
        records.OrderBy(r => r.Ts).ThenBy(r => r.Id.ToString(), StringComparer.Ordinal).Select(r => r.Kind)
            .ShouldBe(["alarm.raised", "alarm.resolved", "alarm.acknowledged", "alarm.closed"]);
        records.Select(r => r.Id).Distinct().Count().ShouldBe(4);

        // Ids stay deterministic (replay), and later sequences of one instant sort after earlier ones.
        AlarmRecordCodec.DeterministicId(alarm.Id, "alarm.closed", at, 1).ShouldBe(AlarmRecordCodec.DeterministicId(alarm.Id, "alarm.closed", at, 1));
        var ids = Enumerable.Range(0, 300).Select(i => AlarmRecordCodec.DeterministicId(AlarmId.New(), "alarm.raised", at, i).ToString()).ToList();
        ids.ShouldBe([.. ids.Order(StringComparer.Ordinal)]);
        Guid.Parse(ids[0]).Version.ShouldBe(7);
    }

    private sealed class ScopedPermissions(DeviceId allowed) : IAlarmPermissions
    {
        public bool Allows(AlarmActor actor, string permission, Alarm alarm) => alarm.Source.Device == allowed;

        public TimeSpan? MaxShelve(AlarmActor actor, Alarm alarm) => null;

        public bool MayCloseWithoutReport(AlarmActor actor, Alarm alarm) => false;
    }

    [Fact]
    public async Task ALM_U_109_Batch_acknowledge_checks_the_permission_per_alarm_scope()
    {
        var rule = Load();
        var inScope = Raise(rule, Ids.D1);
        var outOfScope = Raise(rule, Ids.D2);
        var service = new AlarmService(_runtime, new FakeOperations(new AlarmActionHandler(_runtime, TimeProvider.System), _partitions), new ScopedPermissions(Ids.D1), TimeProvider.System);

        var result = (await service.AcknowledgeManyAsync([inScope.Id, outOfScope.Id], _op, Ct)).Value;

        result.Items.Select(i => (i.Id, i.Error?.Code.Value)).ShouldBe([(inScope.Id, (string?)null), (outOfScope.Id, AlarmErrors.Forbidden)]);
        Current(inScope.Id).State.ShouldBe(AlarmState.Acknowledged);
        Current(outOfScope.Id).State.ShouldBe(AlarmState.Active);
    }

    [Fact]
    public void ALM_U_110_Filtering_10000_active_alarms_takes_under_20_ms()
    {
        var rule = Load(priority: 300);
        var template = Raise(rule, Ids.D1, 300);
        for (var i = 0; i < 10_000; i++)
        {
            var device = DeviceId.New();
            var alarm = template with { Id = AlarmId.New(), Source = new AlarmSource(device), Priority = 1 + (i % 1000), Partition = Partitioning.Of(device) };
            _runtime.Partition(alarm.Partition).Load(alarm);
        }

        var filter = new AlarmFilter(MinPriority: 100, MaxPriority: 600, States: [AlarmState.Active], Rules: [rule.Id]);
        var everything = new Scope();
        _query.GetActive(filter, everything);   // warm-up

        var best = TimeSpan.MaxValue;
        var count = 0;
        for (var run = 0; run < 5; run++)
        {
            var watch = Stopwatch.StartNew();
            count = _query.GetActive(filter, everything).Count;
            best = watch.Elapsed < best ? watch.Elapsed : best;
        }

        count.ShouldBeGreaterThan(4000);
        best.ShouldBeLessThan(TimeSpan.FromMilliseconds(20));
    }

    [Fact]
    public void ALM_U_190_History_and_recovery_keep_the_state_of_closed_and_shelved_alarms()
    {
        foreach (var state in Enum.GetValues<AlarmState>())
        {
            AlarmRecordCodec.State(state).ToString().ShouldBe(state.ToString());
            AlarmRecordCodec.State(AlarmRecordCodec.State(state)).ShouldBe(state);
        }

        var rule = Harness.Rule(_forced);
        var raised = new AlarmLifecycle(0).Raise(new RaiseSpec(rule), new AlarmSource(Ids.D1), 400, Ids.T0, Guid.Empty).Single();
        var closed = AlarmRecordCodec.Body(raised with { Alarm = raised.Alarm with { State = AlarmState.Closed, ClosedAt = Ids.T0.AddMinutes(1) } });
        var shelved = AlarmRecordCodec.Body(raised with { Alarm = raised.Alarm with { State = AlarmState.Shelved } });
        closed.State.ShouldBe(Watchpoint.History.Contracts.AlarmHistoryState.Closed);
        shelved.State.ShouldBe(Watchpoint.History.Contracts.AlarmHistoryState.Shelved);

        // Records of before T5.01c have the two names exchanged: read back, a closed alarm must not come back shelved.
        Replayed(closed).ShouldBe(AlarmState.Closed);
        Replayed(closed with { State = shelved.State }).ShouldBe(AlarmState.Closed);
        Replayed(shelved).ShouldBe(AlarmState.Shelved);
        Replayed(shelved with { State = closed.State }).ShouldBe(AlarmState.Shelved);

        AlarmState Replayed(Watchpoint.History.Contracts.AlarmTransitionBody body)
        {
            var lifecycle = new AlarmLifecycle(0);
            lifecycle.Replay(body, rule);
            return lifecycle.Find(raised.Alarm.Id)!.State;
        }
    }
}
