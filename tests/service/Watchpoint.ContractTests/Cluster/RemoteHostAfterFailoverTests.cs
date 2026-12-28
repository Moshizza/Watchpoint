using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>A remote host whose node dies (spec CLU §7, §13).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class RemoteHostAfterFailoverTests(PostgresContainerFixture postgres)
{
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

        var died = TimeProvider.System.GetUtcNow();
        await a.Host.KillHostOnlyAsync(Ct);
        var took = await ClusterSite.TakenOverAsync(b, TimeSpan.FromSeconds(90));
        await load.EventsAsync(100);
        await load.StopAsync();

        TestContext.Current.TestOutputHelper!.WriteLine($"died at {died:O}, took over in {took}; {load.Events.Values.Sum()} events, {load.Commands.Count} commands");
        host.HasExited.ShouldBeFalse(host.Output);

        // No second copy at the death either: the host keeps the events and the cursor together until a node has both (IHO §10).
        (await load.CheckAsync([], TimeSpan.FromSeconds(60))).ShouldBeEmpty("the host said:" + Environment.NewLine + host.Output);
    }

    private static async Task<JsonNode> PostAsync(ClusterSite.Node node, string path, JsonObject body)
    {
        using var response = await node.Http.PostAsJsonAsync(path, body, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.ShouldBeTrue(text);
        return JsonNode.Parse(text)!;
    }
}
