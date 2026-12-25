using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>What goes on for the people at a site when the node dies that runs everything (spec CLU §7, §13).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class WorkAfterFailoverTests(PostgresContainerFixture postgres)
{
    private const string Doors = """{"query":{"type":["ac.door"]}}""";
    private static readonly SimulatorSettings _site = new(Profile: SiteProfile.Custom, Doors: 40, Activity: SiteActivity.Calm);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_010_A_remote_host_follows_its_connection_to_the_next_node()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "i010", _site, connects: false);
        var a = await site.StartNodeAsync("a", 0);
        var data = Path.Combine(a.Data, "remote-host");
        var pairing = await PostAsync(a, "api/v1/hosts/pairing-codes", new JsonObject { ["name"] = "far" });
        await RemoteHostProcess.PairAsync(pairing["code"]!.GetValue<string>(), a.Https, (await a.GetAsync("api/v1/system/ca"))["fingerprintSha256"]!.GetValue<string>(), data, Ct);
        await using var host = RemoteHostProcess.Run(data);
        await PostAsync(a, "api/v1/connections", new JsonObject
        {
            ["name"] = "far",
            ["packageId"] = "watchpoint.integration.simulator",
            ["serverType"] = "sim.server",
            ["settings"] = site.Settings(),
            ["locationId"] = (await a.GetAsync("api/v1/locations"))["items"]![0]!["id"]!.GetValue<Guid>(),
            ["autoImport"] = true,
            ["startNow"] = true,
            ["hostMode"] = "remote",
            ["hostId"] = pairing["hostId"]!.DeepClone(),
        });
        await ClusterSite.TakenOverAsync(a, TimeSpan.FromSeconds(60));
        var b = await site.StartNodeAsync("b", 1);
        Dictionary<string, Guid> devices = [];
        await Eventually.UntilAsync(async () => (devices = await ClusterSite.DevicesAsync(b)).Count >= 80, TimeSpan.FromSeconds(60), "the devices", TimeSpan.FromMilliseconds(500), Ct);
        await using var load = new SiteLoad(site, devices);
        load.StartEvents(20);
        load.StartCommands(() => b, 2);
        await load.EventsAsync(100);

        await a.Host.KillHostOnlyAsync(Ct);
        var died = TimeProvider.System.GetUtcNow();
        var took = await ClusterSite.TakenOverAsync(b, TimeSpan.FromSeconds(90));
        await load.EventsAsync(100);
        await load.StopAsync();

        TestContext.Current.TestOutputHelper!.WriteLine($"took over in {took}; {load.Events.Values.Sum()} events, {load.Commands.Count} commands");
        host.HasExited.ShouldBeFalse(host.Output);
        (await load.CheckAsync([died], TimeSpan.FromSeconds(60))).ShouldBeEmpty();
    }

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

    [Fact]
    public async Task CLU_I_013_A_client_of_the_dead_node_goes_on_with_its_streams_on_another_one()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "i013", _site);
        var a = await site.StartNodeAsync("a", 0);
        await ClusterSite.TakenOverAsync(a, TimeSpan.FromSeconds(60));
        var b = await site.StartNodeAsync("b", 1);
        await using var load = new SiteLoad(site, await ClusterSite.DevicesAsync(b));
        await using var moves = await LiveClient.StartAsync(a.Http.BaseAddress!, a.Token, HttpTransportType.WebSockets, Ct);
        await using var stays = await LiveClient.StartAsync(b.Http.BaseAddress!, b.Token, HttpTransportType.WebSockets, Ct);
        foreach (var client in new[] { moves, stays })
        {
            (await client.SubscribeAsync("events", "{}", "events", Ct)).Error.ShouldBeNull();
            (await client.SubscribeAsync("devices", Doors, "doors", Ct)).Error.ShouldBeNull();
        }

        var epoch = moves.FeedEpoch;
        load.StartEvents(10);
        await load.EventsAsync(50);
        await Eventually.UntilAsync(() => Shown(moves).Count >= 50 && moves.SnapshotItems<DeviceStateItem>("doors") is not null, TimeSpan.FromSeconds(30), "the streams of the first node", ct: Ct);

        await a.Host.KillHostOnlyAsync(Ct);
        await moves.Closed.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // The other node takes the sign-in of the first one, at once, also while nobody runs the partitions.
        await using var moved = await LiveClient.StartAsync(b.Http.BaseAddress!, a.Token, HttpTransportType.WebSockets, Ct);
        var doors = await moved.SubscribeAsync("devices", Doors, "doors", Ct, resumeFrom: moves.SnapshotSequence("doors"), feedEpoch: epoch);
        (doors.Error, doors.Resumed).ShouldBe((null, false), "the sequences of another process mean nothing here: a snapshot comes instead");
        (await moved.SubscribeAsync("events", "{}", "events", Ct)).Error.ShouldBeNull();
        (await Eventually.UntilAsync(() => moved.SnapshotItems<DeviceStateItem>("doors"), TimeSpan.FromSeconds(30), "the doors on the other node", ct: Ct)).Count.ShouldBe(40);

        await ClusterSite.TakenOverAsync(b, TimeSpan.FromSeconds(60));
        await load.EventsAsync(50);
        await load.StopAsync();

        // Every event of the log is on the screen of both: the one who stayed, and the one who moved.
        var log = (await site.ReadLogAsync()).Where(r => r.Kind == RecordKinds.Event && r.Dev is not null).Select(r => r.Id).ToHashSet();
        log.Count.ShouldBeGreaterThanOrEqualTo(load.Events.Values.Sum());
        await Eventually.UntilAsync(() => log.IsSubsetOf(Shown(stays)), TimeSpan.FromSeconds(30), "every event for the client that stayed", ct: Ct);
        await Eventually.UntilAsync(() => log.IsSubsetOf(Shown(moves).Union(Shown(moved))), TimeSpan.FromSeconds(30), "every event for the client that moved", ct: Ct);
        stays.Closed.IsCompleted.ShouldBeFalse();
    }

    private static async Task<JsonNode> PostAsync(ClusterSite.Node node, string path, JsonObject body)
    {
        using var response = await node.Http.PostAsJsonAsync(path, body, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.ShouldBeTrue(text);
        return JsonNode.Parse(text)!;
    }

    private static HashSet<Guid> Shown(LiveClient client) =>
        [.. (client.SnapshotItems<EventLiveItem>("events") ?? []).Concat(client.Deltas<EventLiveItem>("events").Select(d => d.Item)).Select(e => e.Id)];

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
