using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.IntegrationTests.Video;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>Video at a site of two nodes, each with the real go2rtc (spec VID §5, §6). The camera is behind the connection, which one of them runs.</summary>
[Trait("layer", "I")]
[Trait("spec", "VID")]
[Collection(SerialHostProcesses.Name)]
public sealed class VideoAfterFailoverTests(PostgresContainerFixture postgres)
{
    private static readonly SimulatorSettings _site = new(Profile: SiteProfile.Custom, Doors: 1, Activity: SiteActivity.Calm, Cameras: 1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_I_019_A_camera_of_one_node_is_seen_through_the_other_also_after_the_first_one_died()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "v019", _site, video: true);
        var a = await site.StartNodeAsync("a", 0);
        await ClusterSite.TakenOverAsync(a, TimeSpan.FromSeconds(60));
        var b = await site.StartNodeAsync("b", 1);
        var camera = (await ClusterSite.DevicesAsync(b)).Single(d => d.Key.StartsWith("cam-", StringComparison.Ordinal)).Value;
        await GatewayIsUpAsync(b);

        using (var viewer = await WatchAsync(b, camera))
        {
            (await MediaClient.PlayAsync(viewer)).ShouldBeGreaterThan(10_000);
        }

        await a.Host.KillHostOnlyAsync(Ct);
        await ClusterSite.TakenOverAsync(b, TimeSpan.FromSeconds(90));

        // The camera has another address now, on the node that took the connection.
        using var again = await WatchAsync(b, camera);
        (await MediaClient.PlayAsync(again)).ShouldBeGreaterThan(10_000);
    }

    private static Task GatewayIsUpAsync(ClusterSite.Node node) => Eventually.UntilAsync(
        async () => (await node.GetAsync("api/v1/video/gateways"))["items"]!.AsArray().SingleOrDefault()?["up"]?.GetValue<bool>() == true,
        TimeSpan.FromSeconds(30), "the gateway answers", TimeSpan.FromMilliseconds(200), Ct);

    private static async Task<ClientWebSocket> WatchAsync(ClusterSite.Node node, Guid camera)
    {
        using var response = await node.Http.PostAsJsonAsync($"api/v1/video/cameras/{camera}/live", new { profile = "main" }, Ct);
        var ticket = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        response.IsSuccessStatusCode.ShouldBeTrue(ticket.ToJsonString());
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{node.Http.BaseAddress!.Port}{ticket["wsUrl"]!.GetValue<string>()}"), Ct);
        return socket;
    }
}
