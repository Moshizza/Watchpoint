using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>What was about to happen to alarms when the node died that runs everything (spec CLU §7, §13).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmsAfterFailoverTests(PostgresContainerFixture postgres)
{
    private static readonly SimulatorSettings _site = new(Profile: SiteProfile.Custom, Doors: 40, Activity: SiteActivity.Calm);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_011_A_start_delay_and_an_escalation_go_on_on_the_next_node()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "i011", _site);
        var a = await site.StartNodeAsync("a", 0);
        await ClusterSite.TakenOverAsync(a, TimeSpan.FromSeconds(60));
        var b = await site.StartNodeAsync("b", 1);
        var devices = await ClusterSite.DevicesAsync(b);
        var (forced, held) = (DeviceId.From(devices["door-0001"]), DeviceId.From(devices["door-0002"]));

        // Both end after the failover: the node that begins them does not live as long.
        var delay = TimeSpan.FromSeconds(35);
        var escalates = await RuleAsync(a, forced, new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()),
            r => r with { Escalation = [new EscalationStep(delay, EscalationWhen.NotAcknowledged, 50, [], false, null)] });
        var waits = await RuleAsync(a, held, new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            r => r with { StartDelay = delay });
        await site.Simulator.InjectEventAsync("door-0001", "doorPosition.forced");
        await site.Simulator.InjectEventAsync("door-0002", "doorPosition.forced");
        await Eventually.UntilAsync(async () => (await AlarmRecordsAsync(site, forced)).Count > 0 && (await site.ReadLogAsync()).Any(r => r.Dev == held && r.Kind == RecordKinds.Event),
            TimeSpan.FromSeconds(20), "the alarm of the first door is raised, the event of the second one is in the log", TimeSpan.FromMilliseconds(200), Ct);

        await a.Host.KillHostOnlyAsync(Ct);
        await ClusterSite.TakenOverAsync(b, TimeSpan.FromSeconds(60));
        (await AlarmRecordsAsync(site, forced)).ShouldNotContain(r => r.Kind == "alarm.escalated", "it is due later");
        (await AlarmRecordsAsync(site, held)).ShouldBeEmpty("it is due later");

        await Eventually.UntilAsync(async () => (await AlarmRecordsAsync(site, forced)).Any(r => r.Kind == "alarm.escalated") && (await AlarmRecordsAsync(site, held)).Count > 0,
            TimeSpan.FromSeconds(60), "the escalation and the delayed alarm", TimeSpan.FromMilliseconds(500), Ct);
        var first = await AlarmRecordsAsync(site, forced);
        var raised = first.Single(r => r.Kind == "alarm.raised");
        var escalated = first.Single(r => r.Kind == "alarm.escalated");
        (escalated.Ts - raised.Ts).ShouldBeInRange(delay, delay + TimeSpan.FromSeconds(5));
        var second = (await AlarmRecordsAsync(site, held)).Single(r => r.Kind == "alarm.raised");
        var begun = (await site.ReadLogAsync()).Single(r => r.Dev == held && r.Kind == RecordKinds.Event);
        (second.Ts - begun.Ts).ShouldBeInRange(delay, delay + TimeSpan.FromSeconds(5));
        var shown = (await b.GetAsync("api/v1/alarms")) is var alarms && alarms is JsonArray all ? all : alarms["items"]!.AsArray();
        shown.Count(i => i!["ruleId"]!.GetValue<Guid>() == waits).ShouldBe(1);
        shown.Single(i => i!["ruleId"]!.GetValue<Guid>() == escalates)!["priority"]!.GetValue<int>().ShouldBe(50);
    }

    private static async Task<List<LogEnvelope>> AlarmRecordsAsync(ClusterSite site, DeviceId device) =>
        [.. (await site.ReadLogAsync()).Where(r => r.Dev == device && r.Kind.StartsWith("alarm.", StringComparison.Ordinal) && r.Corr.Alarm is not null)
            .GroupBy(r => r.Corr.Alarm).Where(g => g.Any(r => r.Body.TryGetProperty("ruleKey", out var key) && key.GetString() == KeyOf(device))).SelectMany(g => g)];

    /// <summary>The key of the rule of a test; a door also has the rules of its type.</summary>
    private static string KeyOf(DeviceId device) => "cluster." + device.Value.ToString("N");

    private static async Task<Guid> RuleAsync(ClusterSite.Node node, DeviceId device, RuleTrigger trigger, Func<AlarmRule, AlarmRule> with)
    {
        var rule = with(new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = KeyOf(device),
            Name = LocalizedName.Of("cluster"),
            Scope = new RuleScope { Devices = [device] },
            Trigger = trigger,
            Priority = 300,
            Lifecycle = new LifecyclePolicy(),
        });
        using var response = await node.Http.PostAsJsonAsync("api/v1/alarm-rules", rule, ApiJson.Options, Ct);
        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AlarmRule>(ApiJson.Options, Ct))!.Id.Value;
    }
}
