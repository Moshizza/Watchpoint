using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>Complete nodes that somebody drains for maintenance (spec CLU §10).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class NodeDrainTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_030_A_node_is_drained_under_load_stopped_and_works_again_and_no_event_or_command_is_lost_or_doubled()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "i030", new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 40, Activity: SiteActivity.Calm));
        var a = await site.StartNodeAsync("a", 0);
        await ClusterSite.TakenOverAsync(a, TimeSpan.FromSeconds(60));
        var b = await site.StartNodeAsync("b", 1);
        Dictionary<string, Guid> devices = [];
        await Eventually.UntilAsync(async () => (devices = await ClusterSite.DevicesAsync(b)).Count >= 80, TimeSpan.FromSeconds(60), "80 devices on b", TimeSpan.FromMilliseconds(500), Ct);
        var connection = Guid.Parse((await b.LeasesAsync()).Single(l => l.Key.StartsWith("connection.", StringComparison.Ordinal)).Key["connection.".Length..]);

        await using var load = new SiteLoad(site, devices);
        load.StartEvents(20);
        load.StartCommands(() => b, 2);
        await load.EventsAsync(60);

        // Everything goes to b, and a is ready for maintenance; b is the last one then.
        await PostAsync(b, $"api/v1/cluster/nodes/{a.Id}/drain", HttpStatusCode.NoContent);
        var took = await ClusterSite.TakenOverAsync(b, TimeSpan.FromSeconds(60));
        await StateAsync(b, a.Id, "drained");
        (await b.LeasesAsync()).ShouldNotContain(l => l.Owner == a.Id);
        (await PostAsync(b, $"api/v1/cluster/nodes/{b.Id}/drain", HttpStatusCode.Conflict))["code"]!.GetValue<string>().ShouldBe("cluster.node.no_other_active");
        (await b.GetAsync("api/v1/cluster"))["members"]!.AsArray().Single(m => m!["id"]!.GetValue<Guid>() == a.Id)!["drain"]!["at"].ShouldNotBeNull();
        await load.EventsAsync(100);

        // It restarts, as for an update, and still takes nothing.
        a.Host.RequestStop();
        await a.Host.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var back = await site.StartNodeAsync("a", 0, a.Data);
        await StateAsync(b, a.Id, "drained");
        await load.EventsAsync(200);
        (await b.LeasesAsync()).ShouldNotContain(l => l.Owner == a.Id);

        // It works again and gets the connection, pinned.
        await PostAsync(b, $"api/v1/cluster/nodes/{a.Id}/undrain", HttpStatusCode.NoContent);
        await StateAsync(b, a.Id, "active");
        var moving = Stopwatch.StartNew();
        await PostAsync(b, $"api/v1/cluster/connections/{connection}/move", HttpStatusCode.NoContent, new { toNode = a.Id, pin = true });
        await Eventually.UntilAsync(
            async () => (await back.LeasesAsync()).Any(l => l.Owner == a.Id && l.Key.StartsWith("connection.", StringComparison.Ordinal)) && await back.ConnectionStateAsync() == "connected",
            TimeSpan.FromSeconds(60), "a runs the connection", TimeSpan.FromMilliseconds(200), Ct);
        moving.Stop();
        var pin = (await back.GetAsync("api/v1/cluster"))["pins"]!.AsArray().ShouldHaveSingleItem()!;
        (pin["connection"]!.GetValue<Guid>(), pin["node"]!.GetValue<Guid>(), pin["counts"]!.GetValue<bool>()).ShouldBe((connection, a.Id, true));
        await load.EventsAsync(100);
        await load.StopAsync();

        TestContext.Current.TestOutputHelper!.WriteLine(
            $"drained in {took}, moved back in {moving.Elapsed}; {load.Events.Values.Sum()} events, {load.Commands.Count} commands, {load.Unsure.Count} asked again: {string.Join(" | ", load.Unsure.Distinct().Take(3))}");
        (await load.CheckAsync([], TimeSpan.FromSeconds(60), moves: true)).ShouldBeEmpty();
        Rewound(a.Data).Concat(Rewound(b.Data)).ShouldBeEmpty("no two nodes read the same consumer of the history (spec HIS §5)");
    }

    /// <summary>What a node logged of consumers of the history that did not get all records (log 1617).</summary>
    private static List<string> Rewound(string data)
    {
        var lines = new List<string>();
        foreach (var file in Directory.EnumerateFiles(data, "watchpoint-*.log", SearchOption.AllDirectories))
        {
            // The node still writes it.
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
        }

        lines.ShouldNotBeEmpty("the node logs to a file");
        return [.. lines.Where(l => l.Contains("\"Id\":1617,", StringComparison.Ordinal) && l.Contains("his-", StringComparison.Ordinal))];
    }

    private static async Task<JsonNode> PostAsync(ClusterSite.Node node, string path, HttpStatusCode expected, object? body = null)
    {
        using var response = await node.Http.PostAsJsonAsync(new Uri(path, UriKind.Relative), body ?? new { }, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, text);
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
    }

    private static Task StateAsync(ClusterSite.Node asked, Guid node, string state) => Eventually.UntilAsync(
        async () => (await asked.GetAsync("api/v1/cluster"))["members"]!.AsArray().Any(m => m!["id"]!.GetValue<Guid>() == node && m["state"]!.GetValue<string>() == state),
        TimeSpan.FromSeconds(60), $"the node is {state}", TimeSpan.FromMilliseconds(200), Ct);
}
