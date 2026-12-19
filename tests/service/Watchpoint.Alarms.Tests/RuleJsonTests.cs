using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Rules and overrides as stored documents (spec ALM §3 storage).</summary>
public sealed class RuleJsonTests
{
    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_127_Every_trigger_and_end_mode_round_trips()
    {
        var triggers = new RuleTrigger[]
        {
            new RuleTrigger.OnEvent(["doorPosition.forced"], "event.x > 1", new EndMode.OnEvent(["doorPosition.closedAgain"])),
            new RuleTrigger.OnState("device.a.b == true"),
            new RuleTrigger.OnHealth([Watchpoint.Kernel.Values.Connectivity.Offline], ["f"]),
            new RuleTrigger.OnCount(["a.b"], null, 5, TimeSpan.FromMinutes(1), true, new EndMode.Immediate()),
            new RuleTrigger.OnSequence([new SequenceStep(["a.b"], null, false), new SequenceStep(["c.d"], null, true)], TimeSpan.FromSeconds(30), true, new EndMode.OnCondition("device.a.b")),
            new RuleTrigger.OnEvent(["a.b"], null, new EndMode.Manual()),
        };
        foreach (var trigger in triggers)
        {
            var rule = Harness.Rule(trigger, scope: new RuleScope(Types: [Ids.Door], LocationsSubtree: [Ids.Floor])) with { Escalation = [], StartDelay = TimeSpan.FromSeconds(5) };

            var json = JsonSerializer.Serialize(rule, AlarmJson.Info<AlarmRule>());
            var back = JsonSerializer.Deserialize(json, AlarmJson.Info<AlarmRule>())!;

            JsonSerializer.Serialize(back, AlarmJson.Info<AlarmRule>()).ShouldBe(json);
            back.Trigger.GetType().ShouldBe(rule.Trigger.GetType());
            back.Scope.Types.ShouldBe(rule.Scope.Types);
            back.StartDelay.ShouldBe(rule.StartDelay);
            back.Id.ShouldBe(rule.Id);
            back.Lifecycle.ShouldBe(rule.Lifecycle);
        }
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_135_Stored_rule_is_read_when_jsonb_moved_the_type_discriminators_last()
    {
        var rule = Harness.Rule(new RuleTrigger.OnEvent(["a.b"], null, new EndMode.OnEvent(["c.d"])), scope: new RuleScope(Types: [Ids.Door]));
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(rule, AlarmJson.Info<AlarmRule>()))!;
        var trigger = node["trigger"]!.AsObject();
        var end = trigger["end"]!.AsObject();
        MoveTypeLast(end);
        MoveTypeLast(trigger);

        var back = JsonSerializer.Deserialize(node.ToJsonString(), AlarmJson.Info<AlarmRule>())!;

        back.Trigger.ShouldBeOfType<RuleTrigger.OnEvent>().End.ShouldBeOfType<EndMode.OnEvent>();
    }

    private static void MoveTypeLast(System.Text.Json.Nodes.JsonObject obj)
    {
        var type = obj["type"]!.DeepClone();
        obj.Remove("type");
        obj["type"] = type;
    }
}
