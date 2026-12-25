using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Trigger evaluation (spec ALM §5–§6, ALM-U-017…035, ALM-U-135).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class EvaluationTests
{
    private static readonly TimeSpan _min = TimeSpan.FromMinutes(1);

    private static List<AlarmRequest.Raise> Raises(IEnumerable<AlarmRequest> requests) => [.. requests.OfType<AlarmRequest.Raise>()];

    private static List<AlarmRequest.Resolve> Resolves(IEnumerable<AlarmRequest> requests) => [.. requests.OfType<AlarmRequest.Resolve>()];

    private static string ForcedKind => "doorPosition.forced";

    [Fact]
    public void ALM_U_017_OnEvent_raises_when_the_payload_condition_holds()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnEvent(["accessEvents.denied"], "event.payload.reason == \"badge\"", new EndMode.Manual())));

        var hit = h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, payload: new ExprObject().Set("payload.reason", WpValue.String("badge"))));
        var miss = h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 1, new ExprObject().Set("payload.reason", WpValue.String("pin"))));

        Raises(hit).ShouldHaveSingleItem().ShouldBeEquivalentTo(new AlarmRequest.Raise(rule.Rule.Id, Ids.D1, Ids.T0, false, 400, "event"));
        miss.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_018_OnEvent_with_a_rule_condition_on_device_state()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.Manual()), condition: "device.doorPosition.position == \"open\""));

        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1))).ShouldBeEmpty();
        h.Devices.Position(Ids.D1, "open");

        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 1))).ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_019_OnState_raises_while_true_and_resolves_when_false_honouring_the_delays()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "r.plain", scope: new RuleScope(Devices: [Ids.D1])));
        h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "r.delayed", scope: new RuleScope(Devices: [Ids.D2]),
            start: _min, end: _min));

        h.Devices.Position(Ids.D1, "heldOpen");
        Raises(h.Evaluator.Process(Harness.State(Ids.D1))).ShouldHaveSingleItem();
        h.Devices.Position(Ids.D1, "closed");
        Resolves(h.Evaluator.Process(Harness.State(Ids.D1, 5))).ShouldHaveSingleItem();

        // StartDelay: pending, raised by the tick once the delay has passed; a condition that ends first never raises.
        h.Devices.Position(Ids.D2, "heldOpen");
        h.Evaluator.Process(Harness.State(Ids.D2)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(30)).ShouldBeEmpty();
        Raises(h.Evaluator.Process(Harness.Tick(60))).ShouldHaveSingleItem();

        // EndDelay: a condition that comes back before the delay cancels the resolve.
        h.Devices.Position(Ids.D2, "closed");
        h.Evaluator.Process(Harness.State(Ids.D2, 70)).ShouldBeEmpty();
        h.Devices.Position(Ids.D2, "heldOpen");
        h.Evaluator.Process(Harness.State(Ids.D2, 100)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(200)).ShouldBeEmpty();
        h.Devices.Position(Ids.D2, "closed");
        h.Evaluator.Process(Harness.State(Ids.D2, 210)).ShouldBeEmpty();
        Resolves(h.Evaluator.Process(Harness.Tick(270))).ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_019_A_state_that_ends_before_the_start_delay_never_raises()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), start: _min));
        h.Devices.Position(Ids.D1, "heldOpen");
        h.Evaluator.Process(Harness.State(Ids.D1));
        h.Devices.Position(Ids.D1, "closed");
        h.Evaluator.Process(Harness.State(Ids.D1, 10));

        h.Evaluator.Process(Harness.Tick(120)).ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_135_A_rule_on_the_overall_state_is_evaluated_on_any_property_and_health_change()
    {
        // std.analog.threshold reads `device.overall`, which no property path names: it must still run when a property or health changes.
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnState("device.overall == \"alarm\""), key: "r.overall", scope: new RuleScope(Devices: [Ids.D1])));

        h.Devices.States[Ids.D1] = new ExprObject().Set("overall", WpValue.String("alarm"));
        Raises(h.Evaluator.Process(Harness.State(Ids.D1))).ShouldHaveSingleItem();
        h.Devices.States[Ids.D1] = new ExprObject().Set("overall", WpValue.String("normal"));
        Resolves(h.Evaluator.Process(Harness.State(Ids.D1, 5))).ShouldHaveSingleItem();
        h.Devices.States[Ids.D1] = new ExprObject().Set("overall", WpValue.String("alarm"));
        Raises(h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Online, ["sensor"], Ids.T0.AddSeconds(10)))).ShouldHaveSingleItem();

        // The device variable gives the summary STA computed, in the names of the standard library.
        var state = new DeviceState(Guid.CreateVersion7(), EntityKind.Device, new TypeRef(TypeId.FromTrusted("generic.analog-input"), SemVersion.Parse("1.0.0").Value),
            new Dictionary<PropertyPath, PropertyState>(), HealthState.Unknown, new StateSummary(OverallState.NormalActive, OverallState.NormalActive, null,
            new Dictionary<PropertyPath, Severity>()), false, new Dictionary<EventPath, LastEvent>(), 1, Ids.T0);
        new DeviceStateObject(state, null, null!, null!, Ids.T0).TryGetMember("overall", out var overall).ShouldBeTrue();
        overall.ShouldBe(WpValue.String("normalActive"));
    }

    [Fact]
    public void ALM_U_020_OnHealth_matches_connectivity_and_faults()
    {
        var h = new Harness();
        var offline = h.Load(Harness.Rule(new RuleTrigger.OnHealth([Connectivity.Offline], []), key: "r.offline"));
        var fault = h.Load(Harness.Rule(new RuleTrigger.OnHealth([], ["*"]), key: "r.fault"));
        var named = h.Load(Harness.Rule(new RuleTrigger.OnHealth([], ["battery"]), key: "r.battery"));

        var down = h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Offline, [], Ids.T0));
        var faulted = h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D2, Connectivity.Online, ["battery"], Ids.T0));
        var back = h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Online, [], Ids.T0.AddSeconds(5)));

        Raises(down).Select(r => r.Rule).ShouldBe([offline.Rule.Id]);
        Raises(faulted).Select(r => r.Rule).ShouldBe([fault.Rule.Id, named.Rule.Id], ignoreOrder: true);
        Resolves(back).Select(r => r.Rule).ShouldBe([offline.Rule.Id]);
        h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D3, Connectivity.Online, ["other"], Ids.T0)).Select(r => r.Rule).ShouldBe([fault.Rule.Id]);
    }

    [Fact]
    public void ALM_U_021_OnCount_per_device_within_the_window()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 3, _min, PerDevice: true, new EndMode.Immediate())));

        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 0)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D2, 1)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 2)).ShouldBeEmpty();
        var third = h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 3));

        Raises(third).ShouldHaveSingleItem().Source.ShouldBe(Ids.D1);
        third.OfType<AlarmRequest.Resolve>().ShouldHaveSingleItem("Immediate end");
        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 4)).ShouldBeEmpty("the window was cleared");
        rule.Rule.Id.ShouldBe(Raises(third)[0].Rule);
    }

    [Fact]
    public void ALM_U_022_OnCount_global_counts_across_devices()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 2, _min, PerDevice: false, new EndMode.Immediate())));

        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 0)).ShouldBeEmpty();
        var second = h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D2, 1));

        Raises(second).ShouldHaveSingleItem().Source.ShouldBe(Ids.D2, "the source is the device of the event that completed the count");
    }

    [Fact]
    public void ALM_U_023_OnCount_window_expires()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 3, _min, PerDevice: true, new EndMode.Immediate())));

        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 0));
        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 30));

        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 100)).ShouldBeEmpty("the first two left the window");
        Raises(h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 110))).ShouldBeEmpty();
        Raises(h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 120))).ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_126_Replayed_events_raise_no_event_alarm_but_state_triggers_still_evaluate()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.Manual()), key: "r.event"));
        h.Load(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 2, _min, PerDevice: true, new EndMode.Immediate()), key: "r.count"));
        h.Load(Harness.Rule(Sequence(true, 30, Step("doorPosition.opened"), Step("accessEvents.denied")), key: "r.sequence"));
        h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "r.state"));

        // A remote host replays what it buffered long ago: journaled, but no event, count or sequence alarm.
        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 0, replayed: true)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("doorPosition.opened", Ids.D1, 1, replayed: true)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 2, replayed: true)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 3, replayed: true)).ShouldBeEmpty();

        // Replayed events do not count towards a later live count either; live events still raise.
        h.Evaluator.Process(Harness.Event("accessEvents.denied", Ids.D1, 4)).ShouldBeEmpty();
        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 5))).ShouldHaveSingleItem();

        // The state the replay leaves still raises a state alarm.
        h.Devices.Position(Ids.D1, "heldOpen");
        Raises(h.Evaluator.Process(Harness.State(Ids.D1, 6))).ShouldHaveSingleItem();
    }

    private static RuleTrigger.OnSequence Sequence(bool sameDevice = true, int within = 30, params SequenceStep[] steps) =>
        new(steps, TimeSpan.FromSeconds(within), sameDevice, new EndMode.Immediate());

    private static SequenceStep Step(string kind, bool absent = false) => new([kind], null, absent);

    [Fact]
    public void ALM_U_024_OnSequence_same_device_within_the_window()
    {
        var h = new Harness();
        h.Load(Harness.Rule(Sequence(true, 30, Step("doorPosition.opened"), Step(ForcedKind))));

        h.Evaluator.Process(Harness.Event("doorPosition.opened", Ids.D1, 0)).ShouldBeEmpty();
        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 10))).ShouldHaveSingleItem().Cause.ShouldBe("sequence");

        h.Evaluator.Process(Harness.Event("doorPosition.opened", Ids.D1, 100));
        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D2, 105)).ShouldBeEmpty("another device does not advance a same-device sequence");
    }

    [Fact]
    public void ALM_U_025_OnSequence_with_an_Absent_step()
    {
        var h = new Harness();
        h.Load(Harness.Rule(Sequence(true, 10, Step("doorPosition.opened"), Step("accessEvents.granted", absent: true), Step(ForcedKind)), key: "r.middle"));

        // "forced, and no granted since it was opened".
        h.Evaluator.Process(Harness.Event("doorPosition.opened", Ids.D1, 0));
        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 5))).ShouldHaveSingleItem();

        h.Evaluator.Process(Harness.Event("doorPosition.opened", Ids.D1, 100));
        h.Evaluator.Process(Harness.Event("accessEvents.granted", Ids.D1, 102));
        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 105)).ShouldBeEmpty("a granted access between the steps breaks the sequence");
    }

    [Fact]
    public void ALM_U_025_An_Absent_step_at_the_end_completes_when_the_window_closes()
    {
        var h = new Harness();
        h.Load(Harness.Rule(Sequence(true, 10, Step(ForcedKind), Step("doorPosition.closedAgain", absent: true))));

        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 0)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(5)).ShouldBeEmpty();
        var raised = h.Evaluator.Process(Harness.Tick(11));
        Raises(raised).ShouldHaveSingleItem().At.ShouldBe(Ids.T0.AddSeconds(10));

        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 100));
        h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D1, 103));
        h.Evaluator.Process(Harness.Tick(120)).ShouldBeEmpty("the awaited absence did not hold");
    }

    [Fact]
    public void ALM_U_026_OnSequence_timeout_resets()
    {
        var h = new Harness();
        h.Load(Harness.Rule(Sequence(true, 30, Step("doorPosition.opened"), Step(ForcedKind))));

        h.Evaluator.Process(Harness.Event("doorPosition.opened", Ids.D1, 0));

        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 40)).ShouldBeEmpty("the window closed at 30 s");
        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 41)).ShouldBeEmpty("and the sequence restarted from its first step");
    }

    [Fact]
    public void ALM_U_027_EndMode_Immediate_resolves_right_after_raising()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.Immediate())));

        var requests = h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1));

        requests.Select(r => r.GetType()).ShouldBe([typeof(AlarmRequest.Raise), typeof(AlarmRequest.Resolve)]);
        requests.ShouldAllBe(r => r.Rule == rule.Rule.Id && r.Source == Ids.D1);
    }

    [Fact]
    public void ALM_U_028_EndMode_OnEvent_resolves_the_open_alarm_of_the_same_source()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.OnEvent(["doorPosition.closedAgain"]))));

        h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D1)).ShouldBeEmpty("nothing is open");
        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1, 1))).ShouldHaveSingleItem();
        h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D2, 2)).ShouldBeEmpty("another device's alarm is not open");
        Resolves(h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D1, 3))).ShouldHaveSingleItem();
        h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D1, 4)).ShouldBeEmpty("resolved once");
    }

    [Fact]
    public void ALM_U_029_EndMode_OnCondition_resolves_when_the_condition_holds_on_the_device()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.OnCondition("device.doorPosition.position == \"closed\""))));
        h.Devices.Position(Ids.D1, "forced");

        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1))).ShouldHaveSingleItem();
        h.Devices.Position(Ids.D1, "open");
        h.Evaluator.Process(Harness.State(Ids.D1, 1)).ShouldBeEmpty();
        h.Devices.Position(Ids.D1, "closed");

        Resolves(h.Evaluator.Process(Harness.State(Ids.D1, 2))).ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_030_EndMode_Manual_never_resolves()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.Manual())));

        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1)).OfType<AlarmRequest.Resolve>().ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D1, 1)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.State(Ids.D1, 2)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(3600)).ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_031_A_run_time_error_counts_as_false_and_is_counted()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.Manual()), condition: "1 / 0 > 1"));

        var requests = h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1));

        requests.ShouldBeEmpty();
        h.Evaluator.EvaluationErrors.ShouldBe(1);
        h.Errors.ShouldHaveSingleItem().Rule.ShouldBe(rule.Rule.Id);
    }

    [Fact]
    public void ALM_U_032_linkedState_function_for_an_intrusion_zone_rule()
    {
        var h = new Harness();
        h.Facts.Add(Ids.D3, Ids.Root, type: Ids.Zone);
        h.Load(Harness.Rule(new RuleTrigger.OnEvent(["zoneInput.activated"], null, new EndMode.Manual()), scope: new RuleScope(Types: [Ids.Zone]),
            condition: "\"full\" in linkedState(\"memberOf\", \"armable.armState\") || \"partial\" in linkedState(\"memberOf\", \"armable.armState\")"));

        h.Devices.Linked[(Ids.D3, "memberOf", "armable.armState")] = [WpValue.String("disarmed")];
        h.Evaluator.Process(Harness.Event("zoneInput.activated", Ids.D3)).ShouldBeEmpty();

        h.Devices.Linked[(Ids.D3, "memberOf", "armable.armState")] = [WpValue.String("partial")];
        Raises(h.Evaluator.Process(Harness.Event("zoneInput.activated", Ids.D3, 1))).ShouldHaveSingleItem();
        h.Errors.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_033_System_scope_rules_follow_system_events_and_live_in_the_partition_of_the_rule()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnEvent(["sysevent:identity.accountLocked"], null, new EndMode.Manual()), key: "std.system.accountLocked",
            scope: new RuleScope(System: true), priority: 600));
        var deviceRule = h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.Manual()), key: "r.device"));

        var raised = Raises(h.Evaluator.Process(Harness.Event("sysevent:identity.accountLocked", null)));

        raised.ShouldHaveSingleItem().Source.ShouldBeNull();
        raised[0].Priority.ShouldBe(600);
        AlarmFunctions.SystemPartition(rule.Rule.Id).ShouldBe(Partitioning.Of(rule.Rule.Id.Value));
        AlarmFunctions.SystemPartition(rule.Rule.Id).ShouldBeInRange(0, Partitioning.PartitionCount - 1);
        h.Evaluator.Process(Harness.Event(ForcedKind, null)).ShouldBeEmpty("a device rule needs a device");
        h.Evaluator.Process(Harness.Event("sysevent:identity.accountLocked", Ids.D1, 1)).ShouldBeEmpty("a system rule has no device");
        deviceRule.ShouldNotBeNull();
    }

    [Fact]
    public void ALM_U_034_Replay_gives_the_same_requests_and_marks_them_as_replays()
    {
        var inputs = new List<AlarmInput>
        {
            Harness.Event(ForcedKind, Ids.D1, 0),
            Harness.Event("accessEvents.denied", Ids.D1, 1),
            Harness.Event("accessEvents.denied", Ids.D1, 2),
            Harness.State(Ids.D2, 3),
            Harness.Tick(70),
        };

        List<AlarmRequest> Run(bool replay)
        {
            var h = new Harness();
            h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.OnEvent(["doorPosition.closedAgain"])), key: "r.one"));
            h.Load(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 2, _min, true, new EndMode.Immediate()), key: "r.two"));
            h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "r.three", start: TimeSpan.FromSeconds(10)));
            h.Devices.Position(Ids.D2, "heldOpen");
            var evaluator = h.NewEvaluator();
            return [.. inputs.SelectMany(i => evaluator.Process(replay ? i with { Replay = true } : i))];
        }

        var live = Run(false);
        var again = Run(false);
        var replayed = Run(true);

        live.Count.ShouldBeGreaterThan(2);
        live.Select(Describe).ShouldBe(again.Select(Describe), "same inputs, same requests");
        replayed.Select(Describe).ShouldBe(live.Select(Describe));
        live.ShouldAllBe(r => !r.Replay);
        replayed.ShouldAllBe(r => r.Replay, "a replay produces requests that must not run actions");
    }

    private static string Describe(AlarmRequest r) => r switch
    {
        AlarmRequest.Raise raise => $"raise {raise.Source} {raise.At:O} {raise.Priority} {raise.Cause}",
        AlarmRequest.Resolve resolve => $"resolve {resolve.Source} {resolve.At:O}",
        _ => string.Empty,
    };

    [Fact]
    public void ALM_U_035_A_disabled_device_is_not_evaluated()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnEvent([ForcedKind], null, new EndMode.Manual()), key: "r.event"));
        h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "r.state"));
        h.Facts.Add(Ids.D1, Ids.Room, [Ids.Floor, Ids.Root], enabled: false);
        h.Devices.Position(Ids.D1, "heldOpen");

        h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D1)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.State(Ids.D1, 1)).ShouldBeEmpty();
        Raises(h.Evaluator.Process(Harness.Event(ForcedKind, Ids.D2, 2))).ShouldHaveSingleItem();
    }
}
