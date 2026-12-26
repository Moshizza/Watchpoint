using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>The screens of the people at a site when a node dies (spec CLU §7, §13).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class ClientsAfterFailoverTests(PostgresContainerFixture postgres)
{
    private const string Doors = """{"query":{"type":["ac.door"]}}""";
    private static readonly SimulatorSettings _site = new(Profile: SiteProfile.Custom, Doors: 40, Activity: SiteActivity.Calm);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        load.StartEvents(40);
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
        // The last ones may still be on their way when the load ends.
        HashSet<Guid> log = [];
        await Eventually.UntilAsync(
            async () => (log = (await site.ReadLogAsync()).Where(r => r.Kind == RecordKinds.Event && r.Dev is not null).Select(r => r.Id).ToHashSet()).Count >= load.Events.Values.Sum(),
            TimeSpan.FromSeconds(30), "every event in the log", TimeSpan.FromMilliseconds(500), Ct);
        await Eventually.UntilAsync(() => log.IsSubsetOf(Shown(stays)), TimeSpan.FromSeconds(30), "every event for the client that stayed", ct: Ct);
        await Eventually.UntilAsync(() => log.IsSubsetOf(Shown(moves).Union(Shown(moved))), TimeSpan.FromSeconds(30), "every event for the client that moved", ct: Ct);
        stays.Closed.IsCompleted.ShouldBeFalse();
    }

    private static HashSet<Guid> Shown(LiveClient client) =>
        [.. (client.SnapshotItems<EventLiveItem>("events") ?? []).Concat(client.Deltas<EventLiveItem>("events").Select(d => d.Item)).Select(e => e.Id)];
}
