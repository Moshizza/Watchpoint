using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Rule validation, scope, index and overrides (spec ALM §4, ALM-U-001…016).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class RuleTests
{
    private static readonly RuleTrigger.OnEvent _forced = new(["doorPosition.forced"], null, new EndMode.Immediate());

    private static IReadOnlyList<string> Codes(RuleCompilation c) => [.. c.Problems.Select(p => p.Code)];

    [Fact]
    public void ALM_U_001_Empty_scope_is_rejected()
    {
        var result = new Harness().Compiler.Compile(Harness.Rule(_forced, scope: new RuleScope()));

        Codes(result).ShouldContain(AlarmErrors.RuleScopeEmpty);
        result.Problems.Single(p => p.Code == AlarmErrors.RuleScopeEmpty).Path.ShouldBe("/scope");
        result.Compiled.ShouldBeNull();
    }

    [Fact]
    public void ALM_U_002_CEL_diagnostics_carry_paths()
    {
        var h = new Harness();

        var state = h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"nonsense\"")));
        var condition = h.Compiler.Compile(Harness.Rule(_forced, condition: "device.doorPosition.position +"));
        var notBool = h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnState("1 + 2")));

        state.Problems.ShouldContain(p => p.Code == AlarmErrors.RuleExpressionInvalid && p.Path == "/trigger/condition" && p.Args.ContainsKey("code"));
        condition.Problems.ShouldContain(p => p.Code == AlarmErrors.RuleExpressionInvalid && p.Path == "/condition");
        notBool.Problems.ShouldContain(p => p.Path == "/trigger/condition");
    }

    [Fact]
    public void ALM_U_003_Unknown_event_kind_calendar_and_procedure_are_rejected()
    {
        var h = new Harness();
        var rule = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.nope"], null, new EndMode.Immediate())) with
        {
            ActiveCalendar = "no-such-calendar",
            Procedure = ProcedureId.New(),
        };

        var result = h.Compiler.Compile(rule);

        Codes(result).ShouldBe([AlarmErrors.RuleCalendarUnknown, AlarmErrors.RuleProcedureUnknown, AlarmErrors.RuleEventKindUnknown], ignoreOrder: true);
        result.Problems.Single(p => p.Code == AlarmErrors.RuleEventKindUnknown).Path.ShouldBe("/trigger/kinds/0");
    }

    [Fact]
    public void ALM_U_004_Count_and_sequence_bounds_and_the_position_of_an_Absent_step()
    {
        var h = new Harness();
        var seconds = TimeSpan.FromSeconds(10);
        var step = new SequenceStep(["doorPosition.forced"], null, false);
        var absent = new SequenceStep(["accessEvents.granted"], null, true);

        Codes(h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 1, seconds, true, new EndMode.Immediate())))).ShouldContain(AlarmErrors.RuleCountRange);
        Codes(h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 1001, seconds, true, new EndMode.Immediate())))).ShouldContain(AlarmErrors.RuleCountRange);
        Codes(h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnSequence([step], seconds, true, new EndMode.Immediate())))).ShouldContain(AlarmErrors.RuleStepsRange);
        Codes(h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnSequence([step, step, step, step, step, step], seconds, true, new EndMode.Immediate())))).ShouldContain(AlarmErrors.RuleStepsRange);
        Codes(h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnSequence([absent, step], seconds, true, new EndMode.Immediate())))).ShouldContain(AlarmErrors.RuleAbsentPosition);
        Codes(h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnSequence([step, absent, absent], seconds, true, new EndMode.Immediate())))).ShouldContain(AlarmErrors.RuleAbsentPosition);
        h.Compiler.Compile(Harness.Rule(new RuleTrigger.OnSequence([step, absent], seconds, true, new EndMode.Immediate()))).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData("std.ac.door.forced", true)]
    [InlineData("a1", true)]
    [InlineData("std.ac.door.heldOpen", true)]
    [InlineData("A.rule", false)]
    [InlineData("1abc", false)]
    [InlineData("a", false)]
    [InlineData("has space", false)]
    public void ALM_U_005_Rule_key_pattern(string key, bool valid)
    {
        var result = new Harness().Compiler.Compile(Harness.Rule(_forced, key: key));

        Codes(result).Contains(AlarmErrors.RuleKeyInvalid).ShouldBe(!valid);
    }

    [Fact]
    public void ALM_U_005_Rule_key_must_be_unique()
    {
        var result = new Harness().Compiler.Compile(Harness.Rule(_forced, key: "taken.key"), new HashSet<string> { "taken.key" });

        Codes(result).ShouldContain(AlarmErrors.RuleKeyDuplicate);
    }

    [Fact]
    public void ALM_U_006_Scope_types_include_descendants()
    {
        var h = new Harness();
        h.Facts.Add(Ids.D3, Ids.Root, type: Ids.Zone, category: Watchpoint.Model.Documents.Category.Intrusion);

        // D1 is a door, and a door is an access point (IsA).
        h.Scope.Matches(new RuleScope(Types: [Ids.AccessPoint]), Ids.D1).ShouldBeTrue();
        h.Scope.Matches(new RuleScope(Types: [Ids.Door]), Ids.D1).ShouldBeTrue();
        h.Scope.Matches(new RuleScope(Types: [Ids.Zone]), Ids.D1).ShouldBeFalse();
        h.Scope.Matches(new RuleScope(Types: [Ids.Zone]), Ids.D3).ShouldBeTrue();
    }

    [Fact]
    public void ALM_U_007_Scope_location_subtree_servers_and_tag_combinations()
    {
        var h = new Harness();
        var other = ServerId.From(Guid.NewGuid());
        h.Facts.Add(Ids.D3, Ids.Root, tags: [Ids.Vip, Ids.Public], server: other);

        h.Scope.Matches(new RuleScope(LocationsSubtree: [Ids.Floor]), Ids.D1).ShouldBeTrue("D1 is in a room of the floor");
        h.Scope.Matches(new RuleScope(LocationsSubtree: [Ids.Room]), Ids.D2).ShouldBeFalse();
        h.Scope.Matches(new RuleScope(Servers: [other]), Ids.D3).ShouldBeTrue();
        h.Scope.Matches(new RuleScope(Servers: [other]), Ids.D1).ShouldBeFalse();
        h.Scope.Matches(new RuleScope(TagsAll: [Ids.Vip, Ids.Public]), Ids.D3).ShouldBeTrue();
        h.Scope.Matches(new RuleScope(TagsAll: [Ids.Vip, Ids.Public]), Ids.D2).ShouldBeFalse();
        h.Scope.Matches(new RuleScope(TagsAny: [Ids.Vip, Ids.Public]), Ids.D2).ShouldBeTrue();
        h.Scope.Matches(new RuleScope(TagsAny: [Ids.Vip, Ids.Public], TagsExclude: [Ids.Public]), Ids.D3).ShouldBeFalse();
        h.Scope.Matches(new RuleScope(Types: [Ids.Door], LocationsSubtree: [Ids.Floor], TagsAny: [Ids.Public]), Ids.D1).ShouldBeTrue("lists are ANDed");
        h.Scope.Matches(new RuleScope(Types: [Ids.Door], LocationsSubtree: [Ids.Floor], TagsAny: [Ids.Vip]), Ids.D1).ShouldBeFalse();
    }

    [Fact]
    public void ALM_U_008_Scope_membership_is_recomputed_when_the_registry_changes()
    {
        var h = new Harness();
        var scope = new RuleScope(TagsAny: [Ids.Vip]);
        h.Scope.Matches(scope, Ids.D1).ShouldBeFalse();

        h.Facts.Add(Ids.D1, Ids.Room, [Ids.Floor, Ids.Root], [Ids.Vip]);
        h.Scope.Matches(scope, Ids.D1).ShouldBeFalse("cached until the registry revision changes");
        h.Facts.Revision++;

        h.Scope.Matches(scope, Ids.D1).ShouldBeTrue();
    }

    [Fact]
    public void ALM_U_009_Event_index_returns_only_relevant_rules()
    {
        var h = new Harness();
        var forced = h.Load(Harness.Rule(_forced, key: "r.forced"));
        var denied = h.Load(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 3, TimeSpan.FromMinutes(1), true, new EndMode.Immediate()), key: "r.denied"));
        var seq = h.Load(Harness.Rule(new RuleTrigger.OnSequence([new(["accessEvents.granted"], null, false), new(["doorPosition.forced"], null, false)], TimeSpan.FromSeconds(30), true,
            new EndMode.OnEvent(["doorPosition.closedAgain"])), key: "r.seq"));
        var index = RuleIndex.Build([forced, denied, seq]);

        index.ForEvent("doorPosition.forced").ShouldBe([forced, seq], ignoreOrder: true);
        index.ForEvent("accessEvents.denied").ShouldBe([denied]);
        index.ForEvent("doorPosition.closedAgain").ShouldBe([seq], "an end event is indexed too");
        index.ForEvent("zoneInput.activated").ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_010_Property_index_follows_referenced_properties()
    {
        var h = new Harness();
        var position = h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "r.held"));
        var tamper = h.Load(Harness.Rule(new RuleTrigger.OnState("device.tamper.tampered"), key: "r.tamper"));
        var index = RuleIndex.Build([position, tamper]);

        index.ForProperty(PropertyPath.Parse("doorPosition.position").Value).ShouldBe([position]);
        index.ForProperty(PropertyPath.Parse("tamper.tampered").Value).ShouldBe([tamper]);
        index.ForProperty(PropertyPath.Parse("other.value").Value).ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_011_Health_index()
    {
        var h = new Harness();
        var offline = h.Load(Harness.Rule(new RuleTrigger.OnHealth([Connectivity.Offline], []), key: "r.offline"));
        var viaCondition = h.Load(Harness.Rule(_forced, key: "r.cond", condition: "device.health.connectivity == \"online\""));
        var plain = h.Load(Harness.Rule(new RuleTrigger.OnState("device.tamper.tampered"), key: "r.plain"));

        var index = RuleIndex.Build([offline, viaCondition, plain]);

        index.HealthRules.ShouldBe([offline, viaCondition]);
    }

    [Fact]
    public void ALM_U_012_Time_dependent_rules_are_flagged()
    {
        var h = new Harness();
        var gated = h.Load(Harness.Rule(_forced, key: "r.gated") with { ActiveCalendar = "office-hours" });
        var now = h.Load(Harness.Rule(new RuleTrigger.OnState("now > timestamp(\"2026-01-01T00:00:00Z\")"), key: "r.now"));
        var calendar = h.Load(Harness.Rule(new RuleTrigger.OnState("inSchedule(\"night\")"), key: "r.cal"));
        var plain = h.Load(Harness.Rule(_forced, key: "r.plain"));

        var index = RuleIndex.Build([gated, now, calendar, plain]);

        index.TimeRules.ShouldBe([gated, now, calendar]);
    }

    [Fact]
    public void ALM_U_013_Override_precedence_is_device_then_tag_then_deepest_location()
    {
        var h = new Harness();
        var rule = Harness.Rule(_forced);
        h.Overrides.SetOverrides(
        [
            new RuleOverride(Guid.NewGuid(), rule.Id, new RuleScope(LocationsSubtree: [Ids.Root]), null, 500, null, null, null, 1),
            new RuleOverride(Guid.NewGuid(), rule.Id, new RuleScope(LocationsSubtree: [Ids.Floor]), null, 450, null, null, null, 1),
            new RuleOverride(Guid.NewGuid(), rule.Id, new RuleScope(TagsAny: [Ids.Public]), null, 300, null, null, null, 1),
            new RuleOverride(Guid.NewGuid(), rule.Id, new RuleScope(Devices: [Ids.D1]), null, 100, null, null, null, 1),
        ]);

        h.Overrides.Resolve(rule, Ids.D1).Priority.ShouldBe(100, "device beats tag");
        h.Overrides.Resolve(rule, Ids.D2).Priority.ShouldBe(450, "the floor is deeper than the root");
        h.Overrides.Resolve(rule, Ids.D3).Priority.ShouldBe(500);

        h.Overrides.SetOverrides([new RuleOverride(Guid.NewGuid(), rule.Id, new RuleScope(TagsAny: [Ids.Public]), null, 300, null, null, null, 1),
            new RuleOverride(Guid.NewGuid(), rule.Id, new RuleScope(LocationsSubtree: [Ids.Room]), null, 450, null, null, null, 1)]);
        h.Overrides.Resolve(rule, Ids.D1).Priority.ShouldBe(300, "tag beats location");
    }

    [Fact]
    public void ALM_U_014_Override_disables_a_rule_for_a_location()
    {
        var h = new Harness();
        h.Load(Harness.Rule(_forced) with { Id = AlarmRuleId.From(Guid.Parse("11111111-1111-1111-1111-111111111111")) });
        var rule = h.Evaluator; // the override targets the loaded rule's id
        _ = rule;
        var loaded = h.Load(Harness.Rule(_forced, key: "r.two"));
        h.Overrides.SetOverrides([new RuleOverride(Guid.NewGuid(), loaded.Rule.Id, new RuleScope(LocationsSubtree: [Ids.Room]), false, null, null, null, null, 1)]);

        h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1)).OfType<AlarmRequest.Raise>().Count(r => r.Rule == loaded.Rule.Id).ShouldBe(0);
        h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D2)).OfType<AlarmRequest.Raise>().Count(r => r.Rule == loaded.Rule.Id).ShouldBe(1);
    }

    [Fact]
    public void ALM_U_015_ActiveCalendar_gates_the_rule_and_can_be_inverted()
    {
        var h = new Harness();
        var gated = h.Load(Harness.Rule(_forced, key: "r.gated") with { ActiveCalendar = "office-hours" });
        var inverted = h.Load(Harness.Rule(_forced, key: "r.inverted") with { ActiveCalendar = "office-hours", ActiveCalendarInverted = true });

        var closed = h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1)).OfType<AlarmRequest.Raise>().Select(r => r.Rule).ToList();
        h.Calendars.Active.Add("office-hours");
        var open = h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1, 1)).OfType<AlarmRequest.Raise>().Select(r => r.Rule).ToList();

        closed.ShouldBe([inverted.Rule.Id]);
        open.ShouldBe([gated.Rule.Id]);
    }

    [Fact]
    public void ALM_U_016_PriorityByCalendar_picks_the_first_active_calendar()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(_forced, priority: 400) with { PriorityByCalendar = [new("night", 100), new("office-hours", 200)] });

        int Priority() => h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1)).OfType<AlarmRequest.Raise>().Single().Priority;

        Priority().ShouldBe(400);
        h.Calendars.Active.Add("office-hours");
        Priority().ShouldBe(200);
        h.Calendars.Active.Add("night");
        Priority().ShouldBe(100, "the first calendar of the list that is active wins");
        rule.Rule.Priority.ShouldBe(400);
    }
}
